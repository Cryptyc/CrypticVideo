using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Shared FFmpeg expression builder for clip animation. FFmpeg's filter graph
/// parser requires escaped commas inside arithmetic functions.
/// </summary>
internal static class ClipEffectFilterBuilder
{
    public static string Number(double value) =>
        value.ToString("0.######", CultureInfo.InvariantCulture);

    public static string Preset(ClipEffectPreset effect) => effect switch
    {
        ClipEffectPreset.Grayscale => ",hue=s=0",
        ClipEffectPreset.Sepia =>
            ",colorchannelmixer=rr=.393:rg=.769:rb=.189:gr=.349:gg=.686:gb=.168:br=.272:bg=.534:bb=.131",
        ClipEffectPreset.Blur => ",gblur=sigma=2",
        ClipEffectPreset.Sharpen => ",unsharp=5:5:1",
        _ => ""
    };


    /// <summary>
    /// Non-destructive primary correction using standard FFmpeg 9 filters.
    /// Unchanged/disabled grades omit the entire chain.
    /// </summary>
    public static string ColourGrade(ColorGrade? grade, int bitDepth = 8)
    {
        if (grade is null || grade.IsNeutral) return "";
        if (!ColorGrade.IsValid(grade))
            throw new ArgumentOutOfRangeException(nameof(grade));
        var result = "";
        if (Math.Abs(grade.Exposure) > 1e-6)
            result += ",exposure=exposure=" + Number(grade.Exposure);
        if (Math.Abs(grade.Contrast - 1) > 1e-6 ||
            Math.Abs(grade.Saturation - 1) > 1e-6 ||
            Math.Abs(grade.Gamma - 1) > 1e-6)
            result += ",eq=contrast=" + Number(grade.Contrast) +
                ":saturation=" + Number(grade.Saturation) +
                ":gamma=" + Number(grade.Gamma);
        if (Math.Abs(grade.Vibrance) > 1e-6)
            result += ",vibrance=intensity=" + Number(grade.Vibrance);
        if (Math.Abs(grade.Temperature) > 1e-6 ||
            Math.Abs(grade.Tint) > 1e-6 ||
            Math.Abs(grade.Shadows) > 1e-6 ||
            Math.Abs(grade.Highlights) > 1e-6)
        {
            var red = grade.Temperature * .45;
            var green = -grade.Tint * .40;
            var blue = -grade.Temperature * .45;
            var shadows = grade.Shadows * .35;
            var highlights = grade.Highlights * .35;
            result += ",colorbalance=rs=" + Number(shadows) +
                ":gs=" + Number(shadows) + ":bs=" + Number(shadows) +
                ":rm=" + Number(red) + ":gm=" + Number(green) +
                ":bm=" + Number(blue) +
                ":rh=" + Number(highlights) + ":gh=" + Number(highlights) +
                ":bh=" + Number(highlights) + ":pl=0";
        }
        result += AdvancedColourFilterBuilder.Build(grade, bitDepth);
        return result;
    }

    public static double BaseValue(ClipEffects values, ClipKeyframeProperty property) => property switch
    {
        ClipKeyframeProperty.Rotation => values.RotationDegrees,
        ClipKeyframeProperty.Zoom => values.Zoom,
        ClipKeyframeProperty.PositionX => values.PositionX,
        ClipKeyframeProperty.PositionY => values.PositionY,
        ClipKeyframeProperty.AdjustmentStrength => values.AdjustmentStrength,
        _ => values.VolumeDb
    };

    // FFmpeg root() evaluates its argument with ld(0) as the candidate.
    // It is monotonic for ordered temporal controls. Default timing avoids
    // the solver entirely. Repeated roots avoid shared mutable registers
    // across composed filter expressions.
    internal static string CubicParameter(string fraction, double x1, double x2)
    {
        if (x1 == 1.0 / 3 && x2 == 2.0 / 3) return fraction;
        string N(double v) => v.ToString("G17", CultureInfo.InvariantCulture);
        var p = N(3 * x1); var q = N(3 * (x2 - 2 * x1)); var r = N(1 + 3 * (x1 - x2));
        return $"root(ld(0)*(({p})+ld(0)*(({q})+ld(0)*({r})))-({fraction})\\,1)";
    }

    // AVExpr state belongs to the filter's per-plane/per-slice expression.
    // Cache by timestamp with an explicit initialized flag (T may be zero
    // or negative). Registers 7–9 do not overlap root()'s register 0.
    internal static string CachePerFrame(string expression,string clock) =>
        $"if(eq(ld(9)\\,1)*eq(ld(7)\\,{clock})\\,ld(8)\\,st(8\\,({expression}));st(7\\,{clock});st(9\\,1);ld(8))";

    public static string Curve(ClipEffects values, IEnumerable<ClipKeyframe> keyframes,
        ClipKeyframeProperty property, string clock = "t")
    {
        var points = keyframes.Where(k => k.Property == property)
            .OrderBy(k => k.Time).ToArray();
        if (points.Length == 0) return Number(BaseValue(values, property));
        // Use round-trip precision for the entire curve when it contains custom
        // controls, including the segment-selection timestamps.
        var precise = points.Any(k => k.Easing == KeyframeEasing.Bezier);
        string N(double v) => precise ? v.ToString("G17", CultureInfo.InvariantCulture) : Number(v);
        var result = N(points[^1].Value);
        for (var i = points.Length - 2; i >= 0; i--)
        {
            var left = points[i];
            var right = points[i + 1];
            var start = N(left.Time);
            var end = N(right.Time);
            var a = N(left.Value);
            var delta = N(right.Value - left.Value);
            var fraction = $"(({clock}-({start}))/(({end})-({start})))";
            var eased = left.Easing switch
            {
                KeyframeEasing.EaseIn => $"({fraction})*({fraction})",
                KeyframeEasing.EaseOut =>
                    $"1-(1-({fraction}))*(1-({fraction}))",
                KeyframeEasing.EaseInOut =>
                    $"({fraction})*({fraction})*(3-2*({fraction}))",
                KeyframeEasing.Hold => "0",
                _ => fraction
            };
            var interpolated = $"({a}+({delta})*({eased}))";
            if (left.Easing == KeyframeEasing.Bezier)
            {
                var (b, c) = ClipKeyframeMath.BezierControls(left, right);
                // Horner form is the same polynomial with less expression
                // expansion. Parenthesize signed constants for shifted clocks.
                var p = 3 * (b - left.Value);
                var q = 3 * (left.Value - 2 * b + c);
                var r = right.Value - left.Value + 3 * (b - c);
                var u = CubicParameter(fraction, left.BezierTimeOut, left.BezierTimeIn);
                interpolated = $"(({a})+{u}*(({N(p)})+{u}*(({N(q)})+{u}*({N(r)}))))";
            }
            result = $"if(lt({clock}\\,{end})\\,{interpolated}\\,{result})";
        }
        return $"if(lt({clock}\\,{N(points[0].Time)})\\,{N(points[0].Value)}\\,{result})";
    }

    public static bool Animated(IEnumerable<ClipKeyframe> frames, ClipKeyframeProperty property) =>
        frames.Any(k => k.Property == property);

    public static string VolumeExpression(ClipEffects effects, IEnumerable<ClipKeyframe> frames)
    {
        var decibels = Curve(effects, frames, ClipKeyframeProperty.VolumeDb);
        // dB must be converted to linear amplitude before use in volume eval=frame.
        return $"pow(10\\,({decibels})/20)";
    }
}
