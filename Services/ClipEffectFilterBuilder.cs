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

    public static double BaseValue(ClipEffects values, ClipKeyframeProperty property) => property switch
    {
        ClipKeyframeProperty.Rotation => values.RotationDegrees,
        ClipKeyframeProperty.Zoom => values.Zoom,
        ClipKeyframeProperty.PositionX => values.PositionX,
        ClipKeyframeProperty.PositionY => values.PositionY,
        _ => values.VolumeDb
    };

    public static string Curve(ClipEffects values, IEnumerable<ClipKeyframe> keyframes,
        ClipKeyframeProperty property, string clock = "t")
    {
        var points = keyframes.Where(k => k.Property == property)
            .OrderBy(k => k.Time).ToArray();
        if (points.Length == 0) return Number(BaseValue(values, property));
        var result = Number(points[^1].Value);
        for (var i = points.Length - 2; i >= 0; i--)
        {
            var left = points[i];
            var right = points[i + 1];
            var start = Number(left.Time);
            var end = Number(right.Time);
            var a = Number(left.Value);
            var delta = Number(right.Value - left.Value);
            var fraction = $"(({clock}-{start})/({end}-{start}))";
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
            result = $"if(lt({clock}\\,{end})\\,{interpolated}\\,{result})";
        }
        return $"if(lt({clock}\\,{Number(points[0].Time)})\\,{Number(points[0].Value)}\\,{result})";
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
