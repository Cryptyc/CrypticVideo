using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Controls;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Inspector;

/// <summary>
/// The inspector's ANIMATION KEYFRAMES section: which property is animated,
/// add/remove/jump at the playhead, the curve graph, easing for the key at
/// the playhead and a list of keys.
/// </summary>
internal sealed class KeyframePanel : UserControl
{
    private static readonly string[] PropertyNames =
    {
        "Rotation", "Zoom", "Position X", "Position Y",
        "Volume", "Adjustment strength"
    };

    private readonly IClipEditHost _host;
    private readonly ComboBox _propertyPicker;
    private readonly Button _previous, _add, _remove, _next;
    private readonly KeyframeCurveEditor _curve;
    private readonly KeyframeMotionPath _motionPath;
    private readonly KeyframeDopeSheet _dope;
    private readonly Button _pasteCurve;
    private readonly TextBlock _selectionCount;
    private static InspectorCurveClipboard? _curveClipboard;
    private readonly ComboBox _easingPicker;
    private readonly TextBlock _list;
    private bool _syncingEasing;
    private TimelineClip? _gestureClip;
    private ClipKeyframe[]? _acceptedKeys;

    private void BeginLinkedGesture()
    {
        _gestureClip = _host.SelectedClip;
        _acceptedKeys = _gestureClip?.Keyframes.ToArray();
        _host.BeginEdit();
    }

    private bool LinkedGestureChanged()
    {
        if (_gestureClip is not { } clip || _acceptedKeys is not { } before) return false;
        if (_host.SelectedClip != clip || _host.Project.LockedTracks[clip.TrackIndex] ||
            !LinkedAnimationEditing.TryMirror(_host.Project,clip,before))
        {
            clip.Keyframes.Clear();
            clip.Keyframes.AddRange(before);
            _host.SetStatus("Animation edit rejected: linked key collision, locked track or incompatible clip bounds.");
            _curve.InvalidateVisual();
            _dope.InvalidateVisual();
            return false;
        }
        _acceptedKeys = clip.Keyframes.ToArray();
        return true;
    }

    private void EndLinkedGesture()
    {
        _gestureClip = null;
        _acceptedKeys = null;
        _host.CommitEdit();
    }

