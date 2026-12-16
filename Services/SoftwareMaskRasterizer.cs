using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Immutable frame clock and normalized coverage raster dimensions.
/// The graph scales the grayscale plane to the actual fitted video raster
/// when a decoder or proxy negotiates a different size.</summary>
internal sealed record MaskRasterTiming(int Width,int Height,SequenceFrameRate Rate,
    double Duration,double FirstTime=0)
{
    internal MaskRasterTiming Fit(CanvasFit fit,double aspect)
    {
        var (w,h)=MaskGeometry.RasterSize(fit,aspect,Width,Height);
        // Bound unusual Fill aspect ratios; the graph matches the actual
        // source dimensions after decoding. Ordinary Fit/Stretch is exact.
        var scale=Math.Min(1,Math.Min(8192/Math.Max(1,w),8192/Math.Max(1,h)));
        return this with {Width=Math.Max(2,(int)Math.Round(w*scale)),
            Height=Math.Max(2,(int)Math.Round(h*scale))};
    }
}

internal sealed record MaskRasterRequest(ClipMask[] Masks,double Offset,int BitDepth,
    bool SeparateApplications,int ReferencePixels,MaskRasterTiming Timing)
{
    internal bool Static=>Masks.All(ClipMaskFilterBuilder.StaticRaster);
    internal long Frames=>Static?1:Math.Max(1,(long)Math.Ceiling(Timing.Duration*Timing.Rate.Value-1e-7)+1);
    internal void Validate()
    {
        if(Masks.Length is <1 or >ClipMask.MaxPerClip ||
            Masks.Any(m=>!m.Enabled || m.Application==MaskApplication.CornerPin ||
                !ClipMask.IsValid(m,double.MaxValue)) || BitDepth is not (8 or 10) ||
            Timing.Width is <2 or >8192 || Timing.Height is <2 or >8192 ||
            Timing.Rate.Numerator<=0 || Timing.Rate.Denominator<=0 || Timing.Rate.Value>240 ||
            !double.IsFinite(Timing.Duration) ||
            Timing.Duration<=0 || Timing.Duration>86400 ||
            !double.IsFinite(Timing.FirstTime+Offset))
            throw new InvalidOperationException("Invalid software mask raster request.");
    }
}

/// <summary>Evaluate all keyframes and shutter geometry once per frame.
/// Scanline parity and edge-local distance ranges avoid a per-pixel
/// traversal of the full contour or any FFmpeg expression AST.</summary>
internal sealed class SoftwareMaskRasterizer
{
    private sealed record Pose(double X,double Y,MaskVertex[] Vertices,int[] Next,double Feather);
    private sealed record Prepared(ClipMask Mask,Pose[] Poses);
    private readonly MaskRasterRequest _request;
    private readonly int[][] _plans;
    private readonly Dictionary<string,DenseSubjectCodec.Sampler> _dense=new();
    private Prepared[] _prepared=Array.Empty<Prepared>();
    private readonly float[] _sample,_sum,_clip,_effects,_nearest,_feather;
    private readonly double[] _crossings=new double[ClipMask.MaxOutlineVertices];
    private readonly int _w,_h;
    internal SoftwareMaskRasterizer(MaskRasterRequest request)
    {
        request.Validate();_request=request;_w=request.Timing.Width;_h=request.Timing.Height;
        _plans=request.Masks.Select(m=>m.Shape==ClipMaskShape.Polygon?
            m.TessellationPlan(request.ReferencePixels):Array.Empty<int>()).ToArray();
        foreach(var mask in request.Masks)
            if(mask.DenseMatte is { } dense)_dense[mask.Id]=new DenseSubjectCodec.Sampler(dense);
        _sample=new float[_w];_sum=new float[_w];_clip=new float[_w];_effects=new float[_w];
        _nearest=new float[_w];_feather=new float[_w];
    }

    internal void BeginFrame(long frame)
    {
        var time=_request.Offset+_request.Timing.FirstTime+
            frame*_request.Timing.Rate.Denominator/(double)_request.Timing.Rate.Numerator;
        foreach(var sampler in _dense.Values)sampler.At(time);
        _prepared=_request.Masks.Select((mask,index)=>{
            var plan=_plans[index];
            var next=mask.Shape==ClipMaskShape.Polygon?mask.OutlineNextIndices(plan):Array.Empty<int>();
            return new Prepared(mask,Enumerable.Range(0,mask.ShutterSampleCount).Select(i=>{
                var t=mask.SampleTime(time,i);var center=mask.CenterAt(t);
                var vertices=mask.Shape==ClipMaskShape.Polygon?mask.OutlineAt(t,plan).ToArray():Array.Empty<MaskVertex>();
                var feather=mask.LegacyFeather?0:vertices.Select(v=>v.EdgeFeather??mask.Feather)
                    .DefaultIfEmpty(mask.Feather).Max();
                return new Pose(center.X,center.Y,vertices,next,feather);
            }).ToArray());
        }).ToArray();
    }

