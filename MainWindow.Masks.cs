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
    private MaskOverlay? _maskOverlay;
    private StackPanel? _maskPanel, _maskSettings;
    private ComboBox? _maskPicker;
    private Button? _trackForward, _trackBackward, _cancelTrack;
    private bool _syncingMaskUi;
    private string? _activeMaskId;
    private int _selectedPolygonVertex;
    private CancellationTokenSource? _maskTrackingCancellation;
    private ComboBox? _motionTargetPicker;
    private string? _motionTargetId;
    private string[] _motionTargetIds = Array.Empty<string>();

    private Control BuildMaskPanel()
    {
        var root = new StackPanel { Spacing = 8 };
        _maskPanel = root;
        root.Children.Add(SectionTitle("MASKS & MOTION TRACKING"));
        root.Children.Add(new TextBlock
        {
            Text = "Reveal selected regions, or limit colour/stacked effects to a subject. " +
                   "Drag the outline in the monitor, or its square handle to resize.",
            Foreground = Brush.Parse("#B9CDE4"), FontSize = 10,
            TextWrapping = TextWrapping.Wrap
        });
        var addRow = new WrapPanel
        {
            Orientation = Orientation.Horizontal
        };
        var rectangle = new Button { Content = "+ Rectangle" };
        rectangle.Click += (_, _) => AddMask(ClipMaskShape.Rectangle);
        var ellipse = new Button { Content = "+ Ellipse" };
        ellipse.Click += (_, _) => AddMask(ClipMaskShape.Ellipse);
        var polygon = new Button { Content = "+ Roto Polygon" };
        polygon.Click += (_, _) => AddMask(ClipMaskShape.Polygon);
        var remove = new Button { Content = "Remove" };
        remove.Click += (_, _) => MutateMask(mask => null);
        foreach (var control in new[] { rectangle, ellipse, polygon, remove })
        {
            control.Margin = new Thickness(0, 0, 5, 5);
            addRow.Children.Add(control);
        }
        root.Children.Add(addRow);
        _maskPicker = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        _maskPicker.SelectionChanged += (_, _) =>
        {
            if (_syncingMaskUi) return;
            var clip = SelectedClip();
            if (clip is null) return;
            var index = _maskPicker.SelectedIndex;
            _activeMaskId = index >= 0 && index < clip.Masks.Count
                ? clip.Masks[index].Id : null;
            SyncMaskPanel(clip);
        };
        root.Children.Add(_maskPicker);
        _maskSettings = new StackPanel { Spacing = 5 };
        root.Children.Add(_maskSettings);
        var trackRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6
        };
        _trackBackward = new Button { Content = "◀ Track" };
        _trackForward = new Button { Content = "Track ▶" };
        _cancelTrack = new Button { Content = "Cancel", IsVisible = false };
        _trackBackward.Click += async (_, _) => await TrackMaskAsync(true);
        _trackForward.Click += async (_, _) => await TrackMaskAsync(false);
        _cancelTrack.Click += (_, _) => _maskTrackingCancellation?.Cancel();
        trackRow.Children.Add(_trackBackward);
        trackRow.Children.Add(_trackForward);
        trackRow.Children.Add(_cancelTrack);
        root.Children.Add(trackRow);
        root.Children.Add(new TextBlock
        {
            Text = "ATTACH TRACKING TO A TITLE OR OVERLAY",
            Foreground = Brush.Parse("#E0EAFE"), FontSize = 10,
            FontWeight = FontWeight.SemiBold
        });
        _motionTargetPicker = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _motionTargetPicker.SelectionChanged += (_, _) =>
        {
            if (_syncingMaskUi) return;
            var index = _motionTargetPicker.SelectedIndex;
            _motionTargetId = index >= 0 && index < _motionTargetIds.Length
                ? _motionTargetIds[index] : null;
        };
        root.Children.Add(_motionTargetPicker);
        var attach = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6
        };
        var follow = new Button { Content = "Follow movement" };
        var pin = new Button { Content = "Pin to subject" };
        follow.Click += (_, _) => ApplyMaskMotionToOverlay(false);
        pin.Click += (_, _) => ApplyMaskMotionToOverlay(true);
        attach.Children.Add(follow);
        attach.Children.Add(pin);
        root.Children.Add(attach);
        root.Children.Add(new TextBlock
        {
            Text = "Choose an overlapping clip on a higher video track. Follow movement " +
                   "keeps its initial placement; Pin to subject centres it on the tracked object. " +
                   "Both replace that clip's Position X/Y animation and support undo.",
            FontSize = 10, Foreground = Brush.Parse("#ADC5E2"),
            TextWrapping = TextWrapping.Wrap
        });
        root.Children.Add(new TextBlock
        {
            Text = "Tracking follows image texture for up to 20 seconds per pass, " +
                   "in either direction from the playhead. Inspect the result and " +
                   "repeat from a new position if needed. Edits are undoable.",
            FontSize = 10, Foreground = Brush.Parse("#A9BDD6"),
            TextWrapping = TextWrapping.Wrap
        });
        return root;
    }

    private ClipMask? SelectedMask(TimelineClip? clip = null)
    {
        clip ??= SelectedClip();
        if (clip is null) return null;
        return clip.Masks.FirstOrDefault(m => m.Id == _activeMaskId) ??
            clip.Masks.FirstOrDefault();
    }

    private void AddMask(ClipMaskShape shape)
    {
        var clip = SelectedClip();
        if (clip is null || clip.IsAudio || _project.LockedTracks[clip.TrackIndex] ||
            clip.Masks.Count >= ClipMask.MaxPerClip) return;
        var mask = shape == ClipMaskShape.Polygon ?
            ClipMask.CreatePolygon($"Roto {clip.Masks.Count + 1}") :
            new ClipMask(Guid.NewGuid().ToString("N"), shape,
                $"{shape} {clip.Masks.Count + 1}");
        _selectedPolygonVertex = 0;
        BeginEdit();
        clip.Masks.Add(mask);
        _activeMaskId = mask.Id;
        CommitEdit();
        UpdateInspector();
        QueueEffectRefresh(clip);
    }

    private void MutateMask(Func<ClipMask, ClipMask?> update)
    {
        var clip = SelectedClip();
        if (clip is null || _project.LockedTracks[clip.TrackIndex]) return;
        var index = clip.Masks.FindIndex(m => m.Id == _activeMaskId);
        if (index < 0) return;
        var next = update(clip.Masks[index]);
        if (next == clip.Masks[index]) return;
        BeginEdit();
        if (next is null)
        {
            clip.Masks.RemoveAt(index);
            _activeMaskId = clip.Masks.FirstOrDefault()?.Id;
        }
        else clip.Masks[index] = next;
        CommitEdit();
        UpdateInspector();
        QueueEffectRefresh(clip);
    }

    private void ChangeMaskSlider(string id, Func<ClipMask, ClipMask> update)
    {
        if (_syncingMaskUi) return;
        var clip = SelectedClip();
        if (clip is null || _project.LockedTracks[clip.TrackIndex]) return;
        var index = clip.Masks.FindIndex(m => m.Id == id);
        if (index < 0) return;
        var next = update(clip.Masks[index]);
        if (next == clip.Masks[index]) return;
        if (next.Track is { Count: > ClipMask.MaxTrackingPoints })
            next = next with { Track = MaskMotionTracker.Simplify(next.Track, 200) };
        BeginEffectEdit();
        clip.Masks[index] = next;
        MarkDirty();
        UpdateMaskOverlay(clip);
        QueueEffectRefresh(clip);
    }

    private void AddMaskSlider(StackPanel parent, string id, string name,
        double minimum, double maximum, double value, Func<ClipMask, double, ClipMask> update,
        bool editable)
    {
        var header = new TextBlock
        {
            Text = $"{name}  {value:0.000}",
            FontSize = 11, Foreground = Brush.Parse("#E3EEFF")
        };
        var slider = new Slider
        {
            Minimum = minimum, Maximum = maximum, Value = value,
            IsEnabled = editable, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        slider.ValueChanged += (_, _) =>
        {
            header.Text = $"{name}  {slider.Value:0.000}";
            ChangeMaskSlider(id, mask => update(mask, slider.Value));
        };
        parent.Children.Add(header);
        parent.Children.Add(slider);
    }

    private void SyncMaskPanel(TimelineClip? clip)
    {
        if (_maskPanel is null || _maskPicker is null || _maskSettings is null)
            return;
        var applicable = clip is { IsAudio: false };
        _maskPanel.IsVisible = applicable;
        if (!applicable)
        {
            _maskOverlay?.Show(null, 0, false);
            return;
        }
        _syncingMaskUi = true;
        try
        {
            if (!clip!.Masks.Any(mask => mask.Id == _activeMaskId))
                _activeMaskId = clip.Masks.FirstOrDefault()?.Id;
            var chosen = SelectedMask(clip);
            var editable = !_project.LockedTracks[clip.TrackIndex] &&
                _maskTrackingCancellation is null;
            _maskPicker.ItemsSource = clip.Masks.Select(mask =>
                $"{mask.Name} · {mask.Shape}" + (mask.Enabled ? "" : " · Off")).ToArray();
            _maskPicker.SelectedIndex = clip.Masks.FindIndex(mask => mask.Id == _activeMaskId);
            _maskPicker.IsEnabled = clip.Masks.Count > 0;
            _maskSettings.Children.Clear();
            if (chosen is null)
            {
                _maskSettings.Children.Add(new TextBlock
                {
                    Text = "Add a shape to start masking this clip.",
                    Foreground = Brush.Parse("#BBD0EB"), FontSize = 11
                });
            }
            else
            {
                var id = chosen.Id;
                var time = ClipRelativeTime(clip);
                var centre = chosen.CenterAt(time);
                var flags = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 9
                };
                var enabled = new CheckBox
                {
                    Content = "Enabled", IsChecked = chosen.Enabled, IsEnabled = editable
                };
                enabled.IsCheckedChanged += (_, _) =>
                    MutateMask(m => m with { Enabled = enabled.IsChecked == true });
                var inverted = new CheckBox
                {
                    Content = "Invert", IsChecked = chosen.Inverted, IsEnabled = editable
                };
                inverted.IsCheckedChanged += (_, _) =>
                    MutateMask(m => m with { Inverted = inverted.IsChecked == true });
                flags.Children.Add(enabled);
                flags.Children.Add(inverted);
                _maskSettings.Children.Add(flags);
                var application = new ComboBox
                {
                    ItemsSource = new[] { "Mask clip visibility", "Mask colour / stacked effects" },
                    SelectedIndex = (int)chosen.Application,
                    IsEnabled = editable,
                    HorizontalAlignment = HorizontalAlignment.Stretch
                };
                application.SelectionChanged += (_, _) =>
                {
                    if (_syncingMaskUi || application.SelectedIndex < 0) return;
                    MutateMask(mask => mask with
                    {
                        Application = (MaskApplication)application.SelectedIndex
                    });
                };
                _maskSettings.Children.Add(application);
                if (chosen.Shape == ClipMaskShape.Polygon)
                {
                    var vertices = chosen.VerticesAt(time);
                    _selectedPolygonVertex = Math.Clamp(_selectedPolygonVertex,
                        0, Math.Max(0, vertices.Count - 1));
                    _maskSettings.Children.Add(new TextBlock
                    {
                        Text = "Drag the polygon's circular handles in the monitor " +
                            "to edit the contour at the playhead. Vertex positions " +
                            "interpolate between shape keys; motion tracking can " +
                            "translate the entire contour.",
                        FontSize = 10, TextWrapping = TextWrapping.Wrap,
                        Foreground = Brush.Parse("#B7C9E3")
                    });
                    var row = new StackPanel
                    {
                        Orientation = Orientation.Horizontal, Spacing = 5
                    };
                    var vertex = new TextBlock
                    {
                        Text = $"Vertex {_selectedPolygonVertex + 1} / {vertices.Count}",
                        VerticalAlignment = VerticalAlignment.Center,
                        FontSize = 11
                    };
                    var prev = new Button { Content = "◀", IsEnabled = vertices.Count > 0 };
                    var next = new Button { Content = "▶", IsEnabled = vertices.Count > 0 };
                    prev.Click += (_, _) =>
                    {
                        _selectedPolygonVertex = (_selectedPolygonVertex + vertices.Count - 1) %
                            vertices.Count;
                        SyncMaskPanel(SelectedClip());
                    };
                    next.Click += (_, _) =>
                    {
                        _selectedPolygonVertex = (_selectedPolygonVertex + 1) % vertices.Count;
                        SyncMaskPanel(SelectedClip());
                    };
                    row.Children.Add(vertex);
                    row.Children.Add(prev);
                    row.Children.Add(next);
                    _maskSettings.Children.Add(row);
                    var edit = new StackPanel
                    {
                        Orientation = Orientation.Horizontal, Spacing = 6
                    };
                    var insert = new Button
                    {
                        Content = "+ Vertex",
                        IsEnabled = editable && vertices.Count < ClipMask.MaxPolygonVertices
                    };
                    insert.Click += (_, _) => MutateMask(m =>
                        m.InsertPolygonVertex(_selectedPolygonVertex));
                    var delete = new Button
                    {
                        Content = "− Vertex",
                        IsEnabled = editable && vertices.Count > 3
                    };
                    delete.Click += (_, _) => MutateMask(m =>
                        m.RemovePolygonVertex(_selectedPolygonVertex));
                    edit.Children.Add(insert);
                    edit.Children.Add(delete);
                    _maskSettings.Children.Add(edit);

                    var shapeKeys = chosen.PolygonKeys ?? Array.Empty<MaskPolygonKey>();
                    _maskSettings.Children.Add(new TextBlock
                    {
                        Text = $"Shape keyframes: {shapeKeys.Count} / " +
                            ClipMask.MaxPolygonKeys,
                        FontSize = 11, Foreground = Brush.Parse("#D9E6F7")
                    });
                    var keyButtons = new StackPanel
                    {
                        Orientation = Orientation.Horizontal, Spacing = 6
                    };
                    var setKey = new Button
                    {
                        Content = "+ Key at playhead",
                        IsEnabled = editable &&
                            (shapeKeys.Count < ClipMask.MaxPolygonKeys ||
                             shapeKeys.Any(k => Math.Abs(k.Time - time) < .0005))
                    };
                    setKey.Click += (_, _) => MutateMask(m =>
                    {
                        var key = new MaskPolygonKey(time,
                            m.UntrackedVerticesAt(time).ToArray());
                        var existingKeys = m.PolygonKeys ?? Array.Empty<MaskPolygonKey>();
                        var baseline = existingKeys.Count == 0 && time > .0005
                            ? new[] { new MaskPolygonKey(0,
                                m.PolygonVertices!.ToArray()) }
                            : Array.Empty<MaskPolygonKey>();
                        return m with
                        {
                            PolygonKeys = existingKeys.Concat(baseline)
                                .Where(k => Math.Abs(k.Time - time) > .0005)
                                .Append(key).OrderBy(k => k.Time).ToArray()
                        };
                    });
                    var removeKey = new Button
                    {
                        Content = "Remove key",
                        IsEnabled = editable &&
                            shapeKeys.Any(k => Math.Abs(k.Time - time) < .0005)
                    };
                    removeKey.Click += (_, _) =>
                        MutateMask(m => m.RemovePolygonKey(time));
                    keyButtons.Children.Add(setKey);
                    keyButtons.Children.Add(removeKey);
                    _maskSettings.Children.Add(keyButtons);
                    var navigation = new StackPanel
                    {
                        Orientation = Orientation.Horizontal, Spacing = 6
                    };
                    var beforeKey = shapeKeys.Where(k => k.Time < time - .0005)
                        .LastOrDefault();
                    var afterKey = shapeKeys.FirstOrDefault(k => k.Time > time + .0005);
                    var back = new Button
                    {
                        Content = "◀ Previous shape key",
                        IsEnabled = beforeKey is not null
                    };
                    back.Click += (_, _) =>
                    {
                        if (beforeKey is not null)
                            SeekTo(clip.Start + beforeKey.Time);
                    };
                    var forward = new Button
                    {
                        Content = "Next shape key ▶",
                        IsEnabled = afterKey is not null
                    };
                    forward.Click += (_, _) =>
                    {
                        if (afterKey is not null)
                            SeekTo(clip.Start + afterKey.Time);
                    };
                    navigation.Children.Add(back);
                    navigation.Children.Add(forward);
                    _maskSettings.Children.Add(navigation);
                }
                else
                {
                    AddMaskSlider(_maskSettings, id, "Centre X", 0, 1, centre.X,
                        (m, v) => m.PlaceAt(time, v, m.CenterAt(time).Y), editable);
                    AddMaskSlider(_maskSettings, id, "Centre Y", 0, 1, centre.Y,
                        (m, v) => m.PlaceAt(time, m.CenterAt(time).X, v), editable);
                    AddMaskSlider(_maskSettings, id, "Width", .02, 1.5, chosen.Width,
                        (m, v) => m with { Width = v }, editable);
                    AddMaskSlider(_maskSettings, id, "Height", .02, 1.5, chosen.Height,
                        (m, v) => m with { Height = v }, editable);
                }
                AddMaskSlider(_maskSettings, id, "Feather", 0, .25, chosen.Feather,
                    (m, v) => m with { Feather = v }, editable);
                if (chosen.Track is { Count: > 0 } track)
                {
                    var clear = new Button
                    {
                        Content = $"Clear tracking ({track.Count} keys)",
                        IsEnabled = editable
                    };
                    clear.Click += (_, _) => MutateMask(mask =>
                    {
                        var location = mask.CenterAt(ClipRelativeTime(clip));
                        return mask with { CenterX = location.X, CenterY = location.Y, Track = null };
                    });
                    _maskSettings.Children.Add(clear);
                }
            }
            var canTrack = chosen is not null && editable &&
                clip.Title is null && string.IsNullOrEmpty(clip.SourceSequenceId) &&
                _project.Media.Any(a => a.Id == clip.MediaId && !a.IsStillImage && a.HasVideo);
            if (_motionTargetPicker is not null)
            {
                var targets = clip.Masks.Count > 0 && chosen?.Track is { Count: > 0 }
                    ? _project.Clips.Where(target => !target.IsAudio && target.Id != clip.Id &&
                        target.TrackIndex < clip.TrackIndex &&
                        target.Start < clip.Start + clip.Duration &&
                        target.Start + target.Duration > clip.Start &&
                        !_project.LockedTracks[target.TrackIndex]).ToArray()
                    : Array.Empty<TimelineClip>();
                _motionTargetIds = targets.Select(target => target.Id).ToArray();
                if (!_motionTargetIds.Contains(_motionTargetId))
                    _motionTargetId = _motionTargetIds.FirstOrDefault();
                _motionTargetPicker.ItemsSource = targets.Select(target =>
                    $"{target.Name} · {_project.Tracks[target.TrackIndex].Name}").ToArray();
                _motionTargetPicker.SelectedIndex = Array.IndexOf(_motionTargetIds, _motionTargetId);
                _motionTargetPicker.IsEnabled = editable && targets.Length > 0;
            }
            if (_trackForward is not null) _trackForward.IsEnabled = canTrack;
            if (_trackBackward is not null) _trackBackward.IsEnabled = canTrack;
            if (_cancelTrack is not null)
                _cancelTrack.IsVisible = _maskTrackingCancellation is not null;
            UpdateMaskOverlay(clip);
        }
        finally { _syncingMaskUi = false; }
    }

    private void UpdateMaskOverlay(TimelineClip? clip = null)
    {
        if (_maskOverlay is null) return;
        clip ??= SelectedClip();
        var mask = clip is { IsAudio: false } ? SelectedMask(clip) : null;
        _maskOverlay.Show(mask,
            clip is null ? 0 : ClipRelativeTime(clip),
            clip is not null && !_project.LockedTracks[clip.TrackIndex] &&
            _maskTrackingCancellation is null && mask is not null);
    }

    private void ConfigureMaskOverlay()
    {
        if (_maskOverlay is null) return;
        _maskOverlay.EditStarted += () =>
        {
            PausePlayback();
            BeginEdit();
        };
        _maskOverlay.Edited += (x, y, width, height) =>
        {
            var clip = SelectedClip();
            if (clip is null || _project.LockedTracks[clip.TrackIndex]) return;
            var index = clip.Masks.FindIndex(m => m.Id == _activeMaskId);
            if (index < 0) return;
            var mask = clip.Masks[index].PlaceAt(ClipRelativeTime(clip), x, y) with
            {
                Width = width, Height = height
            };
            if (mask.Track is { Count: > ClipMask.MaxTrackingPoints })
                mask = mask with { Track = MaskMotionTracker.Simplify(mask.Track, 200) };
            clip.Masks[index] = mask;
            MarkDirty();
            _stillCache.Clear();
            UpdateMaskOverlay(clip);
            QueueEffectRefresh(clip);
        };
        _maskOverlay.VertexSelected += vertex =>
        {
            _selectedPolygonVertex = vertex;
            // Do not rebuild the overlay during a captured pointer drag.
        };
        _maskOverlay.VertexEdited += (vertex, x, y) =>
        {
            var clip = SelectedClip();
            if (clip is null || _project.LockedTracks[clip.TrackIndex]) return;
            var index = clip.Masks.FindIndex(m => m.Id == _activeMaskId);
            if (index < 0 || clip.Masks[index].Shape != ClipMaskShape.Polygon) return;
            try
            {
                clip.Masks[index] = clip.Masks[index].PlaceVertexAt(
                    ClipRelativeTime(clip), vertex, x, y);
                _selectedPolygonVertex = vertex;
                MarkDirty();
                _stillCache.Clear();
                UpdateMaskOverlay(clip);
                QueueEffectRefresh(clip);
            }
            catch (InvalidOperationException ex)
            {
                SetStatus(ex.Message);
            }
        };
        _maskOverlay.EditFinished += () =>
        {
            CommitEdit();
            UpdateInspector();
        };
    }


    /// <summary>
    /// Copy mask translation to a higher-layer title/graphic/effects clip using
    /// standard position keyframes. This reuses the existing preview/export
    /// animation and survives project save, trim, copy and undo.
    /// </summary>
    private void ApplyMaskMotionToOverlay(bool pinToSubject)
    {
        var source = SelectedClip();
        var mask = SelectedMask(source);
        var target = _project.Clips.FirstOrDefault(c => c.Id == _motionTargetId);
        if (source is null || mask?.Track is not { Count: > 0 } ||
            target is null || source.IsAudio || target.IsAudio ||
            target.TrackIndex >= source.TrackIndex ||
            _project.LockedTracks[target.TrackIndex]) return;

        var first = Math.Max(source.Start, target.Start);
        var last = Math.Min(source.Start + source.Duration,
            target.Start + target.Duration);
        var frame = 1.0 / _project.FrameRate;
        if (last - first < frame)
        {
            SetStatus("The source and overlay do not overlap for a full video frame.");
            return;
        }

        // Timeline positions are quantized in sequence space, then converted
        // to target-relative time. This guarantees one key per frame.
        double Time(double time) => Math.Clamp(
            Math.Round(time * _project.FrameRate) / _project.FrameRate,
            first, last - frame * .1);
        var times = new[] { Time(first), Time(last - frame) }
            .Concat(mask.Track.Select(point => Time(source.Start + point.Time))
                .Where(t => t >= first && t < last))
            .DistinctBy(t => (long)Math.Round(t * _project.FrameRate))
            .OrderBy(t => t).ToArray();

        var initial = mask.CenterAt(first - source.Start);
        var baseX = pinToSubject ? 0 :
            target.EffectValue(ClipKeyframeProperty.PositionX, first - target.Start);
        var baseY = pinToSubject ? 0 :
            target.EffectValue(ClipKeyframeProperty.PositionY, first - target.Start);

        BeginEdit();
        target.Keyframes.RemoveAll(k => k.Property is
            ClipKeyframeProperty.PositionX or ClipKeyframeProperty.PositionY);
        target.PositionX = baseX;
        target.PositionY = baseY;
        // Position keys are in preview-canvas pixels of the sequence aspect.
        var (spaceWidth, spaceHeight) = _project.SequenceSettings.FitWithin(
            FfmpegMediaService.PreviewWidth, FfmpegMediaService.PreviewHeight);
        foreach (var time in times)
        {
            var motion = mask.CenterAt(time - source.Start);
            var x = pinToSubject ? (motion.X - .5) * spaceWidth :
                baseX + (motion.X - initial.X) * spaceWidth;
            var y = pinToSubject ? (motion.Y - .5) * spaceHeight :
                baseY + (motion.Y - initial.Y) * spaceHeight;
            target.SetKeyframe(ClipKeyframeProperty.PositionX,
                time - target.Start, x);
            target.SetKeyframe(ClipKeyframeProperty.PositionY,
                time - target.Start, y);
        }
        CommitEdit();
        QueueEffectRefresh(target);
        SetStatus($"{(pinToSubject ? "Pinned" : "Attached")} {target.Name} to " +
            $"{mask.Name} with {times.Length} position keys. Ctrl+Z to undo.");
    }

    private async Task TrackMaskAsync(bool backwards)
    {
        var clip = SelectedClip();
        var mask = SelectedMask(clip);
        if (clip is null || mask is null || clip.IsAudio ||
            _project.LockedTracks[clip.TrackIndex] ||
            _maskTrackingCancellation is not null) return;
        var asset = _project.Media.FirstOrDefault(a => a.Id == clip.MediaId);
        if (asset is null || asset.IsStillImage || !asset.HasVideo) return;
        PausePlayback();
        var clipId = clip.Id;
        var sourceIn = clip.SourceIn;
        var duration = clip.Duration;
        var start = ClipRelativeTime(clip);
        using var cancellation = new CancellationTokenSource();
        _maskTrackingCancellation = cancellation;
        SyncMaskPanel(clip);
        SetStatus($"Tracking {mask.Name} {(backwards ? "backward" : "forward")} from " +
            $"{start:0.00}s (up to 20 seconds)…");
        try
        {
            // Track a textured feature near the currently drawn polygon,
            // not its original rectangular-mask centre (which may be far
            // outside a hand-edited contour). Translate the tracked result
            // back to the existing centre-motion coordinate system so
            // older passes and shape keys never jump.
            var trackingMask = mask;
            var deltaX = 0.0;
            var deltaY = 0.0;
            if (mask.Shape == ClipMaskShape.Polygon)
            {
                var verts = mask.VerticesAt(start);
                var centre = mask.CenterAt(start);
                var cx = verts.Average(v => v.X);
                var cy = verts.Average(v => v.Y);
                deltaX = centre.X - cx;
                deltaY = centre.Y - cy;
                trackingMask = mask with
                {
                    CenterX = cx, CenterY = cy, Track = null
                };
            }
            var rawPoints = await MaskMotionTracker.TrackAsync(asset.FilePath,
                sourceIn, duration, start, trackingMask, backwards, cancellation.Token);
            var points = rawPoints.Select(p => new MaskTrackPoint(p.Time,
                Math.Clamp(p.X + deltaX, 0, 1),
                Math.Clamp(p.Y + deltaY, 0, 1))).ToArray();
            if (!_project.Clips.Contains(clip) || clip.Id != clipId ||
                clip.SourceIn != sourceIn || clip.Duration != duration ||
                _project.LockedTracks[clip.TrackIndex])
            {
                SetStatus("Tracking result discarded: the clip changed during analysis.");
                return;
            }
            var index = clip.Masks.FindIndex(m => m.Id == mask.Id);
            if (index < 0)
            {
                SetStatus("Tracking result discarded: mask was removed.");
                return;
            }
            var updated = clip.Masks[index].WithTracking(points);
            updated = updated with { Track = MaskMotionTracker.Simplify(updated.Track!, 200) };
            BeginEdit();
            clip.Masks[index] = updated;
            CommitEdit();
            QueueEffectRefresh(clip);
            SetStatus($"Tracked {mask.Name} across {points.Length} motion samples. " +
                "Inspect the result, then track another pass if needed.");
        }
        catch (OperationCanceledException)
        {
            SetStatus("Mask tracking cancelled.");
        }
        catch (Exception ex)
        {
            SetStatus($"Mask tracking failed: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_maskTrackingCancellation, cancellation))
                _maskTrackingCancellation = null;
            UpdateInspector();
        }
    }
}
