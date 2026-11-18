using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Validated timeline-time gain/pan automation with immutable value lists.
/// FFmpeg receives only the same bounded finite numbers the editor accepts.
/// </summary>
internal static class AudioAutomation
{
    public const int MaxPoints = 256;
    public const double MaxTime = 24 * 3600;
    // Half a frame at the fastest supported sequence rate (60 fps).
    public const double Tolerance = .5 / 60;

    public static bool Valid(IReadOnlyList<AudioAutomationPoint>? points,
        double minimum, double maximum)
    {
        if (points is null) return true;
        if (points.Count > MaxPoints) return false;
        var previous = -1.0;
        foreach (var point in points)
        {
            if (point is null || !double.IsFinite(point.Time) ||
                point.Time < 0 || point.Time > MaxTime ||
                point.Time - previous <= .000001 ||
                !double.IsFinite(point.Value) ||
                point.Value < minimum || point.Value > maximum)
                return false;
            previous = point.Time;
        }
        return true;
    }

    public static double At(IReadOnlyList<AudioAutomationPoint>? points,
        double time, double initial)
    {
        if (points is not { Count: > 0 }) return initial;
        if (time <= points[0].Time) return points[0].Value;
        for (var i = 1; i < points.Count; i++)
        {
            var after = points[i];
            if (time > after.Time) continue;
            var before = points[i - 1];
            var t = (time - before.Time) / (after.Time - before.Time);
            return before.Value + t * (after.Value - before.Value);
        }
        return points[^1].Value;
    }

    public static IReadOnlyList<AudioAutomationPoint> Put(
        IReadOnlyList<AudioAutomationPoint>? points, double time, double value)
    {
        var items = points?.ToList() ?? new List<AudioAutomationPoint>();
        var idx = items.FindIndex(p => Math.Abs(p.Time - time) <= Tolerance);
        if (idx >= 0) items[idx] = new AudioAutomationPoint(time, value);
        else items.Add(new AudioAutomationPoint(time, value));
        items.Sort((a, b) => a.Time.CompareTo(b.Time));
        if (!Valid(items, -60, 60) || items.Count > MaxPoints)
            throw new InvalidOperationException("Automation has too many or invalid points.");
        return items.ToArray();
    }

    public static IReadOnlyList<AudioAutomationPoint> Remove(
        IReadOnlyList<AudioAutomationPoint>? points, double time)
    {
        var items = points?.ToList() ?? new List<AudioAutomationPoint>();
        var index = items.FindIndex(p => Math.Abs(p.Time - time) <= Tolerance);
        if (index >= 0) items.RemoveAt(index);
        return items.ToArray();
    }
}
