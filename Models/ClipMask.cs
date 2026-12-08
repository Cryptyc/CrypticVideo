using System.Globalization;

namespace CrypticVideo.Models;

/// <summary>Normalized to the source image (0–1), before video transforms.</summary>
public enum ClipMaskShape { Rectangle, Ellipse, Polygon }

/// <summary>Mask the clip alpha, or blend its filtered image over the original.</summary>
public enum MaskApplication { Clip, Effects, CornerPin }

/// <summary>Ordered coverage operations within each mask application.</summary>
public enum MaskCombineMode { Add, Subtract, Intersect }

public enum MaskTrackingMode { Translation, Similarity, PlanarPerspective }

public sealed record MaskTrackPoint(double Time, double X, double Y);
/// <summary>Normalized contour vertex, independent of output resolution.</summary>
public sealed record MaskVertex(double X, double Y,
    double InX = 0, double InY = 0, double OutX = 0, double OutY = 0,
    double? EdgeFeather = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasHandles => InX != 0 || InY != 0 || OutX != 0 || OutY != 0;
}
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
    IReadOnlyList<MaskPolygonKey>? PolygonKeys = null,
    MaskCombineMode CombineMode = MaskCombineMode.Add,
    MaskTrackingMode TrackingMode = MaskTrackingMode.Translation,
    double MotionBlurSeconds = 0)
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

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasMotionBlur => MotionBlurSeconds > 1e-7 &&
        (Track is { Count: > 1 } || PolygonKeys is { Count: > 1 });

    public double SampleTime(double time,int sample) => sample switch
    {
        1 => time-MotionBlurSeconds*.5,
        2 => time+MotionBlurSeconds*.5,
        _ => time
    };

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
                (a, b) => InterpolateVertex(a, b, blend)).ToArray();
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
        return points.Select(point => point with {
            X = point.X + dx, Y = point.Y + dy }).ToArray();
    }

    private MaskVertex InterpolateVertex(MaskVertex a, MaskVertex b, double t)
    {
        static double L(double x, double y, double s) => x + (y-x)*s;
        return new MaskVertex(L(a.X,b.X,t), L(a.Y,b.Y,t),
            L(a.InX,b.InX,t), L(a.InY,b.InY,t), L(a.OutX,b.OutX,t), L(a.OutY,b.OutY,t),
            a.EdgeFeather is null && b.EdgeFeather is null ? null :
                L(a.EdgeFeather ?? Feather,b.EdgeFeather ?? Feather,t));
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasVariableFeather => (PolygonVertices?.Any(v => v.EdgeFeather.HasValue) ?? false) ||
        (PolygonKeys?.Any(k => k.Vertices.Any(v => v.EdgeFeather.HasValue)) ?? false);

    // Use identical fixed tessellation for every time sample (including
    // animated handles), so preview, export and the monitor share geometry.
    public int SegmentSteps(int index)
    {
        bool Curved(IReadOnlyList<MaskVertex> vs)
        {
            var a = vs[index]; var b = vs[(index+1)%vs.Count];
            return a.OutX != 0 || a.OutY != 0 || b.InX != 0 || b.InY != 0;
        }
        return PolygonVertices is { } points && (Curved(points) ||
            (PolygonKeys?.Any(k => Curved(k.Vertices)) ?? false)) ? 8 : 1;
    }

    public static MaskVertex SampleEdge(IReadOnlyList<MaskVertex> points, int edge, double t)
    {
        var a = points[edge]; var b = points[(edge+1)%points.Count];
        var u = 1-t;
        return new MaskVertex(
            u*u*u*a.X + 3*u*u*t*(a.X+a.OutX) + 3*u*t*t*(b.X+b.InX) + t*t*t*b.X,
            u*u*u*a.Y + 3*u*u*t*(a.Y+a.OutY) + 3*u*t*t*(b.Y+b.InY) + t*t*t*b.Y,
            EdgeFeather: a.EdgeFeather);
    }

    public IReadOnlyList<MaskVertex> OutlineAt(double time)
    {
        var points = VerticesAt(time);
        return Enumerable.Range(0, points.Count).SelectMany(edge =>
        {
            var steps = SegmentSteps(edge);
            return Enumerable.Range(0, steps).Select(i => SampleEdge(points, edge, (double)i/steps));
        }).ToArray();
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public int OutlineVertexCount => PolygonVertices is null ? 0 :
        Enumerable.Range(0, PolygonVertices.Count).Sum(SegmentSteps);

    public ClipMask PlaceVertexAt(double time, int index, double x, double y)
    {
        if (Shape != ClipMaskShape.Polygon || PolygonVertices is null ||
            index < 0 || index >= PolygonVertices.Count)
            return this;
        var movement = CenterAt(time);
        var dx = movement.X - CenterX;
        var dy = movement.Y - CenterY;
        var vertices = UntrackedVerticesAt(time).ToArray();
        vertices[index] = vertices[index] with {
            X = Math.Clamp(x - dx, 0, 1), Y = Math.Clamp(y - dy, 0, 1) };
        return WithContourKey(time, vertices);
    }

    public ClipMask EditVertexAt(double time, int index, Func<MaskVertex, MaskVertex> edit)
    {
        if (Shape != ClipMaskShape.Polygon || PolygonVertices is null ||
            index < 0 || index >= PolygonVertices.Count) return this;
        var vertices = UntrackedVerticesAt(time).ToArray();
        vertices[index] = edit(vertices[index]);
        return WithContourKey(time, vertices);
    }

    private ClipMask WithContourKey(double time, MaskVertex[] vertices)
    {
        var existing = PolygonKeys ?? Array.Empty<MaskPolygonKey>();
        // First edit after t=0 must not retroactively change the earlier
        // contour. Seed a stable time-zero key before the edited frame.
        var baseline = existing.Count == 0 && time > .0005
            ? new[] { new MaskPolygonKey(0, PolygonVertices!.ToArray()) }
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
            // De Casteljau subdivision preserves the cubic at insertion.
            var a = (X: current.X, Y: current.Y);
            var b = (X: current.X + current.OutX, Y: current.Y + current.OutY);
            var c = (X: next.X + next.InX, Y: next.Y + next.InY);
            var d = (X: next.X, Y: next.Y);
            static (double X, double Y) Mid((double X, double Y) p, (double X, double Y) q)
                => ((p.X + q.X) / 2, (p.Y + q.Y) / 2);
            var ab = Mid(a,b); var bc = Mid(b,c); var cd = Mid(c,d);
            var abc = Mid(ab,bc); var bcd = Mid(bc,cd); var centre = Mid(abc,bcd);
            var result = vertices.ToArray();
            result[afterIndex] = current with { OutX = ab.X-a.X, OutY = ab.Y-a.Y };
            result[(afterIndex+1)%vertices.Count] = next with { InX = cd.X-d.X, InY = cd.Y-d.Y };
            var mid = new MaskVertex(centre.X, centre.Y, abc.X-centre.X, abc.Y-centre.Y,
                bcd.X-centre.X, bcd.Y-centre.Y, current.EdgeFeather);
            // Straight legacy segments need no handles or cubic subdivision.
            if (!current.HasHandles && !next.HasHandles)
            {
                result[afterIndex] = current;
                result[(afterIndex+1)%vertices.Count] = next;
                mid = new MaskVertex(centre.X, centre.Y, EdgeFeather: current.EdgeFeather);
            }
            // A curve can extend outside the image. Do not create an invalid anchor.
            if (mid.X < 0 || mid.X > 1 || mid.Y < 0 || mid.Y > 1)
                throw new InvalidOperationException("Cannot insert a vertex outside the image.");
            return result.Take(afterIndex + 1).Append(mid)
                .Concat(result.Skip(afterIndex + 1)).ToArray();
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
                CenterX = Shape == ClipMaskShape.Polygon ? CenterX : start.X,
                CenterY = Shape == ClipMaskShape.Polygon ? CenterY : start.Y,
                Track = points
            };
        }
        if (Shape == ClipMaskShape.Polygon &&
            PolygonVertices is { Count: >= 3 })
        {
            // Keep the original tracking reference centre. Rebasing it would
            // require moving the entire animated contour, including anchors
            // that may now lie outside the frame; clamping would deform it.
            static MaskVertex[] Shift(IReadOnlyList<MaskVertex> vertices) => vertices.ToArray();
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
            !Enum.IsDefined(mask.CombineMode) || !Enum.IsDefined(mask.TrackingMode) ||
            (mask.Shape != ClipMaskShape.Polygon && mask.TrackingMode != MaskTrackingMode.Translation) ||
            mask.Track?.Count > MaxTrackingPoints)
            return false;
        static bool Between(double value, double min, double max) =>
            double.IsFinite(value) && value >= min && value <= max;
        static bool ValidVertex(MaskVertex? v) => v is not null &&
            Between(v.X, 0, 1) && Between(v.Y, 0, 1) &&
            Between(v.InX, -1, 1) && Between(v.InY, -1, 1) &&
            Between(v.OutX, -1, 1) && Between(v.OutY, -1, 1) &&
            (v.EdgeFeather is null || Between(v.EdgeFeather.Value, 0, .25));
        if (!Between(mask.CenterX, 0, 1) || !Between(mask.CenterY, 0, 1) ||
            !Between(mask.Width, .02, 1.5) || !Between(mask.Height, .02, 1.5) ||
            !Between(mask.Feather, 0, .25) || !Between(mask.MotionBlurSeconds, 0, .1))
            return false;
        if (mask.Shape == ClipMaskShape.Polygon)
        {
            var vertices = mask.PolygonVertices;
            if (vertices is null || vertices.Count is < 3 or > MaxPolygonVertices ||
                vertices.Any(v => !ValidVertex(v)) ||
                mask.PolygonKeys?.Count > MaxPolygonKeys)
                return false;
            var lastShape = -1.0;
            foreach (var key in mask.PolygonKeys ?? Array.Empty<MaskPolygonKey>())
            {
                if (key is null || !Between(key.Time, 0, duration + 1e-6) ||
                    key.Time <= lastShape || key.Vertices is null ||
                    key.Vertices.Count != vertices.Count ||
                    key.Vertices.Any(v => !ValidVertex(v)))
                    return false;
                lastShape = key.Time;
            }
        }
        else if ((mask.PolygonVertices?.Count ?? 0) != 0 ||
                 (mask.PolygonKeys?.Count ?? 0) != 0) return false;
        if (mask.Application == MaskApplication.CornerPin &&
            (mask.Shape != ClipMaskShape.Polygon || mask.Inverted ||
             mask.TrackingMode != MaskTrackingMode.Translation ||
             mask.Track is { Count: > 0 } || mask.MotionBlurSeconds != 0 ||
             !IsPinQuad(mask.PolygonVertices!) ||
             (mask.PolygonKeys?.Any(k=>!IsPinQuad(k.Vertices)) ?? false))) return false;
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

    public static bool IsPinQuad(IReadOnlyList<MaskVertex> points)
    {
        if (points.Count!=4 || points.Any(v=>v.HasHandles || v.EdgeFeather.HasValue ||
            !double.IsFinite(v.X+v.Y) || v.X<0 || v.X>1 || v.Y<0 || v.Y>1)) return false;
        for(var i=0;i<4;i++)
        {
            var a=points[i];var b=points[(i+1)%4];var c=points[(i+2)%4];
            if((b.X-a.X)*(c.Y-b.Y)-(b.Y-a.Y)*(c.X-b.X)<=.0001) return false;
        }
        return true;
    }

    /// <summary>Replace the analysed contour interval, keeping existing keys outside it.</summary>
    public ClipMask WithContourTracking(IEnumerable<MaskPolygonKey> tracked)
    {
        var samples = tracked.OrderBy(k => k.Time).ToArray();
        if (samples.Length < 2) return this;
        var existing = PolygonKeys ?? Array.Empty<MaskPolygonKey>();
        var outside = existing.Where(k => k.Time < samples[0].Time-.0005 ||
            k.Time > samples[^1].Time+.0005).ToList();
        if (existing.Count == 0 && samples[0].Time > .0005)
            outside.Add(new MaskPolygonKey(0, PolygonVertices!.ToArray()));
        var available = MaxPolygonKeys-outside.Count;
        if (available < 2)
            throw new InvalidOperationException("Not enough free shape keys; remove some existing keys first.");
        if (samples.Length > available)
            samples = Enumerable.Range(0,available).Select(i =>
                samples[(int)Math.Round(i*(samples.Length-1.0)/(available-1))]).ToArray();
        return this with { PolygonKeys = outside.Concat(samples).OrderBy(k => k.Time).ToArray() };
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
