namespace CrypticVideo.Models;

/// <summary>
/// A circular HSL qualifier in the encoded working RGB space. The hue range
/// is a centre and half-width in degrees. Saturation and lightness are
/// normalized; feathers extend outside the selected interval. Corrections
/// are blended by the product of the three qualifier weights.
/// </summary>
public sealed record SecondaryColourCorrection(
    bool Enabled = true, double Hue = 0, double HueWidth = 30,
    double HueFeather = 15, double SaturationMin = .2,
    double SaturationMax = 1, double LightnessMin = 0,
    double LightnessMax = 1, double RangeFeather = .05,
    double HueShift = 0, double SaturationScale = 1,
    double LightnessShift = 0)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsNeutral => !Enabled ||
        (Math.Abs(HueShift) < 1e-6 &&
         Math.Abs(SaturationScale - 1) < 1e-6 &&
         Math.Abs(LightnessShift) < 1e-6);

    public static bool IsValid(SecondaryColourCorrection? value)
    {
        static bool In(double x, double min, double max) =>
            double.IsFinite(x) && x >= min && x <= max;
        return value is not null && In(value.Hue, 0, 360) &&
            In(value.HueWidth, 1, 180) && In(value.HueFeather, 0, 180) &&
            In(value.SaturationMin, 0, 1) && In(value.SaturationMax, 0, 1) &&
            value.SaturationMin <= value.SaturationMax &&
            In(value.LightnessMin, 0, 1) && In(value.LightnessMax, 0, 1) &&
            value.LightnessMin <= value.LightnessMax &&
            In(value.RangeFeather, 0, .5) && In(value.HueShift, -180, 180) &&
            In(value.SaturationScale, 0, 2) && In(value.LightnessShift, -.5, .5);
    }
}
