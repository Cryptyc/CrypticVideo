using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Baked clip-local quadrilateral, inverse sampled with transparent
/// pixels outside the warped overlay. No live references to source clips.</summary>
internal static class CornerPinFilter
{
    private static string N(double v)=>v.ToString("0.########",CultureInfo.InvariantCulture);

    internal static ClipMask Bake(ClipMask mask,double sourceStart,double sourceDuration,
        double targetStart,double targetDuration,
        Func<double,IReadOnlyList<MaskVertex>,IReadOnlyList<MaskVertex>>? mapToCanvas=null,
        IEnumerable<double>? additionalSourceTimes=null)
    {
        if(mask.Shape!=ClipMaskShape.Polygon || mask.RingCount!=1 || mask.PolygonVertices?.Count!=4 ||
            mask.Application==MaskApplication.CornerPin ||
            mask.PolygonKeys is not { Count:>1 })
            throw new InvalidOperationException("Track a four-corner planar polygon first (top-left, top-right, bottom-right, bottom-left).");
        var first=Math.Max(sourceStart,targetStart);
        var last=Math.Min(sourceStart+sourceDuration,targetStart+targetDuration);
        if(last-first<=1e-6) throw new InvalidOperationException("The clips do not overlap.");
        var times=mask.PolygonKeys.Select(k=>sourceStart+k.Time)
            .Concat((mask.Track??Array.Empty<MaskTrackPoint>()).Select(k=>sourceStart+k.Time))
            .Concat((additionalSourceTimes??Array.Empty<double>()).Select(t=>sourceStart+t))
            .Where(t=>t>first+1e-6 && t<last-1e-6).Append(first).Append(last)
            .Distinct().OrderBy(t=>t).ToArray();
        var keys=times.Select(t=>{
            var local=t-sourceStart;
            var vertices=mask.VerticesAt(local);
            vertices=mapToCanvas?.Invoke(local,vertices)??vertices;
            return new MaskPolygonKey(t-targetStart,
                vertices.Select(v=>new MaskVertex(v.X,v.Y)).ToArray(),Generated:true);
        }).ToArray();
        if(keys.Any(k=>!ClipMask.IsPinQuad(k.Vertices)))
            throw new InvalidOperationException("The tracked corners must form a clockwise, convex quadrilateral inside the frame.");
        // Fail before the undo transaction if any key cannot be inverted.
        keys=keys.Select(key=>{
            var h=Inverse(key.Vertices);
            return key with { PinTransform=new MaskPinTransform(h.A,h.B,h.C,h.D,h.E,h.F,h.G,h.H) };
        }).ToArray();
        keys=ClipMask.SimplifyGeneratedKeys(keys,0);
        // IsValid below checks the entire interpolated interval, not
        // just a few sampled poses.
        var pin=new ClipMask(Guid.NewGuid().ToString("N"),ClipMaskShape.Polygon,"Perspective corner pin",
            Feather:0,Application:MaskApplication.CornerPin,PolygonVertices:keys[0].Vertices,PolygonKeys:keys);
        if(!ClipMask.IsValid(pin,targetDuration))
            throw new InvalidOperationException("Invalid corner-pin keys.");
        return pin;
    }

    internal static PlanarHomography Inverse(IReadOnlyList<MaskVertex> quad)
    {
        if(!ClipMask.IsPinQuad(quad)) throw new InvalidOperationException("Invalid corner pin.");
        if(quad.SequenceEqual(IdentityQuad()))return new(1,0,0,0,1,0,0,0);
        var uv=new[]{(0d,0d),(1d,0d),(1d,1d),(0d,1d)};
        var matches=quad.Select((v,i)=>(X:v.X,Y:v.Y,U:uv[i].Item1,V:uv[i].Item2)).ToArray();
        if(!PlanarHomography.TryFit(matches,CancellationToken.None,out var map))
            throw new InvalidOperationException("Degenerate corner pin.");
        return map;
    }

    internal static PlanarHomography Map(MaskPolygonKey key) =>
        key.PinTransform is { } h ? new(h.A,h.B,h.C,h.D,h.E,h.F,h.G,h.H) : Inverse(key.Vertices);

