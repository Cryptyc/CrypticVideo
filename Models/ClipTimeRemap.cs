namespace CrypticVideo.Models;

/// <summary>A point's time is measured from the original curve origin.
/// Split/trim clips preserve the curve and advance CurveOffsetSeconds so
/// evaluating a later timeline window does not restart easing.</summary>
public sealed record SpeedRampPoint(double Time, double Speed);

public enum SpeedRampInterpolation { Linear, Smooth }
public enum RemapAudioMode { PreservePitch, ChangePitch, Mute }
public enum TimeRemapInterpolation { Duplicate, Blend, OpticalFlow }

public sealed record ClipTimeRemap(
    bool Enabled = false, bool Reverse = false, bool Freeze = false,
    SpeedRampInterpolation Interpolation = SpeedRampInterpolation.Smooth,
    RemapAudioMode AudioMode = RemapAudioMode.PreservePitch,
    TimeRemapInterpolation FrameInterpolation = TimeRemapInterpolation.Duplicate,
    IReadOnlyList<SpeedRampPoint>? Points = null,
    double CurveOffsetSeconds = 0)
{
    public const double MinimumSpeed = .1;
    public const double MaximumSpeed = 8;
    public const int MaximumPoints = 16;
    private static readonly SpeedRampPoint[] DefaultPoints = { new(0, 1) };

    public IReadOnlyList<SpeedRampPoint> SpeedPoints =>
        Points is { Count: > 0 } points ? points : DefaultPoints;
    public bool HasWarp => Enabled;
    public bool IsVariable => SpeedPoints.Any(p =>
        Math.Abs(p.Speed - SpeedPoints[0].Speed) > .00001);
    public bool MutesAudio => Enabled &&
        (AudioMode == RemapAudioMode.Mute || Reverse || Freeze || IsVariable);

    public static bool IsValid(ClipTimeRemap? value)
    {
        if (value is null || !Enum.IsDefined(value.Interpolation) ||
            !Enum.IsDefined(value.AudioMode) ||
            !Enum.IsDefined(value.FrameInterpolation) ||
            !double.IsFinite(value.CurveOffsetSeconds) ||
            value.CurveOffsetSeconds is < 0 or > 86400 ||
            value.Points is { Count: > MaximumPoints })
            return false;
        double last = -1;
        foreach (var point in value.SpeedPoints)
        {
            if (point is null || !double.IsFinite(point.Time) ||
                !double.IsFinite(point.Speed) ||
                point.Time < 0 || point.Time > 86400 ||
                point.Speed < MinimumSpeed || point.Speed > MaximumSpeed ||
                point.Time <= last) return false;
            last = point.Time;
        }
        return Math.Abs(value.SpeedPoints[0].Time) < 1e-8;
    }

    public ClipTimeRemap DeepCopy() => this with
    {
        Points = SpeedPoints.ToArray()
    };

    public double SpeedAt(double clipLocalTime)
    {
        if (!Enabled || Freeze) return Freeze && Enabled ? 0 : 1;
        var time = Math.Max(0, CurveOffsetSeconds + clipLocalTime);
        var keys = SpeedPoints;
        for (var i = 0; i < keys.Count - 1; i++)
        {
            var left = keys[i];
            var right = keys[i + 1];
            if (time > right.Time) continue;
            var q = Math.Clamp((time - left.Time) /
                Math.Max(1e-8, right.Time - left.Time), 0, 1);
            var blend = Interpolation == SpeedRampInterpolation.Smooth
                ? q * q * (3 - 2 * q) : q;
            return left.Speed + (right.Speed - left.Speed) * blend;
        }
        return keys[^1].Speed;
    }

    /// <summary>Exact integral of linear/smoothstep speed between two times.
    /// This is the single C# source of truth for clip source mapping,
    /// input seeks, split boundaries and the FFmpeg inverse PTS curve.</summary>
    public double Travel(double fromLocalSeconds, double toLocalSeconds)
    {
        if (toLocalSeconds < fromLocalSeconds)
            return -Travel(toLocalSeconds, fromLocalSeconds);
        if (!Enabled) return toLocalSeconds - fromLocalSeconds;
        if (Freeze) return 0;
        var a = CurveOffsetSeconds + fromLocalSeconds;
        var b = CurveOffsetSeconds + toLocalSeconds;
        return Primitive(b) - Primitive(a);
    }

    private double Primitive(double at)
    {
        var keys = SpeedPoints;
        var total = 0.0;
        for (var i = 0; i < keys.Count; i++)
        {
            var key = keys[i];
            if (at <= key.Time) break;
            var nextTime = i + 1 < keys.Count ? keys[i + 1].Time : at;
            var stop = Math.Min(at, nextTime);
            var duration = stop - key.Time;
            if (duration <= 0) continue;
            if (i + 1 == keys.Count)
                total += duration * key.Speed;
            else
            {
                var segment = Math.Max(1e-8, nextTime - key.Time);
                var fraction = duration / segment;
                var delta = keys[i + 1].Speed - key.Speed;
                total += key.Speed * duration + delta * segment *
                    (Interpolation == SpeedRampInterpolation.Smooth
                        ? Math.Pow(fraction, 3) - .5 * Math.Pow(fraction, 4)
                        : .5 * fraction * fraction);
            }
            if (at < nextTime) break;
        }
        return total;
    }

    public double SourceAt(double anchor, double localSeconds) =>
        !Enabled ? anchor + localSeconds :
        anchor + (Freeze ? 0 : (Reverse ? -1 : 1) *
            Travel(0, localSeconds));

    public (double Minimum, double Maximum) SourceRange(double anchor, double duration)
    {
        var other = SourceAt(anchor, duration);
        return (Math.Min(anchor, other), Math.Max(anchor, other));
    }

    public ClipTimeRemap Slice(double skipped) => !Enabled ? this :
        this with { CurveOffsetSeconds = CurveOffsetSeconds + skipped };

    public ClipTimeRemap SetPoint(double absoluteTime, double speed)
    {
        if (!double.IsFinite(absoluteTime) || !double.IsFinite(speed) ||
            speed < MinimumSpeed || speed > MaximumSpeed)
            return this;
        var rounded = Math.Round(Math.Max(0, absoluteTime), 5);
        var points = SpeedPoints.Where(p => Math.Abs(p.Time - rounded) > .0005)
            .Append(new SpeedRampPoint(rounded, speed))
            .OrderBy(p => p.Time).ToArray();
        if (points.Length > MaximumPoints || points[0].Time != 0)
            return this;
        return this with { Points = points, Enabled = true, Freeze = false };
    }

    public ClipTimeRemap RemovePoint(double absoluteTime)
    {
        if (absoluteTime < .0005) return this;
        return this with { Points = SpeedPoints.Where(p =>
            Math.Abs(p.Time - absoluteTime) > .0005).ToArray() };
    }

    public double DurationForTravel(double requiredSourceSeconds)
    {
        if (!Enabled || Freeze) return requiredSourceSeconds;
        var target = Math.Max(0, requiredSourceSeconds);
        var low = 0.0;
        var high = Math.Min(86400, Math.Max(1, target / MinimumSpeed + 1));
        if (Travel(0, high) < target) return high;
        for (var i = 0; i < 44; i++)
        {
            var mid = (low + high) / 2;
            if (Travel(0, mid) < target) low = mid;
            else high = mid;
        }
        return high;
    }
}
