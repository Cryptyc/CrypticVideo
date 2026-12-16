using System.Globalization;

namespace CrypticVideo.Models;

/// <summary>Normalized to the source image (0–1), before video transforms.</summary>
public enum ClipMaskShape { Rectangle, Ellipse, Polygon, DenseSubject }

/// <summary>Mask the clip alpha, or blend its filtered image over the original.</summary>
public enum MaskApplication { Clip, Effects, CornerPin }

/// <summary>Ordered coverage operations within each mask application.</summary>
public enum MaskCombineMode { Add, Subtract, Intersect }

public enum MaskTrackingMode { Translation, Similarity, PlanarPerspective }
public enum MaskFeatherMode { Smooth, LegacyBox }
public enum MaskTrackingSampling { EveryFrame, Fast }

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
public sealed record MaskPolygonKey(double Time, IReadOnlyList<MaskVertex> Vertices,
    bool Generated = false, MaskPinTransform? PinTransform = null);

// Optional exact inverse coefficients for a cropped projective boundary.
// Old projects and authored quadrilaterals still derive their map from vertices.
public sealed record MaskPinTransform(double A,double B,double C,double D,double E,double F,double G,double H)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsFinite => new[]{A,B,C,D,E,F,G,H}.All(v=>double.IsFinite(v) && Math.Abs(v)<=1e9);
}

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
    double MotionBlurSeconds = 0, MaskFeatherMode FeatherMode = MaskFeatherMode.Smooth,
    int MotionBlurSamples = 3, MaskTrackingSampling TrackingSampling = MaskTrackingSampling.EveryFrame,
    IReadOnlyList<int>? PolygonRingCounts = null, DenseSubjectMatte? DenseMatte = null)
{
    public const int MaxPerClip = 4;
    public const int MaxTrackingPoints = 512;
    public const int MaxPolygonVertices = 64;
    public const int MaxPolygonRings = 12;
    // Off-image contours are legal, but bound coordinates to avoid runaway
    // projective fits and pathological renderer inputs. Corner pins remain
    // separately constrained to the canvas.
    public const double MinContourCoordinate = -4;
    public const double MaxContourCoordinate = 5;
    public static bool IsContourCoordinate(double v) => double.IsFinite(v) &&
        v >= MinContourCoordinate && v <= MaxContourCoordinate;
    public const int MaxPolygonKeys = 48; // manually authored keys
    public const int MaxGeneratedPolygonKeys = 512;
    public const int MaxTotalPolygonKeys = MaxPolygonKeys + MaxGeneratedPolygonKeys;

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

    public const int MaxShutterSamples = 7;
    [System.Text.Json.Serialization.JsonIgnore]
    public int ShutterSampleCount => HasMotionBlur ? MotionBlurSamples : 1;

    public double SampleTime(double time,int sample)
    {
        if(sample==0 || ShutterSampleCount==1)return time;
        var pairs=ShutterSampleCount/2;
        var distance=MotionBlurSeconds*.5*(pairs-(sample-1)/2)/pairs;
        return time+(sample%2==1?-distance:distance);
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool LegacyFeather => Shape==ClipMaskShape.Polygon &&
        FeatherMode==MaskFeatherMode.LegacyBox && Feather>0;

    public ClipMask DeepCopy() => this with
    {
        Track = Track?.ToArray(),
        PolygonVertices = PolygonVertices?.ToArray(),
        PolygonRingCounts = PolygonRingCounts?.ToArray(),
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
            if (Application == MaskApplication.CornerPin)
                return CrypticVideo.Services.CornerPinFilter.InterpolatedVertices(previous,next,blend);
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

    public const int MaxOutlineVertices = 128;
    [System.Text.Json.Serialization.JsonIgnore]
    public int RingCount => PolygonRingCounts?.Count ?? 1;
    public int NextVertex(int index) => RingNeighbour(index,1);
    public int PreviousVertex(int index) => RingNeighbour(index,-1);
    private int RingNeighbour(int index,int delta)
    {
        if(PolygonRingCounts is null)
        {
            var count=PolygonVertices?.Count??0;
            if(index<0 || index>=count)throw new ArgumentOutOfRangeException(nameof(index));
            return (index+delta+count)%count;
        }
        var first=0;
        foreach(var count in PolygonRingCounts)
        {
            if(index>=first && index<first+count)return first+(index-first+delta+count)%count;
            first+=count;
        }
        throw new ArgumentOutOfRangeException(nameof(index));
    }
    public int RingSizeAt(int index)
    {
        if(PolygonRingCounts is null)return PolygonVertices?.Count??0;
        var first=0;
        foreach(var count in PolygonRingCounts)
        {
            if(index>=first && index<first+count)return count;
            first+=count;
        }
        return 0;
    }
    public int[] OutlineNextIndices(IReadOnlyList<int> plan)
    {
        var next=new int[plan.Sum()];var offset=0;var edge=0;
        foreach(var count in PolygonRingCounts??new[]{plan.Count})
        {
            var length=plan.Skip(edge).Take(count).Sum();
            for(var i=0;i<length;i++)next[offset+i]=offset+(i+1)%length;
            offset+=length;edge+=count;
        }
        return next;
    }
    private IReadOnlyList<int>? ResizeRing(int index,int delta)
    {
        if(PolygonRingCounts is null)return null;
        var counts=PolygonRingCounts.ToArray();var first=0;
        for(var i=0;i<counts.Length;i++)
        {
            if(index<first+counts[i]){counts[i]+=delta;return counts;}
            first+=counts[i];
        }
        throw new ArgumentOutOfRangeException(nameof(index));
    }
    // Stable topology across animated poses. Cubic second differences
    // bound linear interpolation error; allocate samples by projected error.
    public int[] TessellationPlan(int referencePixels=3840)
    {
        var points=PolygonVertices;
        if(points is null || points.Count<3)return Array.Empty<int>();
        referencePixels=Math.Clamp(referencePixels,128,8192);
        var n=points.Count;
        var curvature=new double[n];
        void Include(IReadOnlyList<MaskVertex> vs)
        {
            for(var i=0;i<n;i++)
            {
                var a=vs[i];var b=vs[NextVertex(i)];
                if(a.OutX==0 && a.OutY==0 && b.InX==0 && b.InY==0)continue;
                var bx=a.X+a.OutX;var by=a.Y+a.OutY;
                var cx=b.X+b.InX;var cy=b.Y+b.InY;
                double Length(double x,double y)=>Math.Sqrt(x*x+y*y);
                var d=6*Math.Max(Length(a.X-2*bx+cx,a.Y-2*by+cy),
                    Length(bx-2*cx+b.X,by-2*cy+b.Y));
                curvature[i]=Math.Max(curvature[i],d*referencePixels/8);
            }
        }
        Include(points);
        foreach(var key in PolygonKeys??Array.Empty<MaskPolygonKey>())Include(key.Vertices);
        var stride=HasVariableFeather?2:1;
        var steps=Enumerable.Repeat(stride,n).ToArray();
        var total=steps.Sum();
        while(total+stride<=MaxOutlineVertices)
        {
            var best=-1;var error=.5;
            for(var i=0;i<n;i++)
            {
                var e=curvature[i]/(steps[i]*steps[i]);
                if(e>error){error=e;best=i;}
            }
            if(best<0)break;
            steps[best]+=stride;total+=stride;
        }
        return steps;
    }

    public int SegmentSteps(int index)=>TessellationPlan()[index];

    public static MaskVertex SampleEdge(IReadOnlyList<MaskVertex> points, int edge, double t,int? next=null)
    {
        var a = points[edge]; var b = points[next??(edge+1)%points.Count];
        var u = 1-t;
        return new MaskVertex(
            u*u*u*a.X + 3*u*u*t*(a.X+a.OutX) + 3*u*t*t*(b.X+b.InX) + t*t*t*b.X,
            u*u*u*a.Y + 3*u*u*t*(a.Y+a.OutY) + 3*u*t*t*(b.Y+b.InY) + t*t*t*b.Y,
            EdgeFeather: a.EdgeFeather);
    }

    // Adjacent edges meet at averaged endpoint values; the midpoint
    // retains the individual outgoing-edge feather setting.
    public double FeatherAtEdge(IReadOnlyList<MaskVertex> points,int edge,double t)
    {
        var n=points.Count;
        var current=points[edge].EdgeFeather??Feather;
        var previous=points[PreviousVertex(edge)].EdgeFeather??Feather;
        var next=points[NextVertex(edge)].EdgeFeather??Feather;
        return t<=.5 ? current+(previous-current)*(.5-t) :
            current+(next-current)*(t-.5);
    }

    public IReadOnlyList<MaskVertex> OutlineAt(double time,IReadOnlyList<int>? plan=null)
    {
        var points = VerticesAt(time);
        plan??=TessellationPlan();
        return Enumerable.Range(0, points.Count).SelectMany(edge =>
        {
            var steps = plan[edge];
            return Enumerable.Range(0, steps).Select(i =>
            {
                var t=(double)i/steps;
                var v=SampleEdge(points,edge,t,NextVertex(edge));
                return v with { EdgeFeather=FeatherAtEdge(points,edge,t) };
            });
        }).ToArray();
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public int OutlineVertexCount => TessellationPlan().Sum();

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
            X = Math.Clamp(x - dx, MinContourCoordinate, MaxContourCoordinate),
            Y = Math.Clamp(y - dy, MinContourCoordinate, MaxContourCoordinate) };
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
        if (frames.Count(k=>!k.Generated) > MaxPolygonKeys)
            throw new InvalidOperationException(
                $"Rotoscope contour supports at most {MaxPolygonKeys} manual shape keys.");
        return this with { PolygonKeys = frames };
    }

    public ClipMask InsertPolygonVertex(int afterIndex)
    {
        if (Shape != ClipMaskShape.Polygon ||
            PolygonVertices is not { Count: >= 3 and < MaxPolygonVertices } points ||
            afterIndex < 0 || afterIndex >= points.Count) return this;
        MaskVertex[] Insert(IReadOnlyList<MaskVertex> vertices)
        {
            var nextIndex=NextVertex(afterIndex);
            var next = vertices[nextIndex];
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
            result[nextIndex] = next with { InX = cd.X-d.X, InY = cd.Y-d.Y };
            var mid = new MaskVertex(centre.X, centre.Y, abc.X-centre.X, abc.Y-centre.Y,
                bcd.X-centre.X, bcd.Y-centre.Y, current.EdgeFeather);
            // Straight legacy segments need no handles or cubic subdivision.
            if (!current.HasHandles && !next.HasHandles)
            {
                result[afterIndex] = current;
                result[nextIndex] = next;
                mid = new MaskVertex(centre.X, centre.Y, EdgeFeather: current.EdgeFeather);
            }
            if (!IsContourCoordinate(mid.X) || !IsContourCoordinate(mid.Y))
                throw new InvalidOperationException("Inserted vertex exceeds the supported contour extent.");
            return result.Take(afterIndex + 1).Append(mid)
                .Concat(result.Skip(afterIndex + 1)).ToArray();
        }
        return this with
        {
            PolygonVertices = Insert(points),
            PolygonRingCounts = ResizeRing(afterIndex,1),
            PolygonKeys = PolygonKeys?.Select(key =>
                key with { Vertices = Insert(key.Vertices) }).ToArray()
        };
    }

    public ClipMask RemovePolygonVertex(int index)
    {
        if (Shape != ClipMaskShape.Polygon ||
            PolygonVertices is not { Count: > 3 } points ||
            index < 0 || index >= points.Count || RingSizeAt(index)<=3) return this;
        return this with
        {
            PolygonRingCounts = ResizeRing(index,-1),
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
        if(DenseMatte is { } dense)
            return result with { DenseMatte=dense with { Offset=dense.Offset+from } };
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
            MaskPolygonKey Boundary(double time,double localTime)
            {
                var exact = PolygonKeys?.FirstOrDefault(k=>Math.Abs(k.Time-time)<1e-9);
                if (exact is not null) return exact with { Time=localTime, Vertices=Shift(exact.Vertices) };
                return Application == MaskApplication.CornerPin
                    ? CrypticVideo.Services.CornerPinFilter.BoundaryKey(this,time,localTime)
                    : new MaskPolygonKey(localTime,Shift(UntrackedVerticesAt(time)),Generated:true);
            }
            var keys=PolygonKeys??Array.Empty<MaskPolygonKey>();
            var inside=keys.Where(k=>k.Time>from+1e-9 && k.Time<to-1e-9)
                .Select(k=>k with { Time=k.Time-from,Vertices=Shift(k.Vertices) }).ToList();
            // Do not insert redundant keys into the held portions outside
            // the animation. Otherwise a trim of a full tracking bank can
            // unnecessarily evict an interior sample.
            if(inside.Count==0 || keys.Count==0 || from>=keys[0].Time-1e-9)
                inside.Insert(0,Boundary(from,0));
            if(to-from>1e-9 && (inside.Count==1 || keys.Count==0 || to<=keys[^1].Time+1e-9))
                inside.Add(Boundary(to,to-from));
            var frames = SimplifyGeneratedKeys(inside.ToArray(),Feather);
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
            !Enum.IsDefined(mask.FeatherMode) || !Enum.IsDefined(mask.TrackingSampling) || mask.MotionBlurSamples is not (3 or 5 or 7) ||
            (mask.Shape != ClipMaskShape.Polygon && mask.TrackingMode != MaskTrackingMode.Translation) ||
            mask.Track?.Count > MaxTrackingPoints)
            return false;
        if(mask.Shape==ClipMaskShape.DenseSubject)
            return mask.DenseMatte is { } matte && mask.Application!=MaskApplication.CornerPin &&
                mask.Track is null && mask.PolygonVertices is null && mask.PolygonKeys is null &&
                mask.PolygonRingCounts is null && mask.Feather==0 && mask.MotionBlurSeconds==0 &&
                CrypticVideo.Services.DenseSubjectCodec.Valid(matte);
        if(mask.DenseMatte is not null)return false;
        static bool Between(double value, double min, double max) =>
            double.IsFinite(value) && value >= min && value <= max;
        static bool ValidVertex(MaskVertex? v) => v is not null &&
            IsContourCoordinate(v.X) && IsContourCoordinate(v.Y) &&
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
                mask.PolygonKeys?.Count > MaxTotalPolygonKeys)
                return false;
            if(mask.PolygonRingCounts is { } rings && (rings.Count is <1 or >MaxPolygonRings ||
                rings.Any(c=>c<3 || c>MaxPolygonVertices) || rings.Sum()!=vertices.Count))return false;
            var lastShape = -1.0;
            var manualCount=0; var generatedCount=0;
            foreach (var key in mask.PolygonKeys ?? Array.Empty<MaskPolygonKey>())
            {
                if (key is null || !Between(key.Time, 0, duration + 1e-6) ||
                    key.Time <= lastShape || key.Vertices is null ||
                    key.Vertices.Count != vertices.Count ||
                    key.Vertices.Any(v => !ValidVertex(v)) ||
                    (key.PinTransform is not null && (mask.Application!=MaskApplication.CornerPin || !key.PinTransform.IsFinite)))
                    return false;
                if(key.Generated) generatedCount++; else manualCount++;
                if(manualCount>MaxPolygonKeys || generatedCount>MaxGeneratedPolygonKeys) return false;
                lastShape = key.Time;
            }
        }
        else if ((mask.PolygonVertices?.Count ?? 0) != 0 ||
                 (mask.PolygonKeys?.Count ?? 0) != 0 || mask.PolygonRingCounts is not null) return false;
        if (mask.Application == MaskApplication.CornerPin &&
            (mask.Shape != ClipMaskShape.Polygon || mask.RingCount!=1 || mask.Inverted ||
             mask.TrackingMode != MaskTrackingMode.Translation ||
             mask.Track is { Count: > 0 } || mask.MotionBlurSeconds != 0 ||
             !IsPinQuad(mask.PolygonVertices!) ||
             (mask.PolygonKeys?.Any(k=>!IsPinQuad(k.Vertices)) ?? false) ||
             !CrypticVideo.Services.CornerPinFilter.ValidAnimation(mask))) return false;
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
        // Manual corrections are never overwritten by an automatic pass.
        // Retain generated samples outside the new analysis interval.
        var retained = existing.Where(k => !k.Generated || k.Time < samples[0].Time-.0005 ||
            k.Time > samples[^1].Time+.0005).ToList();
        if (existing.Count == 0 && samples[0].Time > .0005)
            retained.Add(new MaskPolygonKey(0, PolygonVertices!.ToArray(), Generated:true));
        var manual = retained.Where(k=>!k.Generated).ToArray();
        var merged = retained.Concat(samples.Where(k=>!manual.Any(m=>Math.Abs(m.Time-k.Time)<=.0005))
            .Select(k=>k with { Generated=true })).OrderBy(k=>k.Time).ToArray();
        return this with { PolygonKeys = SimplifyGeneratedKeys(merged,Feather) };
    }

    // Keep manual keys and exact interval endpoints, then retain generated
    // samples with the greatest geometric interpolation error. Unlike uniform
    // decimation this protects acceleration, abrupt changes and tangent motion.
    internal static MaskPolygonKey[] SimplifyGeneratedKeys(MaskPolygonKey[] keys,double feather)
    {
        if(keys.Count(k=>k.Generated)<=MaxGeneratedPolygonKeys) return keys;
        var keep=new SortedSet<int>{0,keys.Length-1};
        for(var i=0;i<keys.Length;i++) if(!keys[i].Generated) keep.Add(i);
        var queue=new PriorityQueue<(int Left,int Right,int Index),double>();
        void Enqueue(int left,int right)
        {
            if(right-left<2) return;
            var a=keys[left];var b=keys[right];var best=-1;var error=-1d;
            for(var i=left+1;i<right;i++)
            {
                var t=(keys[i].Time-a.Time)/Math.Max(1e-9,b.Time-a.Time);
                var e=0d;
                static double Delta(double x,double y,double actual,double t)=>Math.Abs(x+(y-x)*t-actual);
                for(var j=0;j<a.Vertices.Count;j++)
                {
                    var x=a.Vertices[j];var y=b.Vertices[j];var v=keys[i].Vertices[j];
                    e=Math.Max(e,Delta(x.X,y.X,v.X,t)); e=Math.Max(e,Delta(x.Y,y.Y,v.Y,t));
                    e=Math.Max(e,Delta(x.InX,y.InX,v.InX,t)); e=Math.Max(e,Delta(x.InY,y.InY,v.InY,t));
                    e=Math.Max(e,Delta(x.OutX,y.OutX,v.OutX,t)); e=Math.Max(e,Delta(x.OutY,y.OutY,v.OutY,t));
                    e=Math.Max(e,Delta(x.EdgeFeather??feather,y.EdgeFeather??feather,v.EdgeFeather??feather,t));
                }
                if(e>error){error=e;best=i;}
            }
            if(best>=0)queue.Enqueue((left,right,best),-error);
        }
        var initial=keep.ToArray();
        for(var i=1;i<initial.Length;i++)Enqueue(initial[i-1],initial[i]);
        var generated=keep.Count(i=>keys[i].Generated);
        while(generated<MaxGeneratedPolygonKeys && queue.TryDequeue(out var interval,out _))
        {
            if(!keep.Add(interval.Index))continue;
            if(keys[interval.Index].Generated)generated++;
            Enqueue(interval.Left,interval.Index);Enqueue(interval.Index,interval.Right);
        }
        return keep.Select(i=>keys[i]).ToArray();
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
