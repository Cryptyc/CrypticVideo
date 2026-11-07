using CrypticVideo.Models;

namespace CrypticVideo.Models;

/// <summary>
/// Shared, deterministic keyframe evaluation for the property inspector,
/// draggable graph editor and FFmpeg expression generation.
/// </summary>
internal static class ClipKeyframeMath
{
    public static (double Min, double Max) Range(ClipKeyframeProperty property) =>
        property switch
        {
            ClipKeyframeProperty.Rotation => (-180, 180),
            ClipKeyframeProperty.Zoom => (.25, 4),
            ClipKeyframeProperty.PositionX => (-960, 960),
            ClipKeyframeProperty.PositionY => (-540, 540),
            ClipKeyframeProperty.VolumeDb => (-60, 12),
            _ => (0, 1)
        };

    public static double ClampValue(ClipKeyframeProperty property, double value)
    {
        var (min, max) = Range(property);
        return double.IsFinite(value) ? Math.Clamp(value, min, max) : min;
    }

    /// <summary>Outgoing interpolation mode belongs to the earlier keyframe.</summary>
    public static double Ease(double fraction, KeyframeEasing easing)
    {
        var t = Math.Clamp(fraction, 0, 1);
        return easing switch
        {
            KeyframeEasing.EaseIn => t * t,
            KeyframeEasing.EaseOut => 1 - (1 - t) * (1 - t),
            KeyframeEasing.EaseInOut => t * t * (3 - 2 * t),
            KeyframeEasing.Hold => 0,
            _ => t
        };
    }

    public static double Evaluate(ClipEffects original,
        IEnumerable<ClipKeyframe> keyframes, ClipKeyframeProperty property,
        double time)
    {
        var points = keyframes.Where(k => k.Property == property)
            .OrderBy(k => k.Time).ToArray();
        var initial = property switch
        {
            ClipKeyframeProperty.Rotation => original.RotationDegrees,
            ClipKeyframeProperty.Zoom => original.Zoom,
            ClipKeyframeProperty.PositionX => original.PositionX,
            ClipKeyframeProperty.PositionY => original.PositionY,
            _ => original.VolumeDb
        };
        if (points.Length == 0) return initial;
        if (time <= points[0].Time) return points[0].Value;
        for (var i = 1; i < points.Length; i++)
        {
            var before = points[i - 1];
            var after = points[i];
            if (time > after.Time) continue;
            // Hold jumps *on* the destination keyframe, not one frame late.
            if (time >= after.Time - 1e-9) return after.Value;
            var duration = after.Time - before.Time;
            if (duration <= 1e-9) return after.Value;
            var fraction = Ease((time - before.Time) / duration, before.Easing);
            return before.Value + fraction * (after.Value - before.Value);
        }
        return points[^1].Value;
    }
}