    private static float Smooth(double x)
    {
        x=Math.Clamp(x,0,1);return (float)(x*x*(3-2*x));
    }

    private void Polygon(Pose p,double y)
    {
        var count=0;
        var radius=p.Feather;
        if(radius>1e-7){Array.Fill(_nearest,float.PositiveInfinity);Array.Clear(_feather);}
        for(var i=0;i<p.Vertices.Length;i++)
        {
            var a=p.Vertices[i];var b=p.Vertices[p.Next[i]];
            if((a.Y>y)!=(b.Y>y))_crossings[count++]=a.X+(y-a.Y)*(b.X-a.X)/(b.Y-a.Y);
            if(radius<=1e-7 || y<Math.Min(a.Y,b.Y)-radius || y>Math.Max(a.Y,b.Y)+radius)continue;
            var dx=b.X-a.X;var dy=b.Y-a.Y;var den=Math.Max(1e-12,dx*dx+dy*dy);
            var first=Math.Max(0,(int)Math.Ceiling((Math.Min(a.X,b.X)-radius)*_w));
            var last=Math.Min(_w-1,(int)Math.Floor((Math.Max(a.X,b.X)+radius)*_w));
            var af=a.EdgeFeather??0;var bf=b.EdgeFeather??0;
            for(var x=first;x<=last;x++)
            {
                var vx=x/(double)_w-a.X;var vy=y-a.Y;
                var t=Math.Clamp((vx*dx+vy*dy)/den,0,1);
                var ex=vx-t*dx;var ey=vy-t*dy;var d=ex*ex+ey*ey;
                if(d>=_nearest[x])continue;
                _nearest[x]=(float)d;_feather[x]=(float)(af+(bf-af)*t);
            }
        }
        Array.Sort(_crossings,0,count);
        var inside=(count&1)!=0;var crossing=0;
        for(var x=0;x<_w;x++)
        {
            var u=x/(double)_w;
            while(crossing<count && u>=_crossings[crossing]){inside=!inside;crossing++;}
            var f=radius>1e-7?_feather[x]:0;
            _sample[x]=f<=1e-7?(inside?1:0):
                Smooth(.5+(inside?1:-1)*Math.Sqrt(_nearest[x])/(2*f));
        }
    }

    private void Primitive(ClipMask m,Pose p,double y)
    {
        var dy=Math.Abs(y-p.Y);var hw=m.Width*.5;var hh=m.Height*.5;
        for(var x=0;x<_w;x++)
        {
            var dx=Math.Abs(x/(double)_w-p.X);
            var d=m.Shape==ClipMaskShape.Rectangle?Math.Min(hw-dx,hh-dy):
                1-Math.Sqrt(dx*dx/(hw*hw)+dy*dy/(hh*hh));
            _sample[x]=m.Feather<1e-7?(d>0?1:0):(float)Math.Clamp(d/m.Feather,0,1);
        }
    }

    internal void Row(int y,Span<byte> output)
    {
        var clipFound=false;var effectsFound=false;
        Array.Fill(_clip,1);Array.Fill(_effects,1);
        foreach(var item in _prepared)
        {
            var mask=item.Mask;Array.Clear(_sum);
            foreach(var p in item.Poses)
            {
                if(_dense.TryGetValue(mask.Id,out var dense))
                {
                    for(int x=0;x<_w;x++)_sample[x]=dense.Coverage((x+.5)/_w,(y+.5)/_h);
                }
                else if(mask.Shape==ClipMaskShape.Polygon)Polygon(p,y/(double)_h);
                else Primitive(mask,p,y/(double)_h);
                for(var x=0;x<_w;x++)_sum[x]+=mask.Inverted?1-_sample[x]:_sample[x];
            }
            var isEffects=_request.SeparateApplications && mask.Application==MaskApplication.Effects;
            var group=isEffects?_effects:_clip;var found=isEffects?effectsFound:clipFound;
            for(var x=0;x<_w;x++)
            {
                var a=_sum[x]/item.Poses.Length;
                if(mask.CombineMode==MaskCombineMode.Subtract)a=1-a;
                group[x]=!found?a:mask.CombineMode==MaskCombineMode.Add?
                    Math.Max(group[x],a):Math.Min(group[x],a);
            }
            if(isEffects)effectsFound=true;else clipFound=true;
        }
        var max=_request.BitDepth==10?1023:255;
        for(var x=0;x<_w;x++)
        {
            var value=(int)Math.Round(Math.Clamp(_clip[x]*_effects[x],0,1)*max);
            if(_request.BitDepth==10){output[2*x]=(byte)value;output[2*x+1]=(byte)(value>>8);}
            else output[x]=(byte)value;
        }
    }
}
