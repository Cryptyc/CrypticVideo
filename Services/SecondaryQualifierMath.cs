using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Independent reference for the qualifier inspector and tests.</summary>
internal static class SecondaryQualifierMath
{
    public static (double Hue, double Saturation, double Lightness) Hsl(double r, double g, double b)
    {
        var hi = Math.Max(r, Math.Max(g, b));
        var lo = Math.Min(r, Math.Min(g, b));
        var d = hi - lo;
        var l = (hi + lo) / 2;
        if (d <= 0) return (0, 0, l);
        var h = 60 * (hi == r ? (g - b) / d : hi == g ? 2 + (b - r) / d : 4 + (r - g) / d);
        return ((h + 360) % 360, Math.Clamp(d / Math.Max(.000001, 1 - Math.Abs(2 * l - 1)), 0, 1), l);
    }

    public static double HueWeight(SecondaryColourCorrection q, double hue)
    {
        var d = Math.Abs(hue % 360 - q.Hue % 360);
        d = Math.Min(d, 360 - d);
        return q.HueWidth == 180 ? 1 : q.HueFeather == 0
            ? (d <= q.HueWidth ? 1 : 0)
            : Math.Clamp((q.HueWidth + q.HueFeather - d) / q.HueFeather, 0, 1);
    }

    public static double RangeWeight(double x, double low, double high, double feather)
    {
        if (feather == 0) return x >= low && x <= high ? 1 : 0;
        var a = low == 0 ? 1 : Math.Clamp((x - low + feather) / feather, 0, 1);
        var b = high == 1 ? 1 : Math.Clamp((high - x + feather) / feather, 0, 1);
        return Math.Min(a, b);
    }

    public static double Weight(SecondaryColourCorrection q, double hue, double saturation, double lightness) =>
        HueWeight(q, hue) * RangeWeight(saturation, q.SaturationMin, q.SaturationMax, q.RangeFeather) *
        RangeWeight(lightness, q.LightnessMin, q.LightnessMax, q.RangeFeather);

    public static (double R, double G, double B) Rgb(double h, double s, double l)
    {
        double Channel(double offset)
        {
            var k = (offset + (h + 360) % 360 / 30) % 12;
            return l - s * Math.Min(l, 1 - l) * Math.Max(-1, Math.Min(1, Math.Min(k - 3, 9 - k)));
        }
        return (Channel(0), Channel(8), Channel(4));
    }

    public static byte[] Matte(byte[] bgra, SecondaryColourCorrection qualifier, bool isolate)
    {
        var output = new byte[bgra.Length];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            var hsl = Hsl(bgra[i + 2] / 255.0, bgra[i + 1] / 255.0, bgra[i] / 255.0);
            var w = Weight(qualifier, hsl.Hue, hsl.Saturation, hsl.Lightness) * bgra[i + 3] / 255.0;
            for (int c = 0; c < 3; c++)
                output[i + c] = (byte)Math.Round((isolate ? bgra[i + c] : 255) * w);
            output[i + 3] = 255;
        }
        return output;
    }
}
