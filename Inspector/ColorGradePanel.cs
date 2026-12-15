using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using CrypticVideo.Models;
using CrypticVideo.Controls;

namespace CrypticVideo.Inspector;

/// <summary>
/// The inspector's COLOUR CORRECTION &amp; GRADING section: a look preset,
/// enable and reset, and primary correction sliders. It sits inside the
/// video section, so it is hidden for audio and disabled on locked tracks
/// along with it. Curves, wheels and LUTs live in the Colour workspace.
/// </summary>
internal sealed class ColorGradePanel : UserControl
{
    private readonly IClipEditHost _host;
    private readonly ComboBox _look;
    private readonly CheckBox _enabled;
    private readonly List<(EffectSlider Slider, Func<ColorGrade, double> Read)> _sliders = new();

    public ColorGradePanel(IClipEditHost host)
    {
        _host = host;
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(InspectorUi.SectionTitle("PRIMARY COLOUR CONTROLS"));
        panel.Children.Add(EditorTheme.Help(
            "Adjust the base image before stacked filters and transitions."));

        var presetRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto")
        };
        presetRow.Children.Add(new TextBlock
        {
            Text = "Look",
            VerticalAlignment = VerticalAlignment.Center
        });
        _look = new ComboBox
        {
            ItemsSource = Enum.GetNames<ColorLook>(),
            SelectedIndex = 0,
            Width = 140
        };
        _look.SelectionChanged += (_, _) =>
        {
            if (_host.IsSyncing || _look.SelectedIndex < 0) return;
            var look = (ColorLook)_look.SelectedIndex;
            // A preset replaces the primary values but keeps the curves,
            // wheels and LUT set in the Colour workspace.
            Change(grade => look == grade.Look ? grade
                : look == ColorLook.Custom ? grade with { Look = ColorLook.Custom }
                : ColorGrade.FromLook(look, grade.Enabled) with
                {
                    Curves = grade.Curves,
                    Wheels = grade.Wheels,
                    CubeLutPath = grade.CubeLutPath,
                    Secondary = grade.Secondary,
                    AdditionalSecondaries = grade.AdditionalSecondaries
                });
        };
        Grid.SetColumn(_look, 1);
        presetRow.Children.Add(_look);
        panel.Children.Add(presetRow);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10
        };
        _enabled = new CheckBox
        {
            Content = "Enable grade",
            IsChecked = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        _enabled.IsCheckedChanged += (_, _) =>
        {
            if (_host.IsSyncing) return;
            var enabled = _enabled.IsChecked == true;
            Change(grade => grade with { Enabled = enabled });
        };
        actions.Children.Add(_enabled);

        var reset = new Button { Content = "Reset grade", Classes = { "ghost" },
            Padding = new Thickness(9, 5) };
        reset.Click += (_, _) => Change(_ => new ColorGrade());
        actions.Children.Add(reset);
        panel.Children.Add(actions);

        AddSlider(panel, "Exposure", -2, 2, 0, "stops",
            g => g.Exposure, (g, v) => g with { Exposure = v });
        AddSlider(panel, "Contrast", .5, 1.5, 1, "×",
            g => g.Contrast, (g, v) => g with { Contrast = v });
        AddSlider(panel, "Saturation", 0, 2, 1, "×",
            g => g.Saturation, (g, v) => g with { Saturation = v });
        AddSlider(panel, "Vibrance", -1, 1, 0, "",
            g => g.Vibrance, (g, v) => g with { Vibrance = v });
        AddSlider(panel, "Gamma", .5, 2, 1, "×",
            g => g.Gamma, (g, v) => g with { Gamma = v });
        AddSlider(panel, "Temperature", -1, 1, 0, "",
            g => g.Temperature, (g, v) => g with { Temperature = v });
        AddSlider(panel, "Tint", -1, 1, 0, "",
            g => g.Tint, (g, v) => g with { Tint = v });
        AddSlider(panel, "Shadows", -1, 1, 0, "",
            g => g.Shadows, (g, v) => g with { Shadows = v });
        AddSlider(panel, "Highlights", -1, 1, 0, "",
            g => g.Highlights, (g, v) => g with { Highlights = v });
        Content = panel;
    }

    private void AddSlider(StackPanel panel, string label, double minimum,
        double maximum, double neutral, string unit,
        Func<ColorGrade, double> read, Func<ColorGrade, double, ColorGrade> write)
    {
        // The record is immutable; changing one value keeps the others and
        // never touches linked audio clips. Any manual change is a custom look.
        var slider = EffectSlider.ForClip(_host, label, minimum, maximum, neutral, unit,
            (clip, value) => clip.Grade = write(clip.Grade, value) with { Look = ColorLook.Custom });
        panel.Children.Add(slider);
        _sliders.Add((slider, read));
    }

    /// <summary>Copy the clip's grade into the controls. Call while the host is syncing.</summary>
    public void Sync(TimelineClip? clip)
    {
        var grade = clip?.Grade ?? new ColorGrade();
        _look.SelectedIndex = (int)grade.Look;
        _enabled.IsChecked = grade.Enabled;
        foreach (var (slider, read) in _sliders)
            slider.Show(read(grade), clip?.Id);
    }

    /// <summary>Replace the selected video clip's grade as one undo step, if it changes.</summary>
    private void Change(Func<ColorGrade, ColorGrade> edit)
    {
        var clip = _host.SelectedClip;
        if (clip is null || clip.IsAudio || _host.Project.LockedTracks[clip.TrackIndex])
            return;
        var next = edit(clip.Grade);
        if (next == clip.Grade) return;
        _host.BeginEdit();
        clip.Grade = next;
        _host.CommitEdit();
        _host.ClipChanged(clip);
    }
}
