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
        // Reject a pole/collapsed quad between keys as well as at endpoints.
        for(var i=1;i<keys.Length;i++)
            foreach(var t in new[]{.25,.5,.75})
                if(!TryQuad(Blend(Map(keys[i-1]),Map(keys[i]),t),out _))
                    throw new InvalidOperationException("The interpolated perspective attachment leaves the frame or collapses.");
        var pin=new ClipMask(Guid.NewGuid().ToString("N"),ClipMaskShape.Polygon,"Perspective corner pin",
            Feather:0,Application:MaskApplication.CornerPin,PolygonVertices:keys[0].Vertices,PolygonKeys:keys);
        if(!ClipMask.IsValid(pin,targetDuration))
            throw new InvalidOperationException("Invalid corner-pin keys.");
        return pin;
    }

    internal static PlanarHomography Inverse(IReadOnlyList<MaskVertex> quad)
    {
        if(!ClipMask.IsPinQuad(quad)) throw new InvalidOperationException("Invalid corner pin.");
        var uv=new[]{(0d,0d),(1d,0d),(1d,1d),(0d,1d)};
        var matches=quad.Select((v,i)=>(X:v.X,Y:v.Y,U:uv[i].Item1,V:uv[i].Item2)).ToArray();
        if(!PlanarHomography.TryFit(matches,CancellationToken.None,out var map))
            throw new InvalidOperationException("Degenerate corner pin.");
        return map;
    }

    private static PlanarHomography Map(MaskPolygonKey key) =>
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

    internal static MaskPolygonKey BoundaryKey(ClipMask pin,double time,double localTime)
    {
        var keys=pin.PolygonKeys;
        PlanarHomography h;
        if(keys is not {Count:>0})h=Inverse(pin.PolygonVertices!);
        else if(time<=keys[0].Time)h=Map(keys[0]);
        else if(time>=keys[^1].Time)h=Map(keys[^1]);
        else
        {
            var i=1;while(time>keys[i].Time)i++;
            var a=keys[i-1];var b=keys[i];
            h=Blend(Map(a),Map(b),(time-a.Time)/(b.Time-a.Time));
        }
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
        var time="(T+"+N(offset)+")";
        string Curve(Func<PlanarHomography,double> select) =>
            ClipMaskFilterBuilder.KeyCurve(frames.Select(k=>(k.Time,select(k.Map))).ToArray(),time);
        string Row(Func<PlanarHomography,double> a,Func<PlanarHomography,double> b,Func<PlanarHomography,double> c)
            => "("+Curve(a)+")*X/W+("+Curve(b)+")*Y/H+("+Curve(c)+")";
        var setup="st(0,"+Row(h=>h.G,h=>h.H,_=>1)+");"+
            "st(1,("+Row(h=>h.A,h=>h.B,h=>h.C)+")/if(lt(abs(ld(0)),0.000001),0.000001,ld(0)));"+
            "st(2,("+Row(h=>h.D,h=>h.E,h=>h.F)+")/if(lt(abs(ld(0)),0.000001),0.000001,ld(0)));";
        string Channel(string name,string outside) => setup+
            "if(gte(abs(ld(0)),0.000001)*between(ld(1),0,1)*between(ld(2),0,1),"+
            name+"(ld(1)*(W-1),ld(2)*(H-1)),"+outside+")";
        return (bitDepth==10
            ? ",format=yuva444p10le,geq=lum='"+Channel("lum","64")+"':cb='"+Channel("cb","512")+"':cr='"+Channel("cr","512")+"'"
            : ",format=gbrap,geq=r='"+Channel("r","0")+"':g='"+Channel("g","0")+"':b='"+Channel("b","0")+"'")+
            ":a='"+Channel("alpha","0")+"'"+(bitDepth==10?"":",format=rgba");
    }
}
