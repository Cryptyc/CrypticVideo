using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Baked clip-local quadrilateral, inverse sampled with transparent
/// pixels outside the warped overlay. No live references to source clips.</summary>
internal static class CornerPinFilter
{
    private static string N(double v)=>v.ToString("0.########",CultureInfo.InvariantCulture);

    internal static ClipMask Bake(ClipMask mask,double sourceStart,double sourceDuration,
        double targetStart,double targetDuration)
    {
        if(mask.Shape!=ClipMaskShape.Polygon || mask.PolygonVertices?.Count!=4 ||
            mask.Application==MaskApplication.CornerPin ||
            mask.PolygonKeys is not { Count:>1 })
            throw new InvalidOperationException("Track a four-corner planar polygon first (top-left, top-right, bottom-right, bottom-left).");
        var first=Math.Max(sourceStart,targetStart);
        var last=Math.Min(sourceStart+sourceDuration,targetStart+targetDuration);
        if(last-first<=1e-6) throw new InvalidOperationException("The clips do not overlap.");
        var times=mask.PolygonKeys.Select(k=>sourceStart+k.Time)
            .Concat((mask.Track??Array.Empty<MaskTrackPoint>()).Select(k=>sourceStart+k.Time))
            .Where(t=>t>first+1e-6 && t<last-1e-6).Append(first).Append(last)
            .Distinct().OrderBy(t=>t).ToArray();
        if(times.Length>ClipMask.MaxPolygonKeys)
        {
            var original=times;
            times=Enumerable.Range(0,ClipMask.MaxPolygonKeys).Select(i=>original[
                (int)Math.Round(i*(original.Length-1.0)/(ClipMask.MaxPolygonKeys-1))]).ToArray();
        }
        var keys=times.Select(t=>new MaskPolygonKey(t-targetStart,
            mask.VerticesAt(t-sourceStart).Select(v=>new MaskVertex(v.X,v.Y)).ToArray())).ToArray();
        if(keys.Any(k=>!ClipMask.IsPinQuad(k.Vertices)))
            throw new InvalidOperationException("The tracked corners must form a clockwise, convex quadrilateral inside the frame.");
        // Fail before the undo transaction if any key cannot be inverted.
        foreach(var key in keys) _=Inverse(key.Vertices);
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

    // Interpolate inverse coefficients between baked keys. The endpoint
    // corner mapping is exact; the intermediate motion is an approximation.
    internal static string Video(IEnumerable<ClipMask>? masks,double offset=0,int bitDepth=8)
    {
        var pin=masks?.FirstOrDefault(m=>m.Enabled && m.Application==MaskApplication.CornerPin);
        if(pin is null) return "";
        if(!ClipMask.IsValid(pin,double.MaxValue)) throw new InvalidOperationException("Invalid corner pin.");
        var frames=(pin.PolygonKeys is { Count:>0 } keys ? keys :
            new[]{new MaskPolygonKey(0,pin.PolygonVertices!)}).Select(k=>(k.Time,Map:Inverse(k.Vertices))).ToArray();
        var time="(T+"+N(offset)+")";
        string Curve(Func<PlanarHomography,double> select)
        {
            var expression=N(select(frames[^1].Map));
            for(var i=frames.Length-2;i>=0;i--)
            {
                var a=frames[i];var b=frames[i+1];
                var start=select(a.Map);var delta=select(b.Map)-start;
                expression="if(lt("+time+","+N(b.Time)+"),"+N(start)+"+("+N(delta)+")*clip(("+
                    time+"-"+N(a.Time)+")/"+N(Math.Max(1e-8,b.Time-a.Time))+",0,1),"+expression+")";
            }
            return expression;
        }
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