    private static PlanarHomography Blend(PlanarHomography a,PlanarHomography b,double t)
    {
        static double L(double x,double y,double t)=>x+(y-x)*t;
        return new(L(a.A,b.A,t),L(a.B,b.B,t),L(a.C,b.C,t),L(a.D,b.D,t),
            L(a.E,b.E,t),L(a.F,b.F,t),L(a.G,b.G,t),L(a.H,b.H,t));
    }

    private static bool TryQuad(PlanarHomography h,out MaskVertex[] quad)
    {
        var uv=new[]{(0d,0d),(1d,0d),(1d,1d),(0d,1d)};
        quad=new MaskVertex[4];
        for(var i=0;i<4;i++)
        {
            var (u,v)=uv[i];var a=h.A-u*h.G;var b=h.B-u*h.H;
            var c=h.D-v*h.G;var d=h.E-v*h.H;var e=u-h.C;var f=v-h.F;
            var determinant=a*d-b*c;
            if(Math.Abs(determinant)<1e-12)return false;
            var x=(e*d-b*f)/determinant;var y=(a*f-e*c)/determinant;
            if(!double.IsFinite(x+y)||x< -1e-8||x>1+1e-8||y< -1e-8||y>1+1e-8||
                h.Denominator(x,y)<=1e-6)return false;
            quad[i]=new MaskVertex(Math.Clamp(x,0,1),Math.Clamp(y,0,1));
        }
        return ClipMask.IsPinQuad(quad);
    }

    internal static IReadOnlyList<MaskVertex> InterpolatedVertices(MaskPolygonKey a,MaskPolygonKey b,double t)
    {
        if(TryQuad(Blend(Map(a),Map(b),t),out var quad))return quad;
        // Retain a valid display contour for older baked pins with a
        // projective horizon between keys. Rendering still uses exact coefficients.
        return a.Vertices.Zip(b.Vertices,(x,y)=>new MaskVertex(x.X+(y.X-x.X)*t,x.Y+(y.Y-x.Y)*t)).ToArray();
    }

    internal static PlanarHomography MapAt(ClipMask pin,double time)
    {
        var keys=pin.PolygonKeys;
        if(keys is not {Count:>0})return Inverse(pin.PolygonVertices!);
        if(time<=keys[0].Time)return Map(keys[0]);
        if(time>=keys[^1].Time)return Map(keys[^1]);
        var lo=0;var hi=keys.Count-1;
        while(hi-lo>1)
        {
            var mid=(lo+hi)/2;
            if(time<keys[mid].Time)hi=mid;else lo=mid;
        }
        var a=keys[lo];var b=keys[hi];
        return Blend(Map(a),Map(b),(time-a.Time)/(b.Time-a.Time));
    }

    internal static ClipMask Create()
    {
        var quad=IdentityQuad();
        return new ClipMask(Guid.NewGuid().ToString("N"),ClipMaskShape.Polygon,"Perspective corner pin",
            Feather:0,Application:MaskApplication.CornerPin,PolygonVertices:quad);
    }

    private static MaskVertex[] IdentityQuad()=>new[]{
        new MaskVertex(0,0),new MaskVertex(1,0),new MaskVertex(1,1),new MaskVertex(0,1)};

    internal static bool NeutralTarget(TimelineClip clip) =>
        !clip.IsAudio && !clip.IsAdjustmentLayer && clip.Fit==CanvasFit.Stretch &&
        Math.Abs(clip.Zoom-1)<1e-6 && Math.Abs(clip.RotationDegrees)<1e-6 &&
        Math.Abs(clip.PositionX)<1e-6 && Math.Abs(clip.PositionY)<1e-6 &&
        !clip.Keyframes.Any(k=>k.Property is ClipKeyframeProperty.Zoom or
            ClipKeyframeProperty.Rotation or ClipKeyframeProperty.PositionX or ClipKeyframeProperty.PositionY);

    internal static ClipMask EditCorner(ClipMask pin,double time,int index,double x,double y,double duration)
    {
        if(index is <0 or >3 || !double.IsFinite(x+y))return pin;
        var quad=pin.UntrackedVerticesAt(time).ToArray();
        quad[index]=new MaskVertex(Math.Clamp(x,0,1),Math.Clamp(y,0,1));
        return EditPose(pin,time,quad,duration);
    }

    internal static ClipMask ResetPose(ClipMask pin,double time,double duration) =>
        EditPose(pin,time,IdentityQuad(),duration);
    internal static ClipMask SetKey(ClipMask pin,double time,double duration) =>
        SetPose(pin,time,pin.UntrackedVerticesAt(time).ToArray(),MapAt(pin,time),duration);

