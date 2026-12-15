using Avalonia.Controls;
using Avalonia.Media;
using CrypticVideo.Models;

namespace CrypticVideo;

public partial class MainWindow
{
    private CheckBox? _secondaryEnabled;
    private Button? _secondaryReset;

    private Control BuildSecondaryColourPanel()
    {
        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(SectionTitle("HSL SECONDARY CORRECTION"));
        body.Children.Add(new TextBlock
        {
            Text = "Select a hue, saturation and lightness range, then adjust only " +
                "the selected colours. Hue width is a half-width; feather softens the edges. " +
                "The qualifier follows primary correction, wheels and curves, before the LUT. " +
                "Active secondaries use the colour-managed software renderer.",
            TextWrapping = TextWrapping.Wrap, FontSize = 11
        });
        _secondaryEnabled = new CheckBox { Content = "Enable secondary", IsChecked = true };
        _secondaryEnabled.IsCheckedChanged += (_, _) =>
        {
            if (_updatingEffects) return;
            SetWorkspaceGrade(g => g with
            {
                Secondary = (g.Secondary ?? new SecondaryColourCorrection()) with
                { Enabled = _secondaryEnabled.IsChecked == true }
            });
        };
        body.Children.Add(_secondaryEnabled);

        void Add(string name, double min, double max,
            Func<SecondaryColourCorrection, double> read,
            Func<SecondaryColourCorrection, double, SecondaryColourCorrection> write) =>
            AddWorkspaceSlider(body, name, min, max,
                g => read(g.Secondary ?? new SecondaryColourCorrection()),
                (g, v) => g with { Secondary = write(g.Secondary ?? new SecondaryColourCorrection(), v) });

        Add("Qualifier hue (°)", 0, 360, s => s.Hue, (s,v) => s with { Hue = v });
        Add("Hue half-width (°)", 1, 180, s => s.HueWidth, (s,v) => s with { HueWidth = v });
        Add("Hue feather (°)", 0, 180, s => s.HueFeather, (s,v) => s with { HueFeather = v });
        Add("Saturation minimum", 0, 1, s => s.SaturationMin,
            (s,v) => s with { SaturationMin = Math.Min(v, s.SaturationMax) });
        Add("Saturation maximum", 0, 1, s => s.SaturationMax,
            (s,v) => s with { SaturationMax = Math.Max(v, s.SaturationMin) });
        Add("Lightness minimum", 0, 1, s => s.LightnessMin,
            (s,v) => s with { LightnessMin = Math.Min(v, s.LightnessMax) });
        Add("Lightness maximum", 0, 1, s => s.LightnessMax,
            (s,v) => s with { LightnessMax = Math.Max(v, s.LightnessMin) });
        Add("Range feather", 0, .5, s => s.RangeFeather, (s,v) => s with { RangeFeather = v });
        Add("Secondary hue shift (°)", -180, 180, s => s.HueShift, (s,v) => s with { HueShift = v });
        Add("Secondary saturation", 0, 2, s => s.SaturationScale, (s,v) => s with { SaturationScale = v });
        Add("Secondary lightness", -.5, .5, s => s.LightnessShift, (s,v) => s with { LightnessShift = v });

        _secondaryReset = new Button { Content = "Reset secondary" };
        _secondaryReset.Click += (_, _) =>
        {
            var clip = ColorTarget();
            if (clip is not null)
                ApplyWorkspaceGrade(clip, clip.Grade with { Secondary = null });
        };
        body.Children.Add(_secondaryReset);
        return body;
    }

    private void SyncSecondaryColourPanel(ColorGrade grade, bool editable)
    {
        if (_secondaryEnabled is not null)
        {
            _secondaryEnabled.IsEnabled = editable;
            _secondaryEnabled.IsChecked = grade.Secondary?.Enabled ?? true;
        }
        if (_secondaryReset is not null)
            _secondaryReset.IsEnabled = editable && grade.Secondary is not null;
    }
}
