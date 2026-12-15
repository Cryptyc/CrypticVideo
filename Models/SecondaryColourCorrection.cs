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

/// <summary>Fixed bounded slots preserve value equality across undo, JSON and cache snapshots.</summary>
public sealed record AdditionalSecondaryCorrections(
    SecondaryColourCorrection? Second = null,
    SecondaryColourCorrection? Third = null,
    SecondaryColourCorrection? Fourth = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsNeutral => (Second?.IsNeutral ?? true) &&
        (Third?.IsNeutral ?? true) && (Fourth?.IsNeutral ?? true);
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => (Second is null || SecondaryColourCorrection.IsValid(Second)) &&
        (Third is null || SecondaryColourCorrection.IsValid(Third)) &&
        (Fourth is null || SecondaryColourCorrection.IsValid(Fourth));
}

public static class SecondaryColourSlots
{
    public const int Count = 4;
    public static SecondaryColourCorrection? Get(ColorGrade grade, int slot) => slot switch
    {
        0 => grade.Secondary, 1 => grade.AdditionalSecondaries?.Second,
        2 => grade.AdditionalSecondaries?.Third, 3 => grade.AdditionalSecondaries?.Fourth,
        _ => throw new ArgumentOutOfRangeException(nameof(slot))
    };

    public static ColorGrade With(ColorGrade grade, int slot, SecondaryColourCorrection? correction)
    {
        if (slot == 0) return grade with { Secondary = correction };
        var more = grade.AdditionalSecondaries ?? new();
        more = slot switch
        {
            1 => more with { Second = correction }, 2 => more with { Third = correction },
            3 => more with { Fourth = correction }, _ => throw new ArgumentOutOfRangeException(nameof(slot))
        };
        return grade with { AdditionalSecondaries = more == new AdditionalSecondaryCorrections() ? null : more };
    }

    public static IEnumerable<SecondaryColourCorrection> Active(ColorGrade grade)
    {
        if (!grade.Enabled) yield break;
        for (int slot = 0; slot < Count; slot++)
            if (Get(grade, slot) is { IsNeutral: false } correction) yield return correction;
    }

    public static ColorGrade Without(ColorGrade grade) => grade with
        { Secondary = null, AdditionalSecondaries = null };

    public static ColorGrade Scale(ColorGrade original, ColorGrade result, double strength)
    {
        for (int slot = 0; slot < Count; slot++)
            if (Get(original, slot) is { } correction)
                result = With(result, slot, correction with
                {
                    HueShift = correction.HueShift * strength,
                    SaturationScale = 1 + (correction.SaturationScale - 1) * strength,
                    LightnessShift = correction.LightnessShift * strength
                });
        return result;
    }

    public static SecondaryColourCorrection Preset(int index, SecondaryColourCorrection current) => index switch
    {
        1 => current with { Hue = 28, HueWidth = 22, HueFeather = 20,
            SaturationMin = .12, SaturationMax = .85, LightnessMin = .12, LightnessMax = .88 },
        2 => current with { Hue = 210, HueWidth = 35, HueFeather = 20,
            SaturationMin = .15, SaturationMax = 1, LightnessMin = .15, LightnessMax = .9 },
        3 => current with { Hue = 110, HueWidth = 40, HueFeather = 20,
            SaturationMin = .15, SaturationMax = 1, LightnessMin = .05, LightnessMax = .95 },
        4 => current with { Hue = 0, HueWidth = 25, HueFeather = 20,
            SaturationMin = .2, SaturationMax = 1, LightnessMin = 0, LightnessMax = 1 },
        _ => current
    };
}
