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

    /// <summary>Raised for every value change, including <see cref="Show"/>.</summary>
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
        layout.Children.Add(new TextBlock
        {
            Text = title, FontSize = 12, FontWeight = FontWeight.Medium,
            Foreground = EditorTheme.Text, TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        });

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
        ToolTip.SetTip(reset, $"Reset {title}");
        reset.Click += (_, _) => _slider.Value = defaultValue;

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

        _slider.ValueChanged += (_, _) =>
        {
            _entry.Text = Format(_slider.Value);
            ValueChanged?.Invoke(_slider.Value);
        };

        void CommitEntry()
        {
            if (double.TryParse(_entry.Text, NumberStyles.Float, CultureInfo.CurrentCulture,
                out var value) && double.IsFinite(value))
                _slider.Value = Math.Clamp(value, minimum, maximum);
            _entry.Text = Format(_slider.Value);
        }
        _entry.LostFocus += (_, _) => CommitEntry();
        _entry.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            CommitEntry();
            e.Handled = true;
        };

        Content = layout;
    }

    /// <summary>
    /// Display a model value. The number box is rewritten even when the
    /// value is unchanged, so text typed but not committed is discarded.
    /// </summary>
    public void Show(double value)
    {
        _slider.Value = value;
        _entry.Text = Format(value);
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
            if (clip is null) return;
            host.BeginEffectEdit();
            var animated = property is { } p && clip.Keyframes.Any(k => k.Property == p);
            var time = ClipTime(host.Project, clip);
            if (animated && property is { } key)
                clip.SetKeyframe(key, time, value);
            else
                write(clip, value);

            if (title == "Volume" && !string.IsNullOrEmpty(clip.LinkGroupId))
            {
                foreach (var linked in TimelineEditing.WithLinkedClips(host.Project, new[] { clip.Id }))
                {
                    if (linked.Id == clip.Id) continue;
                    if (animated) linked.SetKeyframe(ClipKeyframeProperty.VolumeDb, time, value);
                    else linked.VolumeDb = value;
                }
            }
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
