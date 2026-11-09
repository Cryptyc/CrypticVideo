using System.Globalization;

namespace CrypticVideo.Models;

/// <summary>Normalized to the source image (0–1), before video transforms.</summary>
public enum ClipMaskShape { Rectangle, Ellipse }

/// <summary>Mask the clip alpha, or blend its filtered image over the original.</summary>
public enum MaskApplication { Clip, Effects }

public sealed record MaskTrackPoint(double Time, double X, double Y);

/// <summary>
/// A non-destructive alpha mask. Tracking points are in clip-local seconds
/// and describe the centre only; feather and size remain independently editable.
/// </summary>
public sealed record ClipMask(
    string Id, ClipMaskShape Shape = ClipMaskShape.Rectangle,
    string Name = "Mask", bool Enabled = true, bool Inverted = false,
    double CenterX = .5, double CenterY = .5,
    double Width = .45, double Height = .45, double Feather = .025,
    MaskApplication Application = MaskApplication.Clip,
    IReadOnlyList<MaskTrackPoint>? Track = null)
{
    public const int MaxPerClip = 4;
    public const int MaxTrackingPoints = 256;

    public (double X, double Y) CenterAt(double time)
    {
        var points = Track;
        if (points is null || points.Count == 0) return (CenterX, CenterY);
        if (time <= points[0].Time) return (points[0].X, points[0].Y);
        for (var i = 1; i < points.Count; i++)
        {
            if (time > points[i].Time) continue;
            var a = points[i - 1];
            var b = points[i];
            var factor = Math.Clamp((time - a.Time) / Math.Max(1e-8, b.Time - a.Time), 0, 1);
            return (a.X + (b.X - a.X) * factor, a.Y + (b.Y - a.Y) * factor);
        }
        var last = points[^1];
        return (last.X, last.Y);
    }

    public ClipMask PlaceAt(double time, double x, double y)
    {
        x = Math.Clamp(x, 0, 1);
        y = Math.Clamp(y, 0, 1);
        if (Track is not { Count: > 0 })
            return this with { CenterX = x, CenterY = y };
        var points = Track.Where(p => Math.Abs(p.Time - time) > 1.0 / 120)
            .Append(new MaskTrackPoint(time, x, y)).OrderBy(p => p.Time).ToArray();
        return this with { Track = points };
    }

    public ClipMask Crop(double from, double to)
    {
        if (Track is not { Count: > 0 }) return this;
        var start = CenterAt(from);
        var end = CenterAt(to);
        var points = new[] { new MaskTrackPoint(0, start.X, start.Y) }
            .Concat(Track.Where(p => p.Time > from && p.Time < to)
                .Select(p => p with { Time = p.Time - from }))
            .Append(new MaskTrackPoint(to - from, end.X, end.Y)).ToArray();
        return this with { CenterX = start.X, CenterY = start.Y, Track = points };
    }

    public static bool IsValid(ClipMask? mask, double duration)
    {
        if (mask is null || string.IsNullOrWhiteSpace(mask.Id) ||
            mask.Id.Length > 128 || string.IsNullOrWhiteSpace(mask.Name) ||
            mask.Name.Length > 80 ||
            !Enum.IsDefined(mask.Shape) || !Enum.IsDefined(mask.Application) ||
            mask.Track?.Count > MaxTrackingPoints)
            return false;
        static bool Between(double value, double min, double max) =>
            double.IsFinite(value) && value >= min && value <= max;
        if (!Between(mask.CenterX, 0, 1) || !Between(mask.CenterY, 0, 1) ||
            !Between(mask.Width, .02, 1.5) || !Between(mask.Height, .02, 1.5) ||
            !Between(mask.Feather, 0, .25))
            return false;
        var last = -1.0;
        foreach (var point in mask.Track ?? Array.Empty<MaskTrackPoint>())
        {
            if (!Between(point.Time, 0, duration + 1e-6) ||
                point.Time <= last || !Between(point.X, 0, 1) ||
                !Between(point.Y, 0, 1)) return false;
            last = point.Time;
        }
        return true;
    }

    /// <summary>Replace tracking in the analysed interval, retaining anchors elsewhere.</summary>
    public ClipMask WithTracking(IEnumerable<MaskTrackPoint> tracked)
    {
        var samples = tracked.OrderBy(p => p.Time).ToArray();
        if (samples.Length == 0) return this;
        var outside = (Track ?? Array.Empty<MaskTrackPoint>())
            .Where(p => p.Time < samples[0].Time - 1e-6 ||
                        p.Time > samples[^1].Time + 1e-6);
        var merged = outside.Concat(samples).OrderBy(p => p.Time).ToArray();
        return this with { Track = merged };
    }
}
