using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;

namespace CrypticVideo.Inspector;

/// <summary>Explicit numeric commit for sliders. Losing focus discards an
/// unfinished value, so rebuilding a row cannot submit it to another clip.</summary>
internal static class InspectorNumericEntry
{
    internal static bool TryRead(string? text, double min, double max, CultureInfo culture, out double value) =>
        double.TryParse(text, NumberStyles.Float, culture, out value) &&
        double.IsFinite(value) && value >= min && value <= max;

    internal static TextBox ForSlider(Slider slider, string label, string unit, double width = 78, Action? commit = null)
    {
        var entry = new TextBox { Width = width, FontSize = 11, IsEnabled = slider.IsEnabled,
            VerticalAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Right };
        string Format() => slider.Value.ToString("0.###", CultureInfo.CurrentCulture);
        void Reset() => entry.Text = Format();
        Reset();
        AutomationProperties.SetName(slider, label);
        AutomationProperties.SetName(entry, label + " value");
        var tip = $"{label} ({slider.Minimum:0.###}–{slider.Maximum:0.###} {unit}). Enter commits; Escape or leaving the field cancels.";
        ToolTip.SetTip(entry, tip);
        ToolTip.SetTip(slider, tip);
        slider.ValueChanged += (_, _) => Reset();
        slider.PropertyChanged += (_, e) =>
        {
            if (e.Property == Control.IsEnabledProperty) entry.IsEnabled = slider.IsEnabled;
        };
        entry.LostFocus += (_, _) => Reset();
        entry.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                if (slider.IsEnabled && TryRead(entry.Text, slider.Minimum, slider.Maximum, CultureInfo.CurrentCulture, out var value))
                {
                    slider.Value = value;
                    commit?.Invoke();
                }
                Reset();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape) { Reset(); e.Handled = true; }
        };
        return entry;
    }
}
