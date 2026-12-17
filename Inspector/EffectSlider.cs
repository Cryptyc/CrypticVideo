using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Controls;
using CrypticVideo.Services;

namespace CrypticVideo.Inspector;

/// <summary>
/// One labelled effect value: slider, typed number, unit and reset button.
/// Pure UI; <see cref="ForClip"/> connects it to the selected clip.
/// </summary>
internal sealed class EffectSlider : UserControl
{
    private readonly Slider _slider;
    private readonly TextBox _entry;
    private readonly TextBlock _animationState;
    // Inspector refreshes must never be interpreted as new user edits.
    // In particular, rebuilding a selected clip's current rotation/zoom
    // should not generate another keyframe or undo transaction.
    private bool _showingModelValue;
    private bool _settingReadout;
    private bool _entryEdited;
    private string? _boundClipId;

    /// <summary>Raised only for user edits (pointer, keyboard, text or Reset).
    /// Programmatic <see cref="Show"/> updates are deliberately silent.</summary>
    public event Action<double>? ValueChanged;

    public string Title { get; }
    public double DefaultValue { get; }

    public double Value
    {
        get => _slider.Value;
        set => _slider.Value = value;
    }

    public double Maximum
    {
        get => _slider.Maximum;
        set => _slider.Maximum = value;
    }

    public EffectSlider(string title, double minimum, double maximum,
        double defaultValue, string unit)
    {
        Title = title;
        DefaultValue = defaultValue;
        var layout = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            RowSpacing = 7,
            ColumnSpacing = 8
        };
        var heading = new WrapPanel { Orientation = Orientation.Horizontal };
        heading.Children.Add(new TextBlock
        {
            Text = title, FontSize = 12, FontWeight = FontWeight.Medium,
            Foreground = EditorTheme.Text, TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });
        _animationState = new TextBlock
        {
            Text = "STATIC", FontSize = 9,
            FontWeight = FontWeight.SemiBold,
            Foreground = EditorTheme.Secondary,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = AnimatedProperty(title) is not null
        };
        heading.Children.Add(_animationState);
        layout.Children.Add(heading);

        // Grading spans fractional ranges; keyboard and wheel adjustments
        // must not jump directly between extremes on these sliders.
        var grading = title is "Exposure" or "Contrast" or "Saturation" or
            "Vibrance" or "Gamma" or "Temperature" or "Tint" or
            "Shadows" or "Highlights" or "Wipe feather";
        _slider = new Slider
        {
            Minimum = minimum, Maximum = maximum, Value = defaultValue,
            SmallChange = grading ? 0.02 : title == "Zoom" ? 0.05 :
                title == "Volume" ? 0.5 : 1,
            LargeChange = grading ? 0.2 : title == "Zoom" ? 0.25 :
                title == "Volume" ? 3 : 10,
            HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 28,
            Margin = new Thickness(0, 2)
        };
        _entry = new TextBox
        {
            Text = Format(defaultValue), Width = 70, FontSize = 12,
            HorizontalContentAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(5, 3)
        };
        var unitLabel = new TextBlock
        {
            Text = unit, FontSize = 11, Foreground = EditorTheme.Secondary,
            VerticalAlignment = VerticalAlignment.Center
        };
        var reset = new Button
        {
            Content = "Reset", Classes = { "ghost" }, Padding = new Thickness(7, 4)
        };
        ToolTip.SetTip(reset, $"Reset {title} to {Format(defaultValue)} {unit}");
        ToolTip.SetTip(_entry, $"{title}: {Format(minimum)} to {Format(maximum)} {unit}. Enter commits; Escape cancels.");
        Avalonia.Automation.AutomationProperties.SetName(_entry, title + " value");
        Avalonia.Automation.AutomationProperties.SetName(_slider, title);
        Avalonia.Automation.AutomationProperties.SetName(reset, "Reset " + title);
        reset.Click += (_, _) => CommitUserValue(defaultValue);

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        right.Children.Add(_entry);
        right.Children.Add(unitLabel);
        Grid.SetColumn(right, 1);
        Grid.SetColumn(reset, 2);
        Grid.SetRow(_slider, 1);
        Grid.SetColumnSpan(_slider, 3);
        layout.Children.Add(right);
        layout.Children.Add(reset);
        layout.Children.Add(_slider);

