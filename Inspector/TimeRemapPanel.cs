using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Controls;
using CrypticVideo.Models;

namespace CrypticVideo.Inspector;

/// <summary>
/// The inspector's TIME REMAPPING &amp; SPEED RAMPING section: constant
/// speed presets, reverse, freeze, a speed curve with points at the
/// playhead, and how frames and audio are retimed. Linked audio/video
/// clips are always retimed together. Shown only for clips whose source
/// is a real video or audio file.
/// </summary>
internal sealed class TimeRemapPanel : UserControl
{
    private readonly IClipEditHost _host;
    private readonly CheckBox _enabled, _reverse;
    private readonly Slider _speed;
    private readonly TextBox _speedValue;
    private readonly TextBlock _details;
    private readonly ComboBox _easing, _audio, _frames;
    private readonly SpeedRampCurveEditor _graph;
    // The selected clip's speed map when a curve drag started, so an
    // out-of-range drag can be rolled back when it is released.
    private (string ClipId, ClipTimeRemap Map)? _dragStart;

    public TimeRemapPanel(IClipEditHost host)
    {
        _host = host;
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(InspectorUi.SectionTitle("TIME REMAPPING & SPEED RAMPING"));
        panel.Children.Add(new TextBlock
        {
            Text = "Slow motion, fast motion, reverse and freeze. Double-click " +
                "the curve to add a speed point and drag it to create a ramp.",
            FontSize = 10, TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#BFD1EB")
        });

        _enabled = new CheckBox
        {
            Content = "Enable speed remapping", FontSize = 11
        };
        _enabled.IsCheckedChanged += (_, _) =>
        {
            if (_host.IsSyncing) return;
            ChangeRemap(settings => settings with
            {
                Enabled = _enabled.IsChecked == true
            }, preserveSourceSpan: true);
        };
        panel.Children.Add(_enabled);

        var presets = new WrapPanel { Orientation = Orientation.Horizontal };
        void Preset(string label, double speed, bool reverse = false,
            bool freeze = false)
        {
            var button = new Button
            {
                Content = label, FontSize = 10,
                Padding = new Thickness(7, 5),
                Margin = new Thickness(0, 0, 5, 4)
            };
            button.Click += (_, _) => ApplyConstant(speed, reverse, freeze);
            presets.Children.Add(button);
        }
        Preset("0.25×", .25);
        Preset("0.5×", .5);
        Preset("1×", 1);
        Preset("2×", 2);
        Preset("4×", 4);
        Preset("Reverse", 1, reverse: true);
        Preset("Freeze", 1, freeze: true);
        panel.Children.Add(presets);

        panel.Children.Add(new TextBlock
        {
            Text = "Constant speed", Foreground = Brush.Parse("#DAE7F8"),
            FontSize = 11
        });
        var speedBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 6
        };
        _speed = new Slider
        {
            Minimum = ClipTimeRemap.MinimumSpeed,
            Maximum = ClipTimeRemap.MaximumSpeed, Value = 1,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _speedValue = InspectorNumericEntry.ForSlider(_speed, "Constant speed", "×", target: () => InspectorNumericEntry.ClipTarget(_host), canWrite: () => !_host.IsSyncing);
        ToolTip.SetTip(_speedValue, "Enter sets the speed field; use Apply constant speed to edit the clip.");
        speedBar.Children.Add(_speed);
        Grid.SetColumn(_speedValue, 1);
        speedBar.Children.Add(_speedValue);
        panel.Children.Add(speedBar);
        var applySpeed = new Button
        {
            Content = "Apply constant speed (adjust clip length)",
            FontSize = 11
        };
        applySpeed.Click += (_, _) => ApplyConstant(_speed.Value, false, false);
        panel.Children.Add(applySpeed);

        _reverse = new CheckBox
        {
            Content = "Reverse playback (including the whole speed curve)",
            FontSize = 11
        };
        _reverse.IsCheckedChanged += (_, _) =>
        {
            if (_host.IsSyncing) return;
            ChangeRemap(settings => settings with
            {
                Enabled = true,
                Reverse = _reverse.IsChecked == true,
                Freeze = false
            }, preserveSourceSpan: true);
        };
        panel.Children.Add(_reverse);

        panel.Children.Add(new TextBlock
        {
            Text = "Ramp interpolation", FontSize = 11,
            Foreground = Brush.Parse("#C5D6E9")
        });
        _easing = new ComboBox
        {
            ItemsSource = new[] { "Linear speed", "Smooth acceleration / deceleration" },
            SelectedIndex = 1,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _easing.SelectionChanged += (_, _) =>
        {
            if (_host.IsSyncing || _easing.SelectedIndex < 0) return;
            ChangeRemap(s => s with
            {
                Interpolation = (SpeedRampInterpolation)_easing.SelectedIndex
            });
        };
        panel.Children.Add(_easing);

        _graph = new SpeedRampCurveEditor();
        _graph.EditStarting += () =>
        {
            _host.BeginEdit();
            _dragStart = _host.SelectedClip is { } clip
                ? (clip.Id, clip.TimeRemap.DeepCopy()) : null;
        };
        _graph.Edited += () =>
        {
            var clip = _host.SelectedClip;
            if (clip is null) return;
            if (ExceedsSource(clip))
            {
                // The graph can still be used to drag a point back into
                // bounds. The edit is not allowed to persist as invalid.
                _host.SetStatus("Speed curve reaches outside this source. " +
                    "Reduce speed or shorten the clip.");
                return;
            }
            _host.RefreshStill(dropCachedStills: true, stopSeekBurst: false);
        };
        _graph.EditCompleted += () =>
        {
            var clip = _host.SelectedClip;
            if (clip is null || ExceedsSource(clip) || !SynchronizeLinkedCurve(clip))
                CancelDrag();
            else _host.CommitEdit();
            _dragStart = null;
            _host.RefreshInspector();
        };
        _graph.SeekRequested += _host.SeekTo;
        panel.Children.Add(_graph);
        var markers = new WrapPanel { Orientation = Orientation.Horizontal };
        var addPoint = new Button
        {
            Content = "◆ Add speed point at playhead", FontSize = 10
        };
        addPoint.Click += (_, _) => AddPoint();
        var removePoint = new Button { Content = "Remove point at playhead",
            FontSize = 10 };
        removePoint.Click += (_, _) => RemovePoint();
        var fitSource = new Button { Content = "Fit remaining source",
            FontSize = 10 };
        fitSource.Click += (_, _) => FitRemainingSource();
        foreach (var button in new[] { addPoint, removePoint, fitSource })
        {
            button.Margin = new Thickness(0, 0, 5, 4);
            markers.Children.Add(button);
        }
        panel.Children.Add(markers);

        panel.Children.Add(new TextBlock
        {
            Text = "Frame interpolation", FontSize = 11
        });
        _frames = new ComboBox
        {
            ItemsSource = new[]
            {
                "Duplicate / drop frames (fast)",
                "Blend frames (smooth)",
                "Optical flow (high quality, slower)"
            },
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _frames.SelectionChanged += (_, _) =>
        {
            if (_host.IsSyncing || _frames.SelectedIndex < 0) return;
            ChangeRemap(s => s with
            {
                FrameInterpolation = (TimeRemapInterpolation)_frames.SelectedIndex
            });
        };
        panel.Children.Add(_frames);

        panel.Children.Add(new TextBlock
        {
            Text = "Audio when changing speed", FontSize = 11
        });
        _audio = new ComboBox
        {
            ItemsSource = new[]
            {
                "Preserve pitch (constant forward speed)",
                "Change pitch with speed (constant forward)",
                "Mute retimed audio"
            },
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _audio.SelectionChanged += (_, _) =>
        {
            if (_host.IsSyncing || _audio.SelectedIndex < 0) return;
            ChangeRemap(s => s with
            {
                AudioMode = (RemapAudioMode)_audio.SelectedIndex
            });
        };
        panel.Children.Add(_audio);
        _details = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 10, Foreground = Brush.Parse("#C3D8EF")
        };
        panel.Children.Add(_details);
        panel.Children.Add(new TextBlock
        {
            Text = "Reverse video uses FFmpeg's buffered reverse filter. " +
                "Freeze, reverse and variable ramps silence retimed audio. " +
                "For a continuing music bed, place independent audio on its own track. " +
                "Constant speed automatically changes clip duration; " +
                "other timeline clips are not ripple-shifted.",
            TextWrapping = TextWrapping.Wrap, FontSize = 10,
            Foreground = Brush.Parse("#AFC1DA")
        });
        Content = panel;
    }

    /// <summary>Copy the clip's speed settings into the controls. Call while the host is syncing.</summary>
    public void Sync(TimelineClip? clip)
    {
        var eligible = Eligible(clip);
        IsVisible = eligible;
        if (!eligible) { InspectorNumericEntry.Refresh(_speed); return; }
        var project = _host.Project;
        var config = clip!.TimeRemap;
        var unlocked = !project.LockedTracks[clip.TrackIndex];
        _enabled.IsChecked = config.Enabled;
        _reverse.IsChecked = config.Enabled && config.Reverse;
        _speed.Value = config.SpeedAt(0) <= 0 ? 1 : config.SpeedAt(0);
        InspectorNumericEntry.Refresh(_speed);
        _easing.SelectedIndex = (int)config.Interpolation;
        _audio.SelectedIndex = (int)config.AudioMode;
        _frames.SelectedIndex = (int)config.FrameInterpolation;
        _graph.EditedClip = clip;
        _graph.PlayheadTime = project.PlayheadSeconds;
        _graph.FrameRate = project.FrameRate;
        _graph.SourceDurationSeconds = Source(clip).DurationSeconds;
        _graph.IsEnabled = unlocked;
        _graph.InvalidateVisual();
        IsEnabled = unlocked;
        var bounds = clip.SourceRange();
        _details.Text = config.Enabled
            ? $"Timeline {clip.Duration:0.###}s → source " +
              $"[{bounds.Minimum:0.###}, {bounds.Maximum:0.###}]s • " +
              (config.Freeze ? "Frozen frame" :
               config.Reverse ? "Reverse playback" :
               config.IsVariable ? "Variable speed ramp" :
               $"{config.SpeedAt(0):0.##}× constant speed") +
              (config.MutesAudio ? " • Retimed audio muted" : "")
            : $"Normal speed (1×) • {clip.Duration:0.###}s";
    }

    private MediaAsset Source(TimelineClip clip) =>
        _host.Project.Media.First(m => m.Id == clip.MediaId);

    /// <summary>Ordinary video or audio from a file that is present; not titles, nests, multicam or stills.</summary>
    private bool Eligible(TimelineClip? clip)
    {
        if (clip is null || clip.Title is not null ||
            clip.SourceSequenceId is not null ||
            clip.MulticamGroupId.Length > 0) return false;
        var media = _host.Project.Media.FirstOrDefault(m => m.Id == clip.MediaId);
        return media is { IsStillImage: false, IsMissing: false } &&
            (clip.IsAudio ? media.HasAudio : media.HasVideo);
    }

    private bool ExceedsSource(TimelineClip clip)
    {
        var asset = _host.Project.Media.FirstOrDefault(a => a.Id == clip.MediaId);
        return asset is not null && clip.SourceRange() is var bounds &&
            (bounds.Minimum < -.001 || bounds.Maximum > asset.DurationSeconds + .05);
    }

    private IReadOnlyList<TimelineClip> LinkedTargets(TimelineClip clip) =>
        string.IsNullOrEmpty(clip.LinkGroupId)
            ? new[] { clip }
            : _host.Project.Clips.Where(c =>
                c.LinkGroupId == clip.LinkGroupId).ToArray();

    /// <summary>
    /// Retime the selection and its linked partners as one undo step, or
    /// refuse with a status message if any would read outside its source.
    /// </summary>
    private bool ApplyChange(Func<TimelineClip, ClipTimeRemap> update,
        bool preserveSourceSpan = false, bool freezeAtPlayhead = false)
    {
        var project = _host.Project;
        var selected = _host.SelectedClip;
        if (!Eligible(selected)) return false;
        var targets = LinkedTargets(selected!).ToArray();
        if (targets.Any(c => !Eligible(c) || project.LockedTracks[c.TrackIndex]))
        {
            _host.SetStatus("Unlock all linked clips before adjusting speed.");
            return false;
        }
        var proposals = new List<(TimelineClip Clip, ClipTimeRemap Map,
            double SourceIn, double Duration)>();
        var frame = 1.0 / project.FrameRate;
        foreach (var target in targets)
        {
            var asset = Source(target);
            var oldRange = target.SourceRange();
            var next = update(target);
            if (!ClipTimeRemap.IsValid(next))
                return false;
            var anchor = target.SourceIn;
            var duration = target.Duration;
            if (freezeAtPlayhead)
            {
                var local = Math.Clamp(project.PlayheadSeconds - target.Start, 0,
                    target.Duration);
                anchor = target.SourceAt(local);
                next = next with { Enabled = true, Freeze = true,
                    CurveOffsetSeconds = 0 };
            }
            else if (preserveSourceSpan)
            {
                var consumed = target.TimeRemap.Enabled && target.TimeRemap.Freeze
                    ? target.Duration
                    : oldRange.Maximum - oldRange.Minimum;
                anchor = next.Reverse ? oldRange.Maximum : oldRange.Minimum;
                duration = next.Enabled && !next.Freeze
                    ? next.DurationForTravel(consumed) : consumed;
                duration = Math.Round(duration * project.FrameRate) /
                    project.FrameRate;
                duration = Math.Max(frame, duration);
            }
            var bounds = next.SourceRange(anchor, duration);
            if (bounds.Minimum < -.0001 ||
                bounds.Maximum > asset.DurationSeconds + frame ||
                duration > 24 * 3600 ||
                target.Start + duration > 24 * 3600)
            {
                _host.SetStatus($"Speed change exceeds {target.Name}'s source " +
                    "duration. Trim the clip or reduce the speed.");
                return false;
            }
            proposals.Add((target, next.DeepCopy(), anchor, duration));
        }
        if (proposals.All(p => p.Map == p.Clip.TimeRemap &&
            Math.Abs(p.SourceIn - p.Clip.SourceIn) < .00001 &&
            Math.Abs(p.Duration - p.Clip.Duration) < .00001))
            return false;
        _host.PausePlayback();
        _host.BeginEdit();
        foreach (var p in proposals)
        {
            p.Clip.TimeRemap = p.Map;
            p.Clip.SourceIn = p.SourceIn;
            p.Clip.Duration = p.Duration;
            p.Clip.ClampTransitionsToDuration(p.Duration);
            p.Clip.KeepKeyframesInRange(0, p.Duration);
        }
        _host.CommitEdit();
        // Same revision can now map to different source frames: drop
        // cached stills and any in-flight seek before re-rendering.
        _host.RefreshStill(dropCachedStills: true, stopSeekBurst: true);
        _host.RefreshInspector();
        return true;
    }

    private void ChangeRemap(Func<ClipTimeRemap, ClipTimeRemap> edit,
        bool preserveSourceSpan = false)
    {
        if (_host.IsSyncing) return;
        if (ApplyChange(c => edit(c.TimeRemap), preserveSourceSpan))
            _host.SetStatus("Updated time remapping. Ctrl+Z to undo.");
        else _host.RefreshInspector();
    }

    private void ApplyConstant(double speed, bool reverse = false, bool freeze = false)
    {
        if (!double.IsFinite(speed) || speed is < .1 or > 8) return;
        var result = ApplyChange(c => c.TimeRemap with
        {
            Enabled = true, Reverse = reverse, Freeze = freeze,
            Points = new[] { new SpeedRampPoint(0, speed) },
            CurveOffsetSeconds = 0
        }, preserveSourceSpan: !freeze, freezeAtPlayhead: freeze);
        if (result)
            _host.SetStatus(freeze
                ? "Frozen frame from the playhead. Linked audio is muted."
                : $"Applied {(reverse ? "reverse " : "")}{speed:0.##}× " +
                  "speed; changed clip duration to preserve source span.");
    }

    /// <summary>The playhead in clip time, frame-snapped and kept inside the clip.</summary>
    private double PlayheadInClip(TimelineClip clip)
    {
        var project = _host.Project;
        return Math.Round(Math.Clamp(project.PlayheadSeconds - clip.Start,
            0, clip.Duration) * project.FrameRate) / project.FrameRate;
    }

    private void AddPoint()
    {
        var clip = _host.SelectedClip;
        if (!Eligible(clip)) return;
        var t = PlayheadInClip(clip!);
        if (t <= 1e-5)
        {
            _host.SetStatus("Move the playhead inside the clip to insert a second speed point.");
            return;
        }
        ChangeRemap(map => map.SetPoint(map.CurveOffsetSeconds + t, map.SpeedAt(t)));
    }

    private void RemovePoint()
    {
        var clip = _host.SelectedClip;
        if (!Eligible(clip)) return;
        var t = PlayheadInClip(clip!);
        ChangeRemap(map => map.RemovePoint(map.CurveOffsetSeconds + t));
    }

    /// <summary>Lengthen or shorten the clip so its ramp ends at the end of the source.</summary>
    private void FitRemainingSource()
    {
        var project = _host.Project;
        var clip = _host.SelectedClip;
        if (!Eligible(clip)) return;
        var asset = Source(clip!);
        var map = clip!.TimeRemap;
        if (!map.Enabled || map.Freeze)
        {
            _host.SetStatus("Enable a non-frozen speed ramp before fitting to source.");
            return;
        }
        var sourceRemaining = map.Reverse ? clip.SourceIn :
            asset.DurationSeconds - clip.SourceIn;
        var targetLength = Math.Min(86400 - clip.Start,
            map.DurationForTravel(sourceRemaining));
        targetLength = Math.Floor(targetLength * project.FrameRate) /
            project.FrameRate;
        if (targetLength < 1.0 / project.FrameRate)
            return;
        var unchanged = clip.Duration;
        var targets = LinkedTargets(clip).ToArray();
        // Fit only if all linked sources have enough material for the same
        // output duration. No linked clip should silently become shorter.
        if (targets.Any(c =>
            c.TimeRemap.SourceRange(c.SourceIn, targetLength) is var range &&
            (range.Minimum < -.0001 ||
             range.Maximum > Source(c).DurationSeconds + .03)))
        {
            _host.SetStatus("Linked source footage is shorter than this duration.");
            return;
        }
        _host.PausePlayback();
        _host.BeginEdit();
        foreach (var target in targets)
        {
            target.Duration = targetLength;
            target.ClampTransitionsToDuration(targetLength);
            target.KeepKeyframesInRange(0, targetLength);
        }
        _host.CommitEdit();
        _host.RefreshStill(dropCachedStills: false, stopSeekBurst: false);
        _host.RefreshInspector();
        _host.SetStatus($"Fitted clip to source: {unchanged:0.##}s → " +
            $"{targetLength:0.##}s.");
    }

    /// <summary>Copy a dragged curve to linked partners if each has enough source.</summary>
    private bool SynchronizeLinkedCurve(TimelineClip selected)
    {
        if (string.IsNullOrEmpty(selected.LinkGroupId)) return true;
        var partners = LinkedTargets(selected)
            .Where(c => c.Id != selected.Id).ToArray();
        foreach (var partner in partners)
        {
            if (!Eligible(partner) ||
                _host.Project.LockedTracks[partner.TrackIndex])
                return false;
            var bounds = selected.TimeRemap.SourceRange(
                partner.SourceIn, partner.Duration);
            if (bounds.Minimum < -.0001 ||
                bounds.Maximum > Source(partner).DurationSeconds + .03)
            {
                _host.SetStatus("Linked audio/video does not contain enough source " +
                    "material for this speed curve.");
                return false;
            }
        }
        foreach (var partner in partners)
            partner.TimeRemap = selected.TimeRemap.DeepCopy();
        return true;
    }

    /// <summary>
    /// Restore the selected clip's curve from when the drag started. A drag
    /// never changes source extents, so the curve is all there is to undo.
    /// </summary>
    private void CancelDrag()
    {
        if (_dragStart is { } start && _host.SelectedClip is { } clip &&
            clip.Id == start.ClipId)
            clip.TimeRemap = start.Map;
        // Closes the edit opened when the drag started; an edit that ends
        // where it began leaves no undo step.
        _host.CommitEdit();
        _host.RefreshStill(dropCachedStills: false, stopSeekBurst: false);
        _host.RefreshInspector();
    }
}
