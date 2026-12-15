using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Canonical FFmpeg lowering of HSL secondary correction. Qualify on the
/// input pixel, then blend corrected RGB with that same pixel. Use a
/// 16-bit planar RGB+alpha intermediate, not an 8-bit qualifier mask.
/// </summary>
internal static class SecondaryColourFilterBuilder
{
    private static string N(double v) => v.ToString("R", CultureInfo.InvariantCulture);

    private const string Input =
        "st(0,r(X,Y)/65535);st(1,g(X,Y)/65535);st(2,b(X,Y)/65535);" +
        "st(3,max(ld(0),max(ld(1),ld(2))));st(4,min(ld(0),min(ld(1),ld(2))));" +
        "st(5,ld(3)-ld(4));st(6,(ld(3)+ld(4))/2);" +
        "st(7,if(gt(ld(5),0),clip(ld(5)/max(0.000001,1-abs(2*ld(6)-1)),0,1),0));" +
        "st(8,if(gt(ld(5),0),mod(60*if(eq(ld(3),ld(0)),(ld(1)-ld(2))/ld(5)," +
        "if(eq(ld(3),ld(1)),2+(ld(2)-ld(0))/ld(5),4+(ld(0)-ld(1))/ld(5))),360),0));";

    private static string Range(string x, double low, double high, double feather)
    {
        if (low == 0 && high == 1) return "1";
        if (feather == 0) return $"between({x},{N(low)},{N(high)})";
        var lo = low == 0 ? "1" : $"clip(({x}-{N(low)}+{N(feather)})/{N(feather)},0,1)";
        var hi = high == 1 ? "1" : $"clip(({N(high)}-{x}+{N(feather)})/{N(feather)},0,1)";
        return $"min({lo},{hi})";
    }

    public static string Build(SecondaryColourCorrection? value)
    {
        if (value is null) return "";
        if (!SecondaryColourCorrection.IsValid(value))
            throw new ArgumentOutOfRangeException(nameof(value));
        if (value.IsNeutral) return "";

        var centre = N(value.Hue % 360);
        var distance = $"min(abs(ld(8)-{centre}),360-abs(ld(8)-{centre}))";
        var hue = value.HueWidth == 180 ? "1" : value.HueFeather == 0
            ? $"lte({distance},{N(value.HueWidth)})"
            : $"clip(({N(value.HueWidth)}+{N(value.HueFeather)}-{distance})/{N(value.HueFeather)},0,1)";
        var weight = hue + "*" +
            Range("ld(7)", value.SaturationMin, value.SaturationMax, value.RangeFeather) + "*" +
            Range("ld(6)", value.LightnessMin, value.LightnessMax, value.RangeFeather);

        // AVExpr has ten registers, local to each channel expression.
        // Compute HSL once in each channel and use the same input weight.
        var setup = Input + $"st(9,{weight});" +
            $"st(6,clip(ld(6)+({N(value.LightnessShift)}),0,1));" +
            $"st(7,clip(ld(7)*{N(value.SaturationScale)},0,1));" +
            $"st(8,mod(ld(8)+({N(value.HueShift)}),360));";
        string Channel(int original, int offset)
        {
            var k = $"mod({offset}+ld(8)/30,12)";
            var corrected = $"ld(6)-ld(7)*min(ld(6),1-ld(6))*max(-1,min(1,min(({k})-3,9-({k}))))";
            return setup +
                $"round(65535*clip(ld({original})+ld(9)*(({corrected})-ld({original})),0,1))";
        }

        // Single quotes protect expression commas and semicolons from the
        // filter graph parser. Only validated invariant numbers are embedded.
        return ",format=gbrap16le,geq=r='" + Channel(0, 0) +
            "':g='" + Channel(1, 8) + "':b='" + Channel(2, 4) +
            "':a='alpha(X,Y)':interpolation=nearest";
    }
}