        _entry.TextChanged += (_, _) =>
        {
            // Only typing is considered an uncommitted edit. Updating the
            // readout from a user drag or the selected clip is not typing.
            if (!_settingReadout) _entryEdited = true;
        };
        _slider.ValueChanged += (_, _) =>
        {
            if (_showingModelValue) return;
            SetReadout(_slider.Value);
            ValueChanged?.Invoke(_slider.Value);
        };

        // A user-specified value is a command to the clip model, not merely
        // an attempt to change Slider.Value. The Slider may already display
        // the target while the underlying clip has a different value (e.g.
        // after undo/redo, keyframe evaluation or an in-flight refresh).
        void CommitUserValue(double requested)
        {
            if (!double.IsFinite(requested)) return;
            var clamped = Math.Clamp(requested, _slider.Minimum, _slider.Maximum);
            _showingModelValue = true;
            try { _slider.Value = clamped; }
            finally { _showingModelValue = false; }
            SetReadout(clamped);
            ValueChanged?.Invoke(clamped);
        }

        void CommitEntry(bool explicitEnter)
        {
            // Losing focus after pressing Enter must never submit twice.
            // Enter itself is always an explicit command, including when
            // the text happens to match the already-visible slider value.
            if (!explicitEnter && !_entryEdited)
            {
                SetReadout(_slider.Value);
                return;
            }
            if (!double.TryParse(_entry.Text, NumberStyles.Float,
                    CultureInfo.CurrentCulture, out var value) ||
                !double.IsFinite(value))
            {
                SetReadout(_slider.Value);
                return;
            }
            CommitUserValue(value);
        }
        _entry.LostFocus += (_, _) => CommitEntry(explicitEnter: false);
        _entry.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                SetReadout(_slider.Value);
                e.Handled = true;
                return;
            }
            if (e.Key != Key.Enter) return;
            CommitEntry(explicitEnter: true);
            e.Handled = true;
        };

        Content = layout;
    }

    /// <summary>Synchronise the numeric control from the clip model without
    /// invoking ValueChanged and accidentally writing the value back. This
    /// is used after undo/redo, seeking, switching clips and edit commits.</summary>
    public void Show(double value, string? clipId = null)
    {
        if (!double.IsFinite(value)) return;
        var switchedClip = clipId != _boundClipId;
        _boundClipId = clipId;
        _showingModelValue = true;
        try
        {
            _slider.Value = Math.Clamp(value, _slider.Minimum, _slider.Maximum);
            // Preserve an uncommitted number while this same clip refreshes.
            // On selection change, immediately discard the old clip's text
            // so LostFocus cannot submit it to a different timeline clip.
            if (switchedClip || !_entry.IsFocused || !_entryEdited)
                SetReadout(_slider.Value);
        }
        finally { _showingModelValue = false; }
    }

    /// <summary>Distinguish an unkeyed fallback from a property evaluated
    /// between keys or a key exactly at the current playhead. This is
    /// presentation-only and never writes any animation state.</summary>
    public void ShowAnimationState(bool animated, bool atKeyframe)
    {
        if (!_animationState.IsVisible) return;
        _animationState.Text = !animated ? "STATIC" :
            atKeyframe ? "◆ KEYED" : "◇ ANIMATED";
        _animationState.Foreground = !animated ? EditorTheme.Secondary :
            atKeyframe ? EditorTheme.Accent : EditorTheme.Text;
    }

    private void SetReadout(double value)
    {
        _settingReadout = true;
        try { _entry.Text = Format(value); }
        finally { _settingReadout = false; }
        _entryEdited = false;
    }

    public static string Format(double number) =>
        number.ToString("0.##", CultureInfo.CurrentCulture);

    /// <summary>
    /// A slider that edits the selected clip. When the clip already animates
    /// the matching property, the change sets a keyframe at the playhead
    /// instead of the static value. Volume also moves linked partner clips.
    /// </summary>
    public static EffectSlider ForClip(IClipEditHost host, string title, double minimum,
        double maximum, double defaultValue, string unit, Action<TimelineClip, double> write)
    {
        var slider = new EffectSlider(title, minimum, maximum, defaultValue, unit);
        var property = AnimatedProperty(title);
        slider.ValueChanged += value =>
        {
            if (host.IsSyncing) return;
            var clip = host.SelectedClip;
            if (clip is null ||
                host.Project.LockedTracks[clip.TrackIndex]) return;
            var animated = property is { } p &&
                clip.Keyframes.Any(k => k.Property == p);
            var time = ClipTime(host.Project, clip);

            var volumeTargets = title == "Volume" ? LinkedAnimationEditing.Targets(host.Project,clip) : new[] {clip};
            if(title=="Volume")animated=volumeTargets.Any(c=>c.Keyframes.Any(k=>k.Property==ClipKeyframeProperty.VolumeDb));
            if (volumeTargets.Any(c => host.Project.LockedTracks[c.TrackIndex] ||
                (animated && (host.Project.PlayheadSeconds < c.Start || host.Project.PlayheadSeconds > c.Start+c.Duration)))) return;

            // Always deliver explicit user commands to the clip, including
            // Reset at a value the model already holds. A second Reset must
            // be able to invalidate an out-of-date preview, not be dropped
            // by a model/slider equality check. Undo snapshots already
            // discard unchanged states.
            host.BeginEffectEdit();
            if(title=="Volume" && animated)
            {
                if(!LinkedAnimationEditing.SetVolume(host.Project,clip,time,value))
                {host.SetStatus("Linked volume key edit rejected.");return;}
            }
            else if (property is ClipKeyframeProperty.Rotation or
                ClipKeyframeProperty.Zoom or ClipKeyframeProperty.PositionX or
                ClipKeyframeProperty.PositionY)
            {
                if(!ClipTransformEditing.Set(clip,property.Value,time,value))
                {host.SetStatus("Transform key edit rejected.");host.ClipChanged(clip);return;}
            }
            else if (animated && property is { } key)
            {
                var plan=ClipKeyframeMath.PlanKeyEdit(clip,key,time,value);
                if(plan is null){host.SetStatus("Animation key edit rejected.");host.ClipChanged(clip);return;}
                ClipKeyframeMath.ApplyKeyPlan(clip,plan);
            }
            else
                write(clip, value);

            if(title=="Volume"&&!animated)foreach(var linked in volumeTargets)linked.VolumeDb=value;
            host.MarkDirty();
            host.ClipChanged(clip);
        };
        return slider;
    }

    /// <summary>The keyframe property a slider edits, if it is animatable.</summary>
    public static ClipKeyframeProperty? AnimatedProperty(string title) => title switch
    {
        "Rotation" => ClipKeyframeProperty.Rotation,
        "Zoom" => ClipKeyframeProperty.Zoom,
        "Position X" => ClipKeyframeProperty.PositionX,
        "Position Y" => ClipKeyframeProperty.PositionY,
        "Volume" => ClipKeyframeProperty.VolumeDb,
        "Adjustment strength" => ClipKeyframeProperty.AdjustmentStrength,
        _ => null
    };

    /// <summary>The playhead in clip-relative seconds, snapped to a frame and kept inside the clip.</summary>
    public static double ClipTime(EditorProject project, TimelineClip clip) =>
        Math.Clamp(Math.Round((project.PlayheadSeconds - clip.Start) * project.FrameRate) /
            project.FrameRate, 0, clip.Duration);
}
