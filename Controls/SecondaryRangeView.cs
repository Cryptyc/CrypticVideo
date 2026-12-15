using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Controls;

/// <summary>Hue, saturation and lightness ramps with the exact qualifier weights.</summary>
internal sealed class SecondaryRangeView : Control
{
    private SecondaryColourCorrection _value = new();
    public SecondaryColourCorrection Value
    {
        get => _value;
        set { _value = value; InvalidateVisual(); }
    }
    public event Action<SecondaryColourCorrection>? Changed;
    public SecondaryRangeView() { Height = 72; }
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var width = Bounds.Width / 72;
        var height = Bounds.Height / 3;
        for (int row = 0; row < 3; row++)
        for (int col = 0; col < 72; col++)
        {
            var x = (col + .5) / 72;
            var h = row == 0 ? x * 360 : Value.Hue;
            var sat = row == 1 ? x : 1;
            var light = row == 2 ? x : .5;
            var rgb = SecondaryQualifierMath.Rgb(h, sat, light);
            var w = row switch
            {
                0 => SecondaryQualifierMath.HueWeight(Value, h),
                1 => SecondaryQualifierMath.RangeWeight(x, Value.SaturationMin, Value.SaturationMax, Value.RangeFeather),
                _ => SecondaryQualifierMath.RangeWeight(x, Value.LightnessMin, Value.LightnessMax, Value.RangeFeather)
            };
            var brush = new SolidColorBrush(Color.FromRgb(
                (byte)Math.Clamp(Math.Round(rgb.R * 255), 0, 255),
                (byte)Math.Clamp(Math.Round(rgb.G * 255), 0, 255),
                (byte)Math.Clamp(Math.Round(rgb.B * 255), 0, 255)));
            context.DrawRectangle(brush, null, new Rect(col * width, row * height, width + .5, height - 5));
            context.DrawRectangle(new SolidColorBrush(Color.FromRgb(220, 235, 255)), null,
                new Rect(col * width, (row + 1) * height - 4, width + .5, 3 * w));
        }
    }
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsEnabled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var p = e.GetPosition(this);
        var x = Math.Clamp(p.X / Bounds.Width, 0, 1);
        var row = Math.Clamp((int)(p.Y * 3 / Bounds.Height), 0, 2);
        var q = Value;
        Value = row switch
        {
            0 => q with { Hue = x * 360 },
            1 => Math.Abs(x - q.SaturationMin) <= Math.Abs(x - q.SaturationMax)
                ? q with { SaturationMin = Math.Min(x, q.SaturationMax) }
                : q with { SaturationMax = Math.Max(x, q.SaturationMin) },
            _ => Math.Abs(x - q.LightnessMin) <= Math.Abs(x - q.LightnessMax)
                ? q with { LightnessMin = Math.Min(x, q.LightnessMax) }
                : q with { LightnessMax = Math.Max(x, q.LightnessMin) }
        };
        Changed?.Invoke(Value);
        e.Handled = true;
    }
}