    public KeyframePanel(IClipEditHost host)
    {
        _host = host;
        _curve = new KeyframeCurveEditor();
        var panel = new StackPanel { Spacing = 7 };
        panel.Children.Add(InspectorUi.SectionTitle("ANIMATION KEYFRAMES"));
        _propertyPicker = new ComboBox
        {
            ItemsSource = PropertyNames,
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _propertyPicker.SelectionChanged += (_, _) =>
        {
            var clip = _host.SelectedClip;
            RefreshList(clip);
            RefreshEasing(clip);
            _curve.Property = ActiveProperty;
            _curve.InvalidateVisual();
            if (_dope is not null)
            {
                _dope.ActiveProperty = ActiveProperty;
                _dope.InvalidateVisual();
            }
            UpdatePasteAvailability();
            _host.KeyframePropertyChanged(ActiveProperty);
        };
        panel.Children.Add(_propertyPicker);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        _previous = new Button { Content = "◀", Padding = new Thickness(9, 4) };
        _previous.Click += (_, _) => Jump(-1);
        _add = new Button { Content = "◆ Add / replace", Padding = new Thickness(7, 4) };
        _add.Click += (_, _) => AddAtPlayhead();
        _remove = new Button { Content = "Remove", Padding = new Thickness(7, 4) };
        _remove.Click += (_, _) => RemoveAtPlayhead();
        _next = new Button { Content = "▶", Padding = new Thickness(9, 4) };
        _next.Click += (_, _) => Jump(1);
        buttons.Children.Add(_previous);
        buttons.Children.Add(_add);
        buttons.Children.Add(_remove);
        buttons.Children.Add(_next);
        panel.Children.Add(buttons);

        _curve.EditStarting += BeginLinkedGesture;
        _curve.EditCompleted += EndLinkedGesture;
        _curve.AcceptEdit = LinkedGestureChanged;
        _curve.Edited += () =>
        {
            if (_gestureClip is { } clip) _host.ClipChangedLive(clip);
        };
        _curve.SeekRequested += _host.SeekTo;
        var graphMode = new ComboBox
        {
            ItemsSource = new[] { "Value graph", "Velocity graph (units/s)", "Spatial motion path" },
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var path = new KeyframeMotionPath();
        path.SeekRequested += _host.SeekTo;
        path.EditStarting += _host.BeginEdit;
        path.EditCompleted += _host.CommitEdit;
        path.Edited += () => { if (_host.SelectedClip is { } clip) _host.ClipChangedLive(clip); };
        _motionPath = path;
        graphMode.SelectionChanged += (_, _) =>
        {
            _curve.ShowVelocity = graphMode.SelectedIndex == 1;
            _curve.IsVisible = graphMode.SelectedIndex != 2;
            path.IsVisible = graphMode.SelectedIndex == 2;
            _curve.InvalidateVisual();
            path.InvalidateVisual();
        };
        panel.Children.Add(graphMode);
        panel.Children.Add(EditorTheme.Help("Choose Custom Bézier on an outgoing key, then drag its square handles in time/value. " +
            "Drag velocity slope handles; Ctrl+wheel zooms and Ctrl+Shift+wheel pans. Spatial graph edits paired X/Y keys."));
        var resetGraph = new Button { Content = "Fit graph" };
        resetGraph.Click += (_,_) => _curve.ResetView();
        panel.Children.Add(resetGraph);
        panel.Children.Add(_curve);
        path.IsVisible = false;
        panel.Children.Add(path);

        panel.Children.Add(InspectorUi.SectionTitle("DOPE SHEET · ALL ANIMATED PROPERTIES"));
        panel.Children.Add(EditorTheme.Help(
            "Click a diamond; Ctrl/Shift-click adds more across lanes. " +
            "Drag to move together, ←/→ nudges 1 frame (Shift: 10), " +
            "↑/↓ nudges values 1% (Shift: 10%). Ctrl+A selects all; Delete removes."));
        _dope = new KeyframeDopeSheet();
        _dope.ActiveProperty = ActiveProperty;
        _dope.EditStarting += BeginLinkedGesture;
        _dope.AcceptEdit = LinkedGestureChanged;
        _dope.Edited += () =>
        {
            if (_gestureClip is { } clip) _host.ClipChangedLive(clip);
        };
        _dope.EditCompleted += EndLinkedGesture;
        _dope.SeekRequested += _host.SeekTo;
        _dope.ActivePropertyRequested += property => ActiveProperty = property;
        _selectionCount = new TextBlock
        {
            FontSize = 10, Foreground = EditorTheme.Secondary,
            Text = "No diamonds selected"
        };
        _dope.SelectionChanged += () =>
        {
            _selectionCount.Text = _dope.SelectionCount == 0
                ? "No diamonds selected" : $"{_dope.SelectionCount} keyframe(s) selected";
        };
        panel.Children.Add(_dope);
        var multiToolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5
        };
        var selectAll = new Button { Content = "Select all", Classes = { "ghost" } };
        selectAll.Click += (_, _) => _dope.SelectAll();
        var deleteSelected = new Button { Content = "Delete selected", Classes = { "ghost" } };
        deleteSelected.Click += (_, _) =>
        {
            if (_host.SelectedClip is not { } clip) return;
            var count = _dope.RemoveSelected();
            if (count > 0) _host.ClipChanged(clip);
        };
        multiToolbar.Children.Add(selectAll);
        multiToolbar.Children.Add(deleteSelected);
        panel.Children.Add(multiToolbar);
        panel.Children.Add(_selectionCount);

        var curveToolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5
        };
        var copyCurve = new Button { Content = "Copy curve", Classes = { "ghost" } };
        copyCurve.Click += (_, _) =>
        {
            if (_host.SelectedClip is not { } clip) return;
            _curveClipboard = InspectorCurveClipboard.Copy(clip, ActiveProperty);
            _host.SetStatus(_curveClipboard is null
                ? "No keyframes on this property to copy."
                : $"Copied {_curveClipboard.Points.Count} {ActiveProperty} keys with easing.");
            UpdatePasteAvailability();
        };
        _pasteCurve = new Button { Content = "Paste curve", Classes = { "ghost" } };
        _pasteCurve.Click += (_, _) => PasteCurve();
        curveToolbar.Children.Add(copyCurve);
        curveToolbar.Children.Add(_pasteCurve);
        panel.Children.Add(curveToolbar);
        panel.Children.Add(EditorTheme.Help(
            "Pasting replaces the destination curve and anchors its first key " +
            "at the playhead. Compatible properties: same type, or Position X ↔ Y."));
        UpdatePasteAvailability();

        panel.Children.Add(new TextBlock
        {
            Text = "Interpolation leaving the keyframe at the playhead",
            FontSize = 11, Foreground = EditorTheme.Secondary
        });
        _easingPicker = new ComboBox
        {
            ItemsSource = new[] { "Linear", "Ease in", "Ease out", "Ease in + out", "Hold", "Custom Bézier" },
            SelectedIndex = 0, IsEnabled = false,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _easingPicker.SelectionChanged += (_, _) => ApplyEasing();
        panel.Children.Add(_easingPicker);
        var batchEasing = new ComboBox
        {
            ItemsSource = new[] { "Linear", "Ease in", "Ease out", "Ease in + out", "Hold", "Custom Bézier" },
            SelectedIndex = 3, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var applyBatch = new Button { Content = "Apply interpolation to selected keys" };
        applyBatch.Click += (_, _) =>
        {
            if (_host.SelectedClip is not { } clip || _host.Project.LockedTracks[clip.TrackIndex]
                || batchEasing.SelectedIndex < 0) return;
            if (_dope.SetSelectedEasing((KeyframeEasing)batchEasing.SelectedIndex) > 0)
                _host.ClipChanged(clip);
        };
        panel.Children.Add(batchEasing);
        panel.Children.Add(applyBatch);
        panel.Children.Add(InspectorUi.SectionTitle("ANIMATION PRESETS"));
        var presets = new ComboBox
        {
            ItemsSource = AnimationPresets.Names, SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var applyPreset = new Button { Content = "Apply to empty animation lanes" };
        applyPreset.Click += (_, _) =>
        {
            if (_host.SelectedClip is not { } clip || _host.Project.LockedTracks[clip.TrackIndex]
                || presets.SelectedIndex < 0) return;
            var keys = AnimationPresets.Create(clip, presets.SelectedIndex, _host.Project.FrameRate);
            if (keys.Count == 0)
            {
                _host.SetStatus("Preset needs compatible empty animation lanes and sufficient clip duration.");
                return;
            }
            _host.BeginEdit();
            clip.Keyframes.AddRange(keys);
            clip.Keyframes.Sort((a, b) => a.Time.CompareTo(b.Time));
            _host.CommitEdit();
            _host.ClipChanged(clip);
            _host.SetStatus("Animation preset applied.");
        };
        panel.Children.Add(presets);
        panel.Children.Add(applyPreset);
        var customName = new TextBox { Watermark = "Animation preset name" };
        var customPicker = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        List<UserAnimationPreset> custom = new();
        void ReloadPresets()
        {
            custom = UserAnimationPresets.Load();
            customPicker.ItemsSource = custom.Select(p => p.Name).ToArray();
            customPicker.SelectedIndex = custom.Count > 0 ? 0 : -1;
        }
        ReloadPresets();
        var saveCustom = new Button { Content = "Save clip animation as preset" };
        saveCustom.Click += (_,_) =>
        {
            if (_host.SelectedClip is not { } clip) return;
            try
            {
                var preset = UserAnimationPresets.Capture(clip,customName.Text ?? "");
                UserAnimationPresets.Save(custom.Where(p => !p.Name.Equals(preset.Name,StringComparison.OrdinalIgnoreCase)).Append(preset).ToList());
                ReloadPresets();
                _host.SetStatus("Saved animation preset.");
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
            { _host.SetStatus(ex.Message); }
        };
        var applyCustom = new Button { Content = "Apply saved preset to empty lanes" };
        applyCustom.Click += (_,_) =>
        {
            if (_host.SelectedClip is not { } clip || _host.Project.LockedTracks[clip.TrackIndex] ||
                customPicker.SelectedIndex < 0 || customPicker.SelectedIndex >= custom.Count) return;
            var keys = UserAnimationPresets.Fit(custom[customPicker.SelectedIndex],clip,_host.Project.FrameRate);
            if (keys.Count == 0) { _host.SetStatus("Preset cannot fit empty compatible lanes."); return; }
            BeginLinkedGesture();
            clip.Keyframes.AddRange(keys);
            clip.Keyframes.Sort((a,b) => a.Time.CompareTo(b.Time));
            var accepted=LinkedGestureChanged();
            EndLinkedGesture();
            if(accepted)_host.ClipChanged(clip);
        };
        var deleteCustom = new Button { Content = "Delete saved preset" };
        deleteCustom.Click += (_,_) =>
        {
            if (customPicker.SelectedIndex < 0 || customPicker.SelectedIndex >= custom.Count) return;
            try
            {
                UserAnimationPresets.Save(custom.Where((p,i) => i != customPicker.SelectedIndex).ToList());
                ReloadPresets();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { _host.SetStatus(ex.Message); }
        };
        panel.Children.Add(customName);
        panel.Children.Add(saveCustom);
        panel.Children.Add(customPicker);
        panel.Children.Add(applyCustom);
        panel.Children.Add(deleteCustom);

        _list = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 10,
            Foreground = Brush.Parse("#9DAEC7")
        };
        panel.Children.Add(_list);
        Content = panel;
    }

    /// <summary>The property the buttons, graph, list and timeline lane work on.</summary>
    public ClipKeyframeProperty ActiveProperty
    {
        get => (ClipKeyframeProperty)Math.Clamp(_propertyPicker.SelectedIndex, 0, PropertyNames.Length - 1);
        set => _propertyPicker.SelectedIndex = (int)value;
    }

    /// <summary>
    /// Enable controls for the selection. Adjustment layers only animate
    /// Adjustment strength, so the property follows the kind of clip; that
    /// change is a real property switch and updates the timeline lane.
    /// The heading, graph and help stay readable with nothing selected.
    /// </summary>
    public void ShowSelection(TimelineClip? clip, bool unlocked)
    {
        _propertyPicker.IsEnabled = clip is not null;
        if (clip?.IsAdjustmentLayer == true && ActiveProperty != ClipKeyframeProperty.AdjustmentStrength)
            ActiveProperty = ClipKeyframeProperty.AdjustmentStrength;
        else if (clip?.IsAdjustmentLayer != true && ActiveProperty == ClipKeyframeProperty.AdjustmentStrength)
            ActiveProperty = ClipKeyframeProperty.Rotation;
        _previous.IsEnabled = clip is not null;
        _next.IsEnabled = clip is not null;
        _add.IsEnabled = unlocked;
        _remove.IsEnabled = unlocked;
        _curve.IsEnabled = clip is null || unlocked;
        _dope.IsEnabled = clip is null || unlocked;
        _motionPath.IsEnabled = clip is null || unlocked;
        UpdatePasteAvailability();
    }

    /// <summary>Re-read keys, easing and the graph from the model.</summary>
    public void Sync(TimelineClip? clip)
    {
        RefreshList(clip);
        RefreshEasing(clip);
        _curve.EditedClip = clip;
        _curve.Property = ActiveProperty;
        _curve.PlayheadTime = _host.Project.PlayheadSeconds;
        _curve.FrameRate = _host.Project.FrameRate;
        _curve.InvalidateVisual();
        _motionPath.Show(clip, _host.Project.PlayheadSeconds);
        _dope.FrameRate = _host.Project.FrameRate;
        _dope.PlayheadTime = _host.Project.PlayheadSeconds;
        _dope.ActiveProperty = ActiveProperty;
        _dope.Show(clip);
        UpdatePasteAvailability();
    }

    public void InvalidateCurve()
    {
        _curve.InvalidateVisual();
        _dope.InvalidateVisual();
        _motionPath.InvalidateVisual();
    }

    private void UpdatePasteAvailability()
    {
        if (_pasteCurve is null) return;
        var clip = _host.SelectedClip;
        _pasteCurve.IsEnabled = _curveClipboard is not null && clip is not null &&
            !_host.Project.LockedTracks[clip.TrackIndex] &&
            clip.IsAdjustmentLayer ==
                (ActiveProperty == ClipKeyframeProperty.AdjustmentStrength) &&
            WithLinkedVolume(clip, ActiveProperty).All(item =>
                !_host.Project.LockedTracks[item.TrackIndex] &&
                _host.Project.PlayheadSeconds >= item.Start &&
                _host.Project.PlayheadSeconds <= item.Start+item.Duration &&
                _curveClipboard.CanPaste(item, ActiveProperty,
                    EffectSlider.ClipTime(_host.Project, item), _host.Project.FrameRate));
    }

    private void PasteCurve()
    {
        var clip = _host.SelectedClip;
        if (clip is null || _curveClipboard is null ||
            _host.Project.LockedTracks[clip.TrackIndex]) return;
        var property = ActiveProperty;
        if (clip.IsAdjustmentLayer !=
            (property == ClipKeyframeProperty.AdjustmentStrength))
        {
            _host.SetStatus("Select a compatible keyframe property for this clip.");
            return;
        }
        var targets = WithLinkedVolume(clip, property).ToArray();
        // Validate every linked clip before touching any curve. A shorter
        // companion audio clip must never be left half-pasted.
        if (targets.Any(item => _host.Project.LockedTracks[item.TrackIndex] ||
                _host.Project.PlayheadSeconds < item.Start || _host.Project.PlayheadSeconds > item.Start+item.Duration ||
                !_curveClipboard.CanPaste(item, property,
                EffectSlider.ClipTime(_host.Project, item), _host.Project.FrameRate)))
        {
            _host.SetStatus("Curve cannot be pasted here: incompatible properties " +
                "or keyframes extend past this clip. Move the playhead earlier.");
            return;
        }
        _host.BeginEdit();
        var changed = false;
        foreach (var item in targets)
            changed |= _curveClipboard.Paste(item, property,
                EffectSlider.ClipTime(_host.Project, item), _host.Project.FrameRate);
        _host.CommitEdit();
        if (changed) _host.ClipChanged(clip);
        _host.SetStatus(changed
            ? $"Pasted {_curveClipboard.Points.Count} frame-snapped keyframes to {property}."
            : "The curve could not be pasted.");
    }

    public void AddAtPlayhead()
    {
        var project = _host.Project;
        var clip = _host.SelectedClip;
        if (clip is null || project.PlayheadSeconds < clip.Start ||
            project.PlayheadSeconds > clip.Start + clip.Duration)
        {
            _host.SetStatus("Select a clip and move the playhead inside it to add a keyframe.");
            return;
        }
        var property = ActiveProperty;
        if (clip.IsAdjustmentLayer !=
            (property == ClipKeyframeProperty.AdjustmentStrength))
        {
            _host.SetStatus("Adjustment layers animate Adjustment strength. " +
                "Other clips use the ordinary transform or audio keyframes.");
            return;
        }
        var time = EffectSlider.ClipTime(project, clip);
        var value = clip.EffectValue(property, time);
        if (_host.Project.LockedTracks[clip.TrackIndex]) return;
        BeginLinkedGesture();
        clip.SetKeyframe(property,time,value);
        var accepted=LinkedGestureChanged();
        EndLinkedGesture();
        if(!accepted)return;
        _host.ClipChanged(clip);
        _host.SetStatus($"Added {property} keyframe at {time:0.00}s in {clip.Name}.");
    }

    public void RemoveAtPlayhead()
    {
        var clip = _host.SelectedClip;
        if (clip is null) return;
        var property = ActiveProperty;
        var time = EffectSlider.ClipTime(_host.Project, clip);
        if (_host.Project.LockedTracks[clip.TrackIndex]) return;
        BeginLinkedGesture();
        var changed = clip.RemoveKeyframe(property,time);
        if (changed && !LinkedGestureChanged()) { EndLinkedGesture(); return; }
        EndLinkedGesture();
        if (changed) _host.ClipChanged(clip);
        _host.SetStatus(changed ? "Keyframe removed." : "No keyframe at this playhead position.");
    }

    public void Jump(int direction)
    {
        var clip = _host.SelectedClip;
        if (clip is null) return;
        var property = ActiveProperty;
        var time = EffectSlider.ClipTime(_host.Project, clip);
        var frames = clip.Keyframes.Where(k => k.Property == property)
            .OrderBy(k => k.Time).ToArray();
        var tolerance = .5 / Math.Max(1,_host.Project.FrameRate);
        var target = direction < 0
            ? frames.LastOrDefault(k => k.Time < time - tolerance)
            : frames.FirstOrDefault(k => k.Time > time + tolerance);
        if (target is not null) _host.SeekTo(clip.Start + target.Time);
    }

    /// <summary>Volume keys apply to linked audio/video partners together.</summary>
    private IEnumerable<TimelineClip> WithLinkedVolume(TimelineClip clip, ClipKeyframeProperty property) =>
        property == ClipKeyframeProperty.VolumeDb && !string.IsNullOrEmpty(clip.LinkGroupId)
            ? TimelineEditing.WithLinkedClips(_host.Project, new[] { clip.Id })
            : new[] { clip };

    private ClipKeyframe? KeyAtPlayhead(TimelineClip? clip)
    {
        var project = _host.Project;
        if (clip is null || project.PlayheadSeconds < clip.Start ||
            project.PlayheadSeconds > clip.Start + clip.Duration) return null;
        var time = EffectSlider.ClipTime(project, clip);
        var tolerance = 0.5 / project.FrameRate + 1e-6;
        var property = ActiveProperty;
        return clip.Keyframes.FirstOrDefault(k =>
            k.Property == property && Math.Abs(k.Time - time) <= tolerance);
    }

    private void ApplyEasing()
    {
        if (_syncingEasing || _host.IsSyncing || _easingPicker.SelectedIndex < 0) return;
        var clip = _host.SelectedClip;
        var keyframe = KeyAtPlayhead(clip);
        if (clip is null || keyframe is null || _host.Project.LockedTracks[clip.TrackIndex]) return;
        var easing = (KeyframeEasing)_easingPicker.SelectedIndex;
        if (keyframe.Easing == easing) return;
        BeginLinkedGesture();
        clip.Keyframes.Remove(keyframe);
        clip.Keyframes.Add(keyframe with { Easing = easing });
        clip.Keyframes.Sort((a,b) => a.Time.CompareTo(b.Time));
        var accepted=LinkedGestureChanged();
        EndLinkedGesture();
        if(accepted)_host.ClipChanged(clip);
    }

    private void RefreshEasing(TimelineClip? clip)
    {
        var keyframe = KeyAtPlayhead(clip);
        _syncingEasing = true;
        try
        {
            _easingPicker.IsEnabled = keyframe is not null &&
                clip is not null && !_host.Project.LockedTracks[clip.TrackIndex];
            _easingPicker.SelectedIndex = (int)(keyframe?.Easing ?? KeyframeEasing.Linear);
        }
        finally { _syncingEasing = false; }
    }

    private void RefreshList(TimelineClip? clip)
    {
        if (clip is null)
        {
            _list.Text = "Select a timeline clip to edit animation.";
            return;
        }
        var property = ActiveProperty;
        var frames = clip.Keyframes.Where(k => k.Property == property)
            .OrderBy(k => k.Time).ToArray();
        _list.Text = frames.Length == 0
            ? $"No {property} keyframes. Add ◆ at the playhead to animate."
            : $"{frames.Length} {property} keyframes (clip-relative):\n" +
              string.Join("\n", frames.Take(12).Select(k =>
                  $"◆ {k.Time:0.00}s  →  {k.Value:0.##}  ·  {k.Easing}")) +
              (frames.Length > 12 ? $"\n… and {frames.Length - 12} more" : "");
    }
}
