using System.Globalization;

namespace CrypticVideo.Models;

/// <summary>Normalized to the source image (0–1), before video transforms.</summary>
public enum ClipMaskShape { Rectangle, Ellipse, Polygon }

/// <summary>Mask the clip alpha, or blend its filtered image over the original.</summary>
public enum MaskApplication { Clip, Effects }

public sealed record MaskTrackPoint(double Time, double X, double Y);
/// <summary>Normalized contour vertex, independent of output resolution.</summary>
public sealed record MaskVertex(double X, double Y);
/// <summary>All roto contour vertices at one clip-local time sample. Vertex
/// count and order are constant across shape keys for stable interpolation.</summary>
public sealed record MaskPolygonKey(double Time, IReadOnlyList<MaskVertex> Vertices);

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
    IReadOnlyList<MaskTrackPoint>? Track = null,
    IReadOnlyList<MaskVertex>? PolygonVertices = null,
    IReadOnlyList<MaskPolygonKey>? PolygonKeys = null)
{
    public const int MaxPerClip = 4;
    public const int MaxTrackingPoints = 256;
    public const int MaxPolygonVertices = 16;
    public const int MaxPolygonKeys = 48;

    public static ClipMask CreatePolygon(string name) => new(
        Guid.NewGuid().ToString("N"), ClipMaskShape.Polygon, name,
        Width: .5, Height: .5, Feather: .01,
        PolygonVertices: new[]
        {
            new MaskVertex(.3, .28), new MaskVertex(.7, .28),
            new MaskVertex(.78, .52), new MaskVertex(.65, .76),
            new MaskVertex(.35, .76), new MaskVertex(.22, .52)
        });

    public ClipMask DeepCopy() => this with
    {
        Track = Track?.ToArray(),
        PolygonVertices = PolygonVertices?.ToArray(),
        PolygonKeys = PolygonKeys?.Select(key =>
            key with { Vertices = key.Vertices.ToArray() }).ToArray()
    };

    /// <summary>Interpolate a contour's points at arbitrary timeline time,
    /// independently of centre motion and tracking displacement.</summary>
    public IReadOnlyList<MaskVertex> UntrackedVerticesAt(double time)
    {
        var keys = PolygonKeys;
        var baseVertices = PolygonVertices ?? Array.Empty<MaskVertex>();
        if (keys is null || keys.Count == 0) return baseVertices;
        if (time <= keys[0].Time) return keys[0].Vertices;
        for (var i = 1; i < keys.Count; i++)
        {
            var previous = keys[i - 1];
            var next = keys[i];
            if (time > next.Time) continue;
            var blend = Math.Clamp((time - previous.Time) /
                Math.Max(1e-9, next.Time - previous.Time), 0, 1);
            return previous.Vertices.Zip(next.Vertices,
                (a, b) => new MaskVertex(
                    a.X + (b.X - a.X) * blend,
                    a.Y + (b.Y - a.Y) * blend)).ToArray();
        }
        return keys[^1].Vertices;
    }

    public IReadOnlyList<MaskVertex> VerticesAt(double time)
    {
        var points = UntrackedVerticesAt(time);
        var centre = CenterAt(time);
        var dx = centre.X - CenterX;
        var dy = centre.Y - CenterY;
        if (Math.Abs(dx) < 1e-9 && Math.Abs(dy) < 1e-9) return points;
        return points.Select(point => new MaskVertex(
            Math.Clamp(point.X + dx, 0, 1),
            Math.Clamp(point.Y + dy, 0, 1))).ToArray();
    }

    public ClipMask PlaceVertexAt(double time, int index, double x, double y)
    {
        if (Shape != ClipMaskShape.Polygon || PolygonVertices is null ||
            index < 0 || index >= PolygonVertices.Count)
            return this;
        var movement = CenterAt(time);
        var dx = movement.X - CenterX;
        var dy = movement.Y - CenterY;
        var vertices = UntrackedVerticesAt(time).ToArray();
        vertices[index] = new MaskVertex(
            Math.Clamp(x - dx, 0, 1), Math.Clamp(y - dy, 0, 1));
        var existing = PolygonKeys ?? Array.Empty<MaskPolygonKey>();
        // First edit after t=0 must not retroactively change the earlier
        // contour. Seed a stable time-zero key before the edited frame.
        var baseline = existing.Count == 0 && time > .0005
            ? new[] { new MaskPolygonKey(0, PolygonVertices.ToArray()) }
            : Array.Empty<MaskPolygonKey>();
        var frames = existing.Concat(baseline)
            .Where(key => Math.Abs(key.Time - time) > .0005)
            .Append(new MaskPolygonKey(time, vertices))
            .OrderBy(key => key.Time).ToArray();
        if (frames.Length > MaxPolygonKeys)
            throw new InvalidOperationException(
                $"Rotoscope contour supports at most {MaxPolygonKeys} shape keys.");
        return this with { PolygonKeys = frames };
    }

    public ClipMask InsertPolygonVertex(int afterIndex)
    {
        if (Shape != ClipMaskShape.Polygon ||
            PolygonVertices is not { Count: >= 3 and < MaxPolygonVertices } points ||
            afterIndex < 0 || afterIndex >= points.Count) return this;
        MaskVertex[] Insert(IReadOnlyList<MaskVertex> vertices)
        {
            var next = vertices[(afterIndex + 1) % vertices.Count];
            var current = vertices[afterIndex];
            var mid = new MaskVertex((current.X + next.X) / 2,
                (current.Y + next.Y) / 2);
            return vertices.Take(afterIndex + 1).Append(mid)
                .Concat(vertices.Skip(afterIndex + 1)).ToArray();
        }
        return this with
        {
            PolygonVertices = Insert(points),
            PolygonKeys = PolygonKeys?.Select(key =>
                key with { Vertices = Insert(key.Vertices) }).ToArray()
        };
    }

    public ClipMask RemovePolygonVertex(int index)
    {
        if (Shape != ClipMaskShape.Polygon ||
            PolygonVertices is not { Count: > 3 } points ||
            index < 0 || index >= points.Count) return this;
        return this with
        {
            PolygonVertices = points.Where((_, i) => i != index).ToArray(),
            PolygonKeys = PolygonKeys?.Select(key =>
                key with { Vertices = key.Vertices.Where((_, i) => i != index).ToArray() })
                .ToArray()
        };
    }

    public ClipMask RemovePolygonKey(double time) => this with
    {
        PolygonKeys = PolygonKeys?.Where(key =>
            Math.Abs(key.Time - time) > .0005).ToArray()
    };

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
        var result = DeepCopy();
        if (Track is { Count: > 0 })
        {
            var start = CenterAt(from);
            var end = CenterAt(to);
            var points = new[] { new MaskTrackPoint(0, start.X, start.Y) }
                .Concat(Track.Where(p => p.Time > from && p.Time < to)
                    .Select(p => p with { Time = p.Time - from }))
                .Append(new MaskTrackPoint(to - from, end.X, end.Y)).ToArray();
            if (points.Length > MaxTrackingPoints)
            {
                var all = points;
                points = Enumerable.Range(0, MaxTrackingPoints)
                    .Select(i => all[(int)Math.Round(i *
                        (all.Length - 1.0) / (MaxTrackingPoints - 1))]).ToArray();
            }
            result = result with
            {
                CenterX = start.X, CenterY = start.Y, Track = points
            };
        }
        if (Shape == ClipMaskShape.Polygon &&
            PolygonVertices is { Count: >= 3 })
        {
            // Translate the original shape by the inherited tracking offset
            // at the new clip origin. New crop-local tracking starts at that
            // centre, so no movement is applied twice.
            var startCenter = CenterAt(from);
            var dx = startCenter.X - CenterX;
            var dy = startCenter.Y - CenterY;
            MaskVertex[] Shift(IReadOnlyList<MaskVertex> vertices) =>
                vertices.Select(v => new MaskVertex(
                    Math.Clamp(v.X + dx, 0, 1),
                    Math.Clamp(v.Y + dy, 0, 1))).ToArray();
            var frames = new[] { new MaskPolygonKey(0, Shift(UntrackedVerticesAt(from))) }
                .Concat((PolygonKeys ?? Array.Empty<MaskPolygonKey>())
                    .Where(k => k.Time > from && k.Time < to)
                    .Select(k => new MaskPolygonKey(k.Time - from, Shift(k.Vertices))))
                .Append(new MaskPolygonKey(to - from,
                    Shift(UntrackedVerticesAt(to)))).ToArray();
            if (frames.Length > MaxPolygonKeys)
            {
                // Splitting a contour with the maximum number of shape
                // anchors can add two boundary keys. Keep both boundaries
                // and uniformly sample the interior to remain loadable.
                var original = frames;
                frames = Enumerable.Range(0, MaxPolygonKeys)
                    .Select(i => original[(int)Math.Round(i *
                        (original.Length - 1.0) / (MaxPolygonKeys - 1))])
                    .ToArray();
            }
            result = result with
            {
                PolygonVertices = frames[0].Vertices.ToArray(),
                PolygonKeys = frames
            };
        }
        return result;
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
        if (mask.Shape == ClipMaskShape.Polygon)
        {
            var vertices = mask.PolygonVertices;
            if (vertices is null || vertices.Count is < 3 or > MaxPolygonVertices ||
                vertices.Any(v => v is null ||
                    !Between(v.X, 0, 1) || !Between(v.Y, 0, 1)) ||
                mask.PolygonKeys?.Count > MaxPolygonKeys)
                return false;
            var lastShape = -1.0;
            foreach (var key in mask.PolygonKeys ?? Array.Empty<MaskPolygonKey>())
            {
                if (key is null || !Between(key.Time, 0, duration + 1e-6) ||
                    key.Time <= lastShape || key.Vertices is null ||
                    key.Vertices.Count != vertices.Count ||
                    key.Vertices.Any(v => v is null ||
                        !Between(v.X, 0, 1) || !Between(v.Y, 0, 1)))
                    return false;
                lastShape = key.Time;
            }
        }
        else if ((mask.PolygonVertices?.Count ?? 0) != 0 ||
                 (mask.PolygonKeys?.Count ?? 0) != 0) return false;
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
