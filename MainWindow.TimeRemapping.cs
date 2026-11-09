using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Controls;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private StackPanel? _timeRemapPanel;
    private CheckBox? _timeRemapEnabled, _timeRemapReverse;
    private Slider? _timeRemapSpeedSlider;
    private TextBlock? _timeRemapSpeedValue, _timeRemapDetails;
    private ComboBox? _timeRemapEasing, _timeRemapAudio, _timeRemapFrames;
    private SpeedRampCurveEditor? _timeRemapGraph;

    private Control BuildTimeRemapPanel()
    {
        var panel = new StackPanel { Spacing = 8 };
        _timeRemapPanel = panel;
        panel.Children.Add(SectionTitle("TIME REMAPPING & SPEED RAMPING"));
        panel.Children.Add(new TextBlock
        {
            Text = "Slow motion, fast motion, reverse and freeze. Double-click " +
                "the curve to add a speed point and drag it to create a ramp.",
            FontSize = 10, TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#BFD1EB")
        });

        _timeRemapEnabled = new CheckBox
        {
            Content = "Enable speed remapping", FontSize = 11
        };
        _timeRemapEnabled.IsCheckedChanged += (_, _) =>
        {
            if (_updatingEffects) return;
            ChangeClipTimeRemap(settings => settings with
            {
                Enabled = _timeRemapEnabled.IsChecked == true
            }, preserveSourceSpan: true);
        };
        panel.Children.Add(_timeRemapEnabled);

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
            button.Click += (_, _) =>
                ApplyConstantTimeRemap(speed, reverse, freeze);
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
        _timeRemapSpeedSlider = new Slider
        {
            Minimum = ClipTimeRemap.MinimumSpeed,
            Maximum = ClipTimeRemap.MaximumSpeed, Value = 1,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _timeRemapSpeedValue = new TextBlock
        {
            Text = "1×", FontSize = 11,
            Foreground = Brush.Parse("#DDE8F8"), Width = 36,
            VerticalAlignment = VerticalAlignment.Center
        };
        _timeRemapSpeedSlider.ValueChanged += (_, _) =>
        {
            if (_timeRemapSpeedValue is not null)
                _timeRemapSpeedValue.Text =
                    _timeRemapSpeedSlider.Value.ToString("0.##") + "×";
        };
        speedBar.Children.Add(_timeRemapSpeedSlider);
        Grid.SetColumn(_timeRemapSpeedValue, 1);
        speedBar.Children.Add(_timeRemapSpeedValue);
        panel.Children.Add(speedBar);
        var applySpeed = new Button
        {
            Content = "Apply constant speed (adjust clip length)",
            FontSize = 11
        };
        applySpeed.Click += (_, _) =>
            ApplyConstantTimeRemap(_timeRemapSpeedSlider?.Value ?? 1, false, false);
        panel.Children.Add(applySpeed);

        _timeRemapReverse = new CheckBox
        {
            Content = "Reverse playback (including the whole speed curve)",
            FontSize = 11
        };
        _timeRemapReverse.IsCheckedChanged += (_, _) =>
        {
            if (_updatingEffects) return;
            ChangeClipTimeRemap(settings => settings with
            {
                Enabled = true,
                Reverse = _timeRemapReverse.IsChecked == true,
                Freeze = false
            }, preserveSourceSpan: true);
        };
        panel.Children.Add(_timeRemapReverse);

        panel.Children.Add(new TextBlock
        {
            Text = "Ramp interpolation", FontSize = 11,
            Foreground = Brush.Parse("#C5D6E9")
        });
        _timeRemapEasing = new ComboBox
        {
            ItemsSource = new[] { "Linear speed", "Smooth acceleration / deceleration" },
            SelectedIndex = 1,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _timeRemapEasing.SelectionChanged += (_, _) =>
        {
            if (_updatingEffects || _timeRemapEasing.SelectedIndex < 0) return;
            ChangeClipTimeRemap(s => s with
            {
                Interpolation = (SpeedRampInterpolation)_timeRemapEasing.SelectedIndex
            });
        };
        panel.Children.Add(_timeRemapEasing);

        _timeRemapGraph = new SpeedRampCurveEditor();
        _timeRemapGraph.EditStarting += BeginEdit;
        _timeRemapGraph.Edited += () =>
        {
            var clip = SelectedClip();
            if (clip is null) return;
            var asset = _project.Media.FirstOrDefault(a => a.Id == clip.MediaId);
            if (asset is not null &&
                clip.SourceRange() is var bounds &&
                (bounds.Minimum < -.001 ||
                 bounds.Maximum > asset.DurationSeconds + .05))
            {
                // The graph can still be used to drag a point back into
                // bounds. The edit is not allowed to persist as invalid.
                SetStatus("Speed curve reaches outside this source. " +
                    "Reduce speed or shorten the clip.");
                return;
            }
            _stillCache.Clear();
            QueueStillPreview();
            Timeline.Refresh();
        };
        _timeRemapGraph.EditCompleted += () =>
        {
            var clip = SelectedClip();
            var asset = clip is null ? null :
                _project.Media.FirstOrDefault(a => a.Id == clip.MediaId);
            if (asset is not null && clip!.SourceRange() is var bounds &&
                (bounds.Minimum < -.001 ||
                 bounds.Maximum > asset.DurationSeconds + .05))
            {
                // Revert the invalid edit from the undo snapshot.
                // The normal EditHistory captures valid graph transactions.
                CancelInvalidSpeedGraphEdit();
            }
            else
            {
                if (!SynchronizeLinkedSpeedGraph(clip!))
                    CancelInvalidSpeedGraphEdit();
                else CommitEdit();
            }
            UpdateInspector();
        };
        _timeRemapGraph.SeekRequested += SeekTo;
        panel.Children.Add(_timeRemapGraph);
        var markers = new WrapPanel { Orientation = Orientation.Horizontal };
        var addPoint = new Button
        {
            Content = "◆ Add speed point at playhead", FontSize = 10
        };
        addPoint.Click += (_, _) => AddSpeedRampPoint();
        var removePoint = new Button { Content = "Remove point at playhead",
            FontSize = 10 };
        removePoint.Click += (_, _) => RemoveSpeedRampPoint();
        var fitSource = new Button { Content = "Fit remaining source",
            FontSize = 10 };
        fitSource.Click += (_, _) => FitRemappedDuration();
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
        _timeRemapFrames = new ComboBox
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
        _timeRemapFrames.SelectionChanged += (_, _) =>
        {
            if (_updatingEffects || _timeRemapFrames.SelectedIndex < 0) return;
            ChangeClipTimeRemap(s => s with
            {
                FrameInterpolation =
                    (TimeRemapInterpolation)_timeRemapFrames.SelectedIndex
            });
        };
        panel.Children.Add(_timeRemapFrames);

        panel.Children.Add(new TextBlock
        {
            Text = "Audio when changing speed", FontSize = 11
        });
        _timeRemapAudio = new ComboBox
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
        _timeRemapAudio.SelectionChanged += (_, _) =>
        {
            if (_updatingEffects || _timeRemapAudio.SelectedIndex < 0) return;
            ChangeClipTimeRemap(s => s with
            {
                AudioMode = (RemapAudioMode)_timeRemapAudio.SelectedIndex
            });
        };
        panel.Children.Add(_timeRemapAudio);
        _timeRemapDetails = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 10, Foreground = Brush.Parse("#C3D8EF")
        };
        panel.Children.Add(_timeRemapDetails);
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
        return panel;
    }

    private bool TimeRemapEligible(TimelineClip? clip)
    {
        if (clip is null || clip.Title is not null ||
            clip.SourceSequenceId is not null ||
            clip.MulticamGroupId.Length > 0) return false;
        var media = _project.Media.FirstOrDefault(m => m.Id == clip.MediaId);
        return media is { IsStillImage: false, IsMissing: false } &&
            (clip.IsAudio ? media.HasAudio : media.HasVideo);
    }

    private void SyncTimeRemapPanel(TimelineClip? clip)
    {
        if (_timeRemapPanel is null) return;
        var eligible = TimeRemapEligible(clip);
        _timeRemapPanel.IsVisible = eligible;
        if (!eligible) return;
        var config = clip!.TimeRemap;
        if (_timeRemapEnabled is not null)
            _timeRemapEnabled.IsChecked = config.Enabled;
        if (_timeRemapReverse is not null)
            _timeRemapReverse.IsChecked = config.Enabled && config.Reverse;
        if (_timeRemapSpeedSlider is not null)
            _timeRemapSpeedSlider.Value = config.SpeedAt(0) <= 0
                ? 1 : config.SpeedAt(0);
        if (_timeRemapEasing is not null)
            _timeRemapEasing.SelectedIndex = (int)config.Interpolation;
        if (_timeRemapAudio is not null)
            _timeRemapAudio.SelectedIndex = (int)config.AudioMode;
        if (_timeRemapFrames is not null)
            _timeRemapFrames.SelectedIndex = (int)config.FrameInterpolation;
        if (_timeRemapGraph is not null)
        {
            _timeRemapGraph.EditedClip = clip;
            _timeRemapGraph.PlayheadTime = _project.PlayheadSeconds;
            _timeRemapGraph.FrameRate = _project.FrameRate;
            _timeRemapGraph.SourceDurationSeconds =
                _project.Media.First(m => m.Id == clip.MediaId).DurationSeconds;
            _timeRemapGraph.IsEnabled = !_project.LockedTracks[clip.TrackIndex];
            _timeRemapGraph.InvalidateVisual();
        }
        _timeRemapPanel.IsEnabled = !_project.LockedTracks[clip.TrackIndex];
        if (_timeRemapDetails is not null)
        {
            var bounds = clip.SourceRange();
            _timeRemapDetails.Text = config.Enabled
                ? $"Timeline {clip.Duration:0.###}s → source " +
                  $"[{bounds.Minimum:0.###}, {bounds.Maximum:0.###}]s • " +
                  (config.Freeze ? "Frozen frame" :
                   config.Reverse ? "Reverse playback" :
                   config.IsVariable ? "Variable speed ramp" :
                   $"{config.SpeedAt(0):0.##}× constant speed") +
                  (config.MutesAudio ? " • Retimed audio muted" : "")
                : $"Normal speed (1×) • {clip.Duration:0.###}s";
        }
    }

    private IReadOnlyList<TimelineClip> TimeRemapTargets(TimelineClip clip) =>
        string.IsNullOrEmpty(clip.LinkGroupId)
            ? new[] { clip }
            : _project.Clips.Where(c =>
                c.LinkGroupId == clip.LinkGroupId).ToArray();

    private bool ApplyTimeRemapChange(
        Func<TimelineClip, ClipTimeRemap> update,
        bool preserveSourceSpan = false, bool freezeAtPlayhead = false)
    {
        var selected = SelectedClip();
        if (!TimeRemapEligible(selected)) return false;
        var targets = TimeRemapTargets(selected!).ToArray();
        if (targets.Any(c => !TimeRemapEligible(c) ||
                _project.LockedTracks[c.TrackIndex]))
        {
            SetStatus("Unlock all linked clips before adjusting speed.");
            return false;
        }
        var proposals = new List<(TimelineClip Clip, ClipTimeRemap Map,
            double SourceIn, double Duration)>();
        var frame = 1.0 / _project.FrameRate;
        foreach (var target in targets)
        {
            var asset = _project.Media.First(m => m.Id == target.MediaId);
            var oldRange = target.SourceRange();
            var next = update(target);
            if (!ClipTimeRemap.IsValid(next))
                return false;
            var anchor = target.SourceIn;
            var duration = target.Duration;
            if (freezeAtPlayhead)
            {
                var local = Math.Clamp(_project.PlayheadSeconds - target.Start, 0,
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
                duration = Math.Round(duration * _project.FrameRate) /
                    _project.FrameRate;
                duration = Math.Max(frame, duration);
            }
            var bounds = next.SourceRange(anchor, duration);
            if (bounds.Minimum < -.0001 ||
                bounds.Maximum > asset.DurationSeconds + frame ||
                duration > 24 * 3600 ||
                target.Start + duration > 24 * 3600)
            {
                SetStatus($"Speed change exceeds {target.Name}'s source " +
                    "duration. Trim the clip or reduce the speed.");
                return false;
            }
            proposals.Add((target, next.DeepCopy(), anchor, duration));
        }
        if (proposals.All(p => p.Map == p.Clip.TimeRemap &&
            Math.Abs(p.SourceIn - p.Clip.SourceIn) < .00001 &&
            Math.Abs(p.Duration - p.Clip.Duration) < .00001))
            return false;
        PausePlayback();
        BeginEdit();
        foreach (var p in proposals)
        {
            p.Clip.TimeRemap = p.Map;
            p.Clip.SourceIn = p.SourceIn;
            p.Clip.Duration = p.Duration;
            p.Clip.ClampTransitionsToDuration(p.Duration);
            p.Clip.KeepKeyframesInRange(0, p.Duration);
        }
        CommitEdit();
        _seekCancellation?.Cancel();
        _seekBurstActive = false;
        _stillCache.Clear();
        Timeline.Refresh();
        QueueStillPreview();
        UpdateInspector();
        return true;
    }

    private void ChangeClipTimeRemap(
        Func<ClipTimeRemap, ClipTimeRemap> edit,
        bool preserveSourceSpan = false)
    {
        if (_updatingEffects) return;
        if (ApplyTimeRemapChange(c => edit(c.TimeRemap),
                preserveSourceSpan))
            SetStatus("Updated time remapping. Ctrl+Z to undo.");
        else UpdateInspector();
    }

    private void ApplyConstantTimeRemap(double speed,
        bool reverse = false, bool freeze = false)
    {
        if (!double.IsFinite(speed) || speed is < .1 or > 8) return;
        var result = ApplyTimeRemapChange(c => c.TimeRemap with
        {
            Enabled = true, Reverse = reverse, Freeze = freeze,
            Points = new[] { new SpeedRampPoint(0, speed) },
            CurveOffsetSeconds = 0
        }, preserveSourceSpan: !freeze, freezeAtPlayhead: freeze);
        if (result)
            SetStatus(freeze
                ? "Frozen frame from the playhead. Linked audio is muted."
                : $"Applied {(reverse ? "reverse " : "")}{speed:0.##}× " +
                  "speed; changed clip duration to preserve source span.");
    }

    private void AddSpeedRampPoint()
    {
        var clip = SelectedClip();
        if (!TimeRemapEligible(clip)) return;
        var t = Math.Round(Math.Clamp(_project.PlayheadSeconds - clip!.Start,
            0, clip.Duration) * _project.FrameRate) / _project.FrameRate;
        if (t <= 1e-5)
        {
            SetStatus("Move the playhead inside the clip to insert a second speed point.");
            return;
        }
        ChangeClipTimeRemap(map =>
            map.SetPoint(map.CurveOffsetSeconds + t, map.SpeedAt(t)));
    }

    private void RemoveSpeedRampPoint()
    {
        var clip = SelectedClip();
        if (!TimeRemapEligible(clip)) return;
        var t = Math.Round(Math.Clamp(_project.PlayheadSeconds - clip!.Start,
            0, clip.Duration) * _project.FrameRate) / _project.FrameRate;
        ChangeClipTimeRemap(map =>
            map.RemovePoint(map.CurveOffsetSeconds + t));
    }

    private void FitRemappedDuration()
    {
        var clip = SelectedClip();
        if (!TimeRemapEligible(clip)) return;
        var asset = _project.Media.First(m => m.Id == clip!.MediaId);
        var map = clip!.TimeRemap;
        if (!map.Enabled || map.Freeze)
        {
            SetStatus("Enable a non-frozen speed ramp before fitting to source.");
            return;
        }
        var sourceRemaining = map.Reverse ? clip.SourceIn :
            asset.DurationSeconds - clip.SourceIn;
        var targetLength = Math.Min(86400 - clip.Start,
            map.DurationForTravel(sourceRemaining));
        targetLength = Math.Floor(targetLength * _project.FrameRate) /
            _project.FrameRate;
        if (targetLength < 1.0 / _project.FrameRate)
            return;
        var unchanged = clip.Duration;
        var targets = TimeRemapTargets(clip).ToArray();
        // Fit only if all linked sources have enough material for the same
        // output duration. No linked clip should silently become shorter.
        if (targets.Any(c =>
            c.TimeRemap.SourceRange(c.SourceIn, targetLength) is var range &&
            (range.Minimum < -.0001 ||
             range.Maximum > _project.Media.First(m =>
                 m.Id == c.MediaId).DurationSeconds + .03)))
        {
            SetStatus("Linked source footage is shorter than this duration.");
            return;
        }
        PausePlayback();
        BeginEdit();
        foreach (var target in targets)
        {
            target.Duration = targetLength;
            target.ClampTransitionsToDuration(targetLength);
            target.KeepKeyframesInRange(0, targetLength);
        }
        CommitEdit();
        Timeline.Refresh();
        QueueStillPreview();
        UpdateInspector();
        SetStatus($"Fitted clip to source: {unchanged:0.##}s → " +
            $"{targetLength:0.##}s.");
    }

    private bool SynchronizeLinkedSpeedGraph(TimelineClip selected)
    {
        if (string.IsNullOrEmpty(selected.LinkGroupId)) return true;
        var partners = TimeRemapTargets(selected)
            .Where(c => c.Id != selected.Id).ToArray();
        foreach (var partner in partners)
        {
            if (!TimeRemapEligible(partner) ||
                _project.LockedTracks[partner.TrackIndex])
                return false;
            var asset = _project.Media.First(m => m.Id == partner.MediaId);
            var bounds = selected.TimeRemap.SourceRange(
                partner.SourceIn, partner.Duration);
            if (bounds.Minimum < -.0001 ||
                bounds.Maximum > asset.DurationSeconds + .03)
            {
                SetStatus("Linked audio/video does not contain enough source " +
                    "material for this speed curve.");
                return false;
            }
        }
        foreach (var partner in partners)
            partner.TimeRemap = selected.TimeRemap.DeepCopy();
        return true;
    }

    private void CancelInvalidSpeedGraphEdit()
    {
        // Restore only the selected clip's graph from the captured undo
        // snapshot. The editor deliberately does not change source extents
        // from a click/drag gesture; any out-of-range result is rolled back.
        if (_pendingEdit is null)
        {
            UpdateInspector();
            return;
        }
        var snapshot = _pendingEdit.Clips.FirstOrDefault(c =>
            c.Id == SelectedClip()?.Id);
        var clip = SelectedClip();
        if (snapshot is not null && clip is not null)
            clip.TimeRemap = System.Text.Json.JsonSerializer
                .Deserialize<ClipTimeRemap>(snapshot.TimeRemapJson) ??
                new ClipTimeRemap();
        CommitEdit();
        QueueStillPreview();
        UpdateInspector();
    }
}
