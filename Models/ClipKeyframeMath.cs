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

    // Control values are bounded before evaluating: convex combinations keep
    // every frame within the property range, including deliberate overshoot.
    public static (double Out, double In) BezierControls(ClipKeyframe left, ClipKeyframe right)
    {
        var (min, max) = Range(left.Property);
        var span = max - min;
        double Offset(double v) => double.IsFinite(v) ? Math.Clamp(v, -1, 1) * span : 0;
        return (ClampValue(left.Property, left.Value + Offset(left.BezierOut)),
            ClampValue(left.Property, right.Value + Offset(left.BezierIn)));
    }

    public static double Cubic(double a, double b, double c, double d, double t)
    {
        var u = 1 - t;
        return u * u * u * a + 3 * u * u * t * b +
            3 * u * t * t * c + t * t * t * d;
    }

    public static bool ValidTimeControls(double x1, double x2) =>
        double.IsFinite(x1) && double.IsFinite(x2) && x1 >= 0 && x2 <= 1 && x1 <= x2;

    public static double TimeParameter(double fraction, double x1, double x2)
    {
        var t = Math.Clamp(fraction, 0, 1);
        if (t == 0 || t == 1 || (x1 == 1.0 / 3 && x2 == 2.0 / 3)) return t;
        if (!ValidTimeControls(x1, x2)) return t;
        double lo = 0, hi = 1;
        for (var i = 0; i < 48; i++)
        {
            var mid = (lo + hi) * .5;
            if (Cubic(0, x1, x2, 1, mid) < t) lo = mid;
            else hi = mid;
        }
        return (lo + hi) * .5;
    }

    public static double CubicDerivative(double a, double b, double c, double d, double t)
    {
        var u = 1 - t;
        return 3 * (u * u * (b - a) + 2 * u * t * (c - b) + t * t * (d - c));
    }

    // Restrict either coordinate of a cubic to [u0,u1] without resampling.
    public static (double A, double B, double C, double D) Subcurve(
        double a, double b, double c, double d, double u0, double u1)
    {
        var start = Cubic(a, b, c, d, u0);
        var end = Cubic(a, b, c, d, u1);
        var scale = (u1 - u0) / 3;
        return (start, start + CubicDerivative(a,b,c,d,u0) * scale,
            end - CubicDerivative(a,b,c,d,u1) * scale, end);
    }

    public static double Segment(ClipKeyframe left, ClipKeyframe right, double fraction)
    {
        var t = Math.Clamp(fraction, 0, 1);
        if (left.Easing != KeyframeEasing.Bezier)
            return left.Value + (right.Value - left.Value) * Ease(t, left.Easing);
        var (b, c) = BezierControls(left, right);
        return Cubic(left.Value, b, c, right.Value, TimeParameter(t, left.BezierTimeOut, left.BezierTimeIn));
    }

    // Derivative with respect to clip seconds. Hold jumps are discontinuities,
    // not finite velocities, and are represented by zero between keys.
    public static double SegmentVelocity(ClipKeyframe left, ClipKeyframe right, double fraction)
    {
        var duration = right.Time - left.Time;
        if (duration <= 1e-9) return 0;
        var t = Math.Clamp(fraction, 0, 1);
        var u = 1 - t;
        if (left.Easing == KeyframeEasing.Bezier)
        {
            var (b, c) = BezierControls(left, right);
            t = TimeParameter(t, left.BezierTimeOut, left.BezierTimeIn);
            var dx = CubicDerivative(0, left.BezierTimeOut, left.BezierTimeIn, 1, t);
            return CubicDerivative(left.Value, b, c, right.Value, t) / (duration * Math.Max(dx, 1e-9));
        }
        var derivative = left.Easing switch
        {
            KeyframeEasing.Hold => 0,
            KeyframeEasing.EaseIn => 2 * t,
            KeyframeEasing.EaseOut => 2 * u,
            KeyframeEasing.EaseInOut => 6 * t * u,
            _ => 1
        };
        return derivative * (right.Value - left.Value) / duration;
    }

    public static double VelocitySorted(IReadOnlyList<ClipKeyframe> points, double time)
    {
        if (points.Count < 2 || time < points[0].Time || time >= points[^1].Time) return 0;
        var lo = 1;
        var hi = points.Count - 1;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (points[mid].Time <= time) lo = mid + 1;
            else hi = mid;
        }
        var left = points[lo - 1];
        var right = points[lo];
        var duration = right.Time - left.Time;
        return duration <= 1e-9 ? 0 : SegmentVelocity(left, right, (time - left.Time) / duration);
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
        // Preserve original high-frame-rate keys. The legacy crop samples
        // use the requested frame rate, but identity matches project validation.
        long Frame(double seconds) => (long)Math.Round(seconds * 240);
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
        if (!points.Any(k => k.Time == to && k.Time >= from))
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

            if (left.Easing == KeyframeEasing.Bezier)
            {
                // Restrict the original cubic exactly. For a subinterval the
                // endpoint derivatives determine its new two control values.
                var length = right.Time - left.Time;
                var t0 = (begin - left.Time) / length;
                var t1 = (end - left.Time) / length;
                var u0 = TimeParameter(t0, left.BezierTimeOut, left.BezierTimeIn);
                var u1 = TimeParameter(t1, left.BezierTimeOut, left.BezierTimeIn);
                var (v1, v2) = BezierControls(left, right);
                var (a, b, c, d) = Subcurve(left.Value, v1, v2, right.Value, u0, u1);
                var (x0, x1, x2, x3) = Subcurve(0, left.BezierTimeOut, left.BezierTimeIn, 1, u0, u1);
                var xSpan = x3 - x0;
                var tx1 = xSpan>1e-14?Math.Clamp((x1-x0)/xSpan,0,1):1.0/3;
                var tx2 = xSpan>1e-14?Math.Clamp((x2-x0)/xSpan,tx1,1):2.0/3;
                var (min, max) = Range(property);
                Insert(new ClipKeyframe(property, begin - from, a, KeyframeEasing.Bezier)
                {
                    BezierOut = Math.Clamp((b - a) / (max - min), -1, 1),
                    BezierIn = Math.Clamp((c - d) / (max - min), -1, 1),
                    BezierTimeOut = tx1,
                    BezierTimeIn = tx2
                });
                continue;
            }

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
        // The last authored key's outgoing mode has no original segment.
        // Extending a cropped curve past it must remain constant even if
        // that key retained unused custom controls from an earlier edit.
        if (to > points[^1].Time && points[^1].Time >= from)
        {
            var slot=Frame(points[^1].Time-from);
            if(selected.TryGetValue(slot,out var last) && last.Time < duration)
                selected[slot]=last with {Easing=KeyframeEasing.Linear};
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
        if (time >= points[^1].Time) return points[^1].Value;
        // Binary-search the first key at/after this time. Dense automation
        // remains cheap for render sampling and graph scrubbing.
        var lo = 1;
        var hi = points.Count - 1;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (points[mid].Time < time) lo = mid + 1;
            else hi = mid;
        }
        var before = points[lo - 1];
        var after = points[lo];
        if (time >= after.Time - 1e-9) return after.Value;
        var duration = after.Time - before.Time;
        return duration <= 1e-9 ? after.Value :
            Segment(before, after, (time - before.Time) / duration);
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