    private static ClipMask EditPose(ClipMask pin,double time,MaskVertex[] quad,double duration)
    {
        if(!ClipMask.IsPinQuad(quad))
            throw new InvalidOperationException("Keep the four corners clockwise, convex and inside the canvas.");
        return SetPose(pin,time,quad,Inverse(quad),duration);
    }

    private static ClipMask SetPose(ClipMask pin,double time,MaskVertex[] quad,PlanarHomography h,double duration)
    {
        if(pin.Application!=MaskApplication.CornerPin || !double.IsFinite(time) || time<0 || time>duration+1e-6)
            throw new InvalidOperationException("Invalid corner-pin edit time.");
        var existing=pin.PolygonKeys??Array.Empty<MaskPolygonKey>();
        // A first manual edit after t=0 must preserve the initial pose.
        var baseline=existing.Count==0 && time>.0005?new[]{BoundaryKey(pin,0,0)}:Array.Empty<MaskPolygonKey>();
        var key=new MaskPolygonKey(time,quad,Generated:false,
            PinTransform:new(h.A,h.B,h.C,h.D,h.E,h.F,h.G,h.H));
        var keys=existing.Concat(baseline).Where(k=>Math.Abs(k.Time-time)>.0005)
            .Append(key).OrderBy(k=>k.Time).ToArray();
        var next=pin with {PolygonKeys=keys};
        if(!ClipMask.IsValid(next,duration))
            throw new InvalidOperationException("Corner-pin edit exceeds the key budget or creates an invalid interpolated pose.");
        return next;
    }

    internal static ClipMask RemoveKey(ClipMask pin,double time,double duration)
    {
        var next=pin.RemovePolygonKey(time);
        if(!ClipMask.IsValid(next,duration))
            throw new InvalidOperationException("Removing this key would create an invalid corner-pin interval.");
        return next;
    }

    // Validate stored inverse coefficients as well as the actual corner
    // geometry. Between keys each homogeneous corner is quadratic in t
    // and the determinant is cubic; check their extrema over [0,1].
    internal static bool ValidAnimation(ClipMask pin)
    {
        try
        {
            var keys=pin.PolygonKeys is {Count:>0} k?k:
                new[]{new MaskPolygonKey(0,pin.PolygonVertices!)};
            PlanarHomography? previous=null;
            foreach(var key in keys)
            {
                var h=Map(key);
                if(!TryQuad(h,out var quad) ||
                    quad.Zip(key.Vertices,(a,b)=>Math.Abs(a.X-b.X)+Math.Abs(a.Y-b.Y)).Any(e=>e>1e-6))
                    return false;
                if(previous is { } p && !ValidInterval(p,h))return false;
                if(previous is null && !ValidInterval(h,h))return false;
                previous=h;
            }
            return true;
        }
        catch(InvalidOperationException){return false;}
    }

    private static double Determinant(PlanarHomography h)=>
        h.A*(h.E-h.F*h.H)-h.B*(h.D-h.F*h.G)+h.C*(h.D*h.H-h.E*h.G);

    private static bool ValidInterval(PlanarHomography a,PlanarHomography b)
    {
        // Reconstruct exact polynomial coefficients from equally spaced
        // samples. Evaluate endpoints and all interior stationary points.
        static bool Positive(Func<double,double> f,bool cubic,double epsilon)
        {
            var v0=f(0);var v1=f(1);var vh=f(.5);
            if(!double.IsFinite(v0+v1+vh) || Math.Min(v0,v1)<epsilon)return false;
            var c3=0d;var c2=2*(v1+v0-2*vh);var c1=v1-v0-c2;
            if(cubic)
            {
                var q=f(.25);
                c3=(q-v0-c1*.25-c2*.0625)/(.25*(.25-.5)*(.25-1));
                c2-=1.5*c3;c1+=.5*c3;
            }
            bool At(double t)=>t<=0||t>=1||double.IsFinite(f(t))&&f(t)>=epsilon;
            if(Math.Abs(c3)<1e-12*Math.Max(1,Math.Abs(c2)+Math.Abs(c1)))
                return Math.Abs(c2)<1e-15 || At(-c1/(2*c2));
            var discriminant=4*c2*c2-12*c3*c1;
            if(discriminant<0)return true;
            var root=Math.Sqrt(discriminant);
            return At((-2*c2-root)/(6*c3))&&At((-2*c2+root)/(6*c3));
        }
        if(!Positive(t=>Determinant(Blend(a,b,t)),true,1e-10))return false;
        foreach(var (u,v) in new[]{(0d,0d),(1d,0d),(1d,1d),(0d,1d)})
        {
            (double X,double Y,double W) Point(double t)
            {
                var h=Blend(a,b,t);
                var m=h.A-u*h.G;var n=h.B-u*h.H;
                var p=h.D-v*h.G;var q=h.E-v*h.H;
                var e=u-h.C;var f=v-h.F;
                return (e*q-n*f,m*f-e*p,m*q-n*p);
            }
            if(!Positive(t=>Point(t).W,false,1e-10) ||
                !Positive(t=>Point(t).X+1e-8*Point(t).W,false,-1e-10) ||
                !Positive(t=>Point(t).Y+1e-8*Point(t).W,false,-1e-10) ||
                !Positive(t=>(1+1e-8)*Point(t).W-Point(t).X,false,-1e-10) ||
                !Positive(t=>(1+1e-8)*Point(t).W-Point(t).Y,false,-1e-10))
                return false;
        }
        return true;
    }

