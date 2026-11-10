using Avalonia;
using Avalonia.Controls;
using CrypticVideo.Models;

namespace CrypticVideo;

/// <summary>
/// Primary colour correction controls. All clip changes are handled by the
/// existing inspector transaction/preview-refresh pipeline, with disabled
/// controls automatically inherited from the containing video section.
/// </summary>
public partial class MainWindow
{
    private readonly Dictionary<string, (Slider Slider, TextBox Entry)> _gradeControls = new();
    private ComboBox? _colorLookPicker;
    private CheckBox? _colorGradeEnabled;

    private Control BuildColorGradePanel()
    {
        _gradeControls.Clear();
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(SectionTitle("COLOUR CORRECTION & GRADING"));

        var presetRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto")
        };
        presetRow.Children.Add(new TextBlock
        {
            Text = "Look",
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        });
        _colorLookPicker = new ComboBox
        {
            ItemsSource = Enum.GetNames<ColorLook>(),
            SelectedIndex = 0,
            Width = 140
        };
        _colorLookPicker.SelectionChanged += (_, _) =>
        {
            if (_updatingEffects || _colorLookPicker.SelectedIndex < 0) return;
            var clip = SelectedClip();
            if (clip is null || clip.IsAudio || _project.LockedTracks[clip.TrackIndex])
                return;
            var look = (ColorLook)_colorLookPicker.SelectedIndex;
            if (look == clip.Grade.Look) return;
            BeginEdit();
            clip.Grade = look == ColorLook.Custom
                ? clip.Grade with { Look = ColorLook.Custom }
                : ColorGrade.FromLook(look, clip.Grade.Enabled) with
                {
                    Curves = clip.Grade.Curves,
                    Wheels = clip.Grade.Wheels,
                    CubeLutPath = clip.Grade.CubeLutPath
                };
            CommitEdit();
            QueueEffectRefresh(clip);
        };
        Grid.SetColumn(_colorLookPicker, 1);
        presetRow.Children.Add(_colorLookPicker);
        panel.Children.Add(presetRow);

        var actions = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 10
        };
        _colorGradeEnabled = new CheckBox
        {
            Content = "Enable grade",
            IsChecked = true,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        _colorGradeEnabled.IsCheckedChanged += (_, _) =>
        {
            if (_updatingEffects) return;
            var clip = SelectedClip();
            if (clip is null || clip.IsAudio || _project.LockedTracks[clip.TrackIndex])
                return;
            var enabled = _colorGradeEnabled.IsChecked == true;
            if (clip.Grade.Enabled == enabled) return;
            BeginEdit();
            clip.Grade = clip.Grade with { Enabled = enabled };
            CommitEdit();
            QueueEffectRefresh(clip);
        };
        actions.Children.Add(_colorGradeEnabled);

        var reset = new Button { Content = "Reset grade", Padding = new Thickness(7, 3) };
        reset.Click += (_, _) =>
        {
            var clip = SelectedClip();
            if (clip is null || clip.IsAudio || _project.LockedTracks[clip.TrackIndex] ||
                clip.Grade == new ColorGrade()) return;
            BeginEdit();
            clip.Grade = new ColorGrade();
            CommitEdit();
            QueueEffectRefresh(clip);
        };
        actions.Children.Add(reset);
        panel.Children.Add(actions);

        AddGradeSlider(panel, "Exposure", -2, 2, 0, "stops",
            (grade, value) => grade with { Exposure = value });
        AddGradeSlider(panel, "Contrast", .5, 1.5, 1, "×",
            (grade, value) => grade with { Contrast = value });
        AddGradeSlider(panel, "Saturation", 0, 2, 1, "×",
            (grade, value) => grade with { Saturation = value });
        AddGradeSlider(panel, "Vibrance", -1, 1, 0, "",
            (grade, value) => grade with { Vibrance = value });
        AddGradeSlider(panel, "Gamma", .5, 2, 1, "×",
            (grade, value) => grade with { Gamma = value });
        AddGradeSlider(panel, "Temperature", -1, 1, 0, "",
            (grade, value) => grade with { Temperature = value });
        AddGradeSlider(panel, "Tint", -1, 1, 0, "",
            (grade, value) => grade with { Tint = value });
        AddGradeSlider(panel, "Shadows", -1, 1, 0, "",
            (grade, value) => grade with { Shadows = value });
        AddGradeSlider(panel, "Highlights", -1, 1, 0, "",
            (grade, value) => grade with { Highlights = value });
        return panel;
    }

    private void AddGradeSlider(StackPanel panel, string label, double minimum,
        double maximum, double neutral, string unit,
        Func<ColorGrade, double, ColorGrade> update)
    {
        panel.Children.Add(BuildEffectControl(label, minimum, maximum, neutral, unit,
            (clip, value) =>
            {
                // The record is immutable; changing one control doesn't
                // discard other values or modify linked audio clips.
                clip.Grade = update(clip.Grade, value) with { Look = ColorLook.Custom };
            }, out var slider, out var entry));
        _gradeControls.Add(label, (slider, entry));
    }

    private void SyncColorGradeControls(TimelineClip? clip)
    {
        // UpdateInspector calls this with _updatingEffects set, so switching
        // clips and undo/redo never fires spurious grading transactions.
        var grade = clip?.Grade ?? new ColorGrade();
        if (_colorLookPicker is not null)
            _colorLookPicker.SelectedIndex = (int)grade.Look;
        if (_colorGradeEnabled is not null)
            _colorGradeEnabled.IsChecked = grade.Enabled;
        foreach (var (name, controls) in _gradeControls)
        {
            var value = name switch
            {
                "Exposure" => grade.Exposure,
                "Contrast" => grade.Contrast,
                "Saturation" => grade.Saturation,
                "Vibrance" => grade.Vibrance,
                "Gamma" => grade.Gamma,
                "Temperature" => grade.Temperature,
                "Tint" => grade.Tint,
                "Shadows" => grade.Shadows,
                "Highlights" => grade.Highlights,
                _ => 0
            };
            SetEffectValue(controls.Slider, controls.Entry, value);
        }
    }
}
