using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>HSL qualification in encoded working RGB. HDR applies a colour
/// delta directly to the original limited-range Rec.2020 YUV codes, avoiding
/// a destructive whole-image RGB gamut conversion.</summary>
internal static class SecondaryColourFilterBuilder
{
    private static string N(double v) => v.ToString("R", CultureInfo.InvariantCulture);
    private const string RgbInput =
        "st(0,r(X,Y)/65535);st(1,g(X,Y)/65535);st(2,b(X,Y)/65535);";
    // BT.2020 non-constant luminance, 10-bit limited-range. Do not clamp the
    // decoded components: out-of-gamut/extended-range samples are bypassed.
    private const string HdrInput =
        "st(0,(lum(X,Y)-64)/876);st(1,(cb(X,Y)-512)/896);st(2,(cr(X,Y)-512)/896);" +
        "st(3,ld(0)+1.4746*ld(2));st(4,ld(0)+1.8814*ld(1));" +
        "st(1,(ld(0)-0.2627*ld(3)-0.0593*ld(4))/0.678);st(0,ld(3));st(2,ld(4));";
    private const string HslBase =
        "st(3,max(ld(0),max(ld(1),ld(2))));st(4,min(ld(0),min(ld(1),ld(2))));" +
        "st(5,ld(3)-ld(4));st(6,(ld(3)+ld(4))/2);" +
        "st(7,if(gt(ld(5),0),clip(ld(5)/max(0.000001,1-abs(2*ld(6)-1)),0,1),0));";
    private const string Hue =
        "st(8,if(gt(ld(5),0),mod(60*if(eq(ld(3),ld(0)),(ld(1)-ld(2))/ld(5)," +
        "if(eq(ld(3),ld(1)),2+(ld(2)-ld(0))/ld(5),4+(ld(0)-ld(1))/ld(5))),360),0));";
    private const string InGamut = "between(ld(0),-0.000001,1.000001)*between(ld(1),-0.000001,1.000001)*between(ld(2),-0.000001,1.000001)";

    private static string Range(string x, double low, double high, double feather)
    {
        if (low == 0 && high == 1) return "1";
        if (feather == 0) return $"between({x},{N(low)},{N(high)})";
        var lo = low == 0 ? "1" : $"clip(({x}-{N(low)}+{N(feather)})/{N(feather)},0,1)";
        var hi = high == 1 ? "1" : $"clip(({N(high)}-{x}+{N(feather)})/{N(feather)},0,1)";
        return $"min({lo},{hi})";
    }

    private static string Weight(SecondaryColourCorrection value)
    {
        var centre = N(value.Hue % 360);
        var distance = "min(ld(3),360-ld(3))";
        var hue = value.HueWidth == 180 ? "1" : value.HueFeather == 0
            ? $"lte({distance},{N(value.HueWidth)})"
            : $"clip(({N(value.HueWidth)}+{N(value.HueFeather)}-{distance})/{N(value.HueFeather)},0,1)";
        var range = Range("ld(7)", value.SaturationMin, value.SaturationMax, value.RangeFeather)
            + "*" + Range("ld(6)", value.LightnessMin, value.LightnessMax, value.RangeFeather);
        // Range rejection is cheaper than circular hue qualification.
        return HslBase + $"st(9,{range});if(gt(ld(9),0),{Hue}" +
            $"st(3,abs(ld(8)-{centre}));st(9,ld(9)*({hue})),0);";
    }

    private static string Correction(SecondaryColourCorrection value) =>
        $"st(6,clip(ld(6)+({N(value.LightnessShift)}),0,1));" +
        $"st(7,clip(ld(7)*{N(value.SaturationScale)},0,1));" +
        $"st(8,mod(ld(8)+({N(value.HueShift)}),360));";

    private static string Corrected(int offset)
    {
        // Store the hue-sector coordinate once instead of evaluating mod twice.
        var k = $"mod({offset}+ld(8)/30,12)";
        return $"st(5,{k});ld(6)-ld(7)*min(ld(6),1-ld(6))*max(-1,min(1,min(ld(5)-3,9-ld(5))))";
    }

    // Fixed at process start. An explicitly configured patched FFmpeg is
    // required; stock builds retain the independently tested reference.
    internal static bool CompiledEnabled { get; } =
        string.Equals(Environment.GetEnvironmentVariable("CRYPTICVIDEO_COMPILED_SECONDARIES"), "1", StringComparison.Ordinal);

    internal static string BuildStack(IReadOnlyList<SecondaryColourCorrection> values, int bitDepth,
        bool? compiled = null)
    {
        if (values.Count > SecondaryColourSlots.Count || values.Any(v => !SecondaryColourCorrection.IsValid(v)))
            throw new ArgumentException("Invalid secondary stack.");
        var active = values.Where(v => !v.IsNeutral).ToArray();
        if (active.Length == 0) return "";
        if (!(compiled ?? CompiledEnabled))
            return string.Concat(active.Select(v => Build(v, bitDepth)));
        string Pack(SecondaryColourCorrection v) => string.Join("/", new[] { v.Hue % 360,
            v.HueWidth, v.HueFeather, v.SaturationMin, v.SaturationMax, v.LightnessMin,
            v.LightnessMax, v.RangeFeather, v.HueShift, v.SaturationScale, v.LightnessShift }.Select(N));
        return ",format=" + (bitDepth == 10 ? "yuva444p10le" : "gbrap16le") +
            ",cvqualifier=slots='" + string.Join("|", active.Select(Pack)) + "'";
    }

    public static string Build(SecondaryColourCorrection? value, int bitDepth = 8)
    {
        if (value is null) return "";
        if (!SecondaryColourCorrection.IsValid(value))
            throw new ArgumentOutOfRangeException(nameof(value));
        if (value.IsNeutral) return "";

        var setup = Weight(value);
        if (bitDepth == 10)
        {
            // RGB deltas are weighted before encoding them back to the
            // original YUV sample. Weight zero returns the original code
            // without rounding or converting it through a bounded RGB image.
            var delta = Correction(value) +
                $"st(3,({Corrected(0)})-ld(0));" +
                $"st(4,({Corrected(8)})-ld(1));" +
                $"st(5,({Corrected(4)})-ld(2));" +
                "st(6,0.2627*ld(3)+0.678*ld(4)+0.0593*ld(5));";
            string Channel(string original, string change) =>
                HdrInput + $"if({InGamut},{setup}if(gt(ld(9),0),{delta}" +
                $"round(clip({original}+ld(9)*({change}),0,1023)),{original}),{original})";
            return ",format=yuva444p10le,geq=lum='" + Channel("lum(X,Y)", "876*ld(6)") +
                "':cb='" + Channel("cb(X,Y)", "896*(ld(5)-ld(6))/1.8814") +
                "':cr='" + Channel("cr(X,Y)", "896*(ld(3)-ld(6))/1.4746") +
                "':a='alpha(X,Y)':interpolation=nearest";
        }
        string RgbChannel(int original, int offset, string sample) =>
            RgbInput + setup + $"if(gt(ld(9),0),{Correction(value)}" +
            $"round(65535*clip(ld({original})+ld(9)*(({Corrected(offset)})-ld({original})),0,1)),{sample})";
        return ",format=gbrap16le,geq=r='" + RgbChannel(0, 0, "r(X,Y)") +
            "':g='" + RgbChannel(1, 8, "g(X,Y)") + "':b='" + RgbChannel(2, 4, "b(X,Y)") +
            "':a='alpha(X,Y)':interpolation=nearest";
    }
}
