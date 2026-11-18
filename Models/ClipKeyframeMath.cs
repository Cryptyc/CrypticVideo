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
            ClipKeyframeProperty.AdjustmentStrength => (0, 1),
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

    /// <summary>
    /// Trim/rebase keyframes when a clip is split or a source-in changes.
    /// For a partial ease segment, interpolate a small bounded number of
    /// linear samples so the cropped fragment keeps the original curve shape
    /// instead of restarting EaseIn/EaseOut at its new first frame.
    /// Full segments retain their editable easing modes and points.
    /// </summary>
    public static IReadOnlyList<ClipKeyframe> CropAndRebase(
        ClipEffects initial, IEnumerable<ClipKeyframe> original,
        ClipKeyframeProperty property, double from, double to,
        double frameRate = 30)
    {
        var points = original.Where(k => k.Property == property)
            .OrderBy(k => k.Time).ToArray();
        if (points.Length == 0) return Array.Empty<ClipKeyframe>();

        var rate = Math.Max(1, frameRate);
        var duration = Math.Max(0, to - from);
        var selected = new Dictionary<long, ClipKeyframe>();
        long Frame(double seconds) => (long)Math.Round(seconds * rate);
        void Insert(ClipKeyframe keyframe) =>
            selected[Frame(keyframe.Time)] = keyframe;

        var startMode = points.LastOrDefault(k => k.Time <= from)?.Easing ??
            KeyframeEasing.Linear;
        Insert(new ClipKeyframe(property, 0,
            Evaluate(initial, points, property, from), startMode));
        foreach (var point in points.Where(k => k.Time >= from && k.Time <= to))
            Insert(point with { Time = point.Time - from });
        var endMode = points.FirstOrDefault(k => Math.Abs(k.Time - to) < 1e-8)?.Easing ??
            KeyframeEasing.Linear;
        Insert(new ClipKeyframe(property, duration,
            Evaluate(initial, points, property, to), endMode));

        for (var index = 0; index + 1 < points.Length; index++)
        {
            var left = points[index];
            var right = points[index + 1];
            if (left.Easing is KeyframeEasing.Linear or KeyframeEasing.Hold)
                continue;
            var begin = Math.Max(from, left.Time);
            var end = Math.Min(to, right.Time);
            if (end <= begin || (begin <= left.Time && end >= right.Time))
                continue;

            // Preserve the exact original eased segment at frame boundaries
            // with a bounded approximation only where it was cropped.
            var steps = Math.Min(32, Math.Max(2,
                (int)Math.Round((end - begin) * rate)));
            var beginFrame = Frame(begin - from);
            if (selected.TryGetValue(beginFrame, out var first))
                selected[beginFrame] = first with { Easing = KeyframeEasing.Linear };
            for (var step = 1; step < steps; step++)
            {
                var time = begin + (end - begin) * step / steps;
                var localTime = Math.Clamp(Math.Round((time - from) * rate) / rate,
                    0, duration);
                Insert(new ClipKeyframe(property, localTime,
                    Evaluate(initial, points, property, from + localTime)));
            }
        }
        return selected.Values.OrderBy(k => k.Time).ToArray();
    }

    public static double BaseValue(ClipEffects original, ClipKeyframeProperty property) =>
        property switch
        {
            ClipKeyframeProperty.Rotation => original.RotationDegrees,
            ClipKeyframeProperty.Zoom => original.Zoom,
            ClipKeyframeProperty.PositionX => original.PositionX,
            ClipKeyframeProperty.PositionY => original.PositionY,
            ClipKeyframeProperty.AdjustmentStrength => original.AdjustmentStrength,
            _ => original.VolumeDb
        };

    /// <summary>Draw-path helper: evaluate pre-sorted points without per-pixel allocations.</summary>
    public static double EvaluateSorted(double initial, IReadOnlyList<ClipKeyframe> points,
        double time)
    {
        if (points.Count == 0) return initial;
        if (time <= points[0].Time) return points[0].Value;
        for (var i = 1; i < points.Count; i++)
        {
            var before = points[i - 1];
            var after = points[i];
            if (time > after.Time) continue;
            if (time >= after.Time - 1e-9) return after.Value;
            var duration = after.Time - before.Time;
            if (duration <= 1e-9) return after.Value;
            var fraction = Ease((time - before.Time) / duration, before.Easing);
            return before.Value + fraction * (after.Value - before.Value);
        }
        return points[^1].Value;
    }

    public static double Evaluate(ClipEffects original,
        IEnumerable<ClipKeyframe> keyframes, ClipKeyframeProperty property,
        double time)
    {
        var points = keyframes.Where(k => k.Property == property)
            .OrderBy(k => k.Time).ToArray();
        return EvaluateSorted(BaseValue(original, property), points, time);
    }
}