    internal static MaskPolygonKey BoundaryKey(ClipMask pin,double time,double localTime)
    {
        var h=MapAt(pin,time);
        var vertices=TryQuad(h,out var quad)?quad:pin.UntrackedVerticesAt(time);
        if(!ClipMask.IsPinQuad(vertices)) vertices=pin.PolygonVertices!;
        return new MaskPolygonKey(localTime,vertices.ToArray(),Generated:true,
            PinTransform:new(h.A,h.B,h.C,h.D,h.E,h.F,h.G,h.H));
    }

    // Interpolate inverse coefficients between baked keys. The endpoint
    // corner mapping is exact; the intermediate motion is an approximation.
    internal static string Video(IEnumerable<ClipMask>? masks,double offset=0,int bitDepth=8)
    {
        var pin=masks?.FirstOrDefault(m=>m.Enabled && m.Application==MaskApplication.CornerPin);
        if(pin is null) return "";
        if(!ClipMask.IsValid(pin,double.MaxValue)) throw new InvalidOperationException("Invalid corner pin.");
        var frames=(pin.PolygonKeys is { Count:>0 } keys ? keys :
            new[]{new MaskPolygonKey(0,pin.PolygonVertices!)}).Select(k=>(k.Time,Map:Map(k))).ToArray();
        if(frames.All(k=>k.Map==new PlanarHomography(1,0,0,0,1,0,0,0)))return "";
        var time="(T+"+N(offset)+")";
        string Curve(Func<PlanarHomography,double> select) =>
            ClipMaskFilterBuilder.KeyCurve(frames.Select(k=>(k.Time,select(k.Map))).ToArray(),time);
        string Row(Func<PlanarHomography,double> a,Func<PlanarHomography,double> b,Func<PlanarHomography,double> c)
            => "("+Curve(a)+")*(X+0.5)/W+("+Curve(b)+")*(Y+0.5)/H+("+Curve(c)+")";
        var setup="st(0,"+Row(h=>h.G,h=>h.H,_=>1)+");"+
            "st(1,("+Row(h=>h.A,h=>h.B,h=>h.C)+")/if(lt(abs(ld(0)),0.000001),0.000001,ld(0)));"+
            "st(2,("+Row(h=>h.D,h=>h.E,h=>h.F)+")/if(lt(abs(ld(0)),0.000001),0.000001,ld(0)));";
        string Channel(string name,string outside) => setup+
            "if(gte(ld(0),0.000001)*between(ld(1),0,1)*between(ld(2),0,1),"+
            name+"(clip(ld(1)*W-0.5,0,W-1),clip(ld(2)*H-0.5,0,H-1)),"+outside+")";
        return (bitDepth==10
            ? ",format=yuva444p10le,geq=lum='"+Channel("lum","64")+"':cb='"+Channel("cb","512")+"':cr='"+Channel("cr","512")+"'"
            : ",format=gbrap,geq=r='"+Channel("r","0")+"':g='"+Channel("g","0")+"':b='"+Channel("b","0")+"'")+
            ":a='"+Channel("alpha","0")+"'"+(bitDepth==10?"":",format=rgba");
    }
}
