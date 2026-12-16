using System.Runtime.CompilerServices;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Frame-local alpha requests owned by the exact native uniform
/// array. Resolve on the rendering worker, not during UI plan evaluation.</summary>
internal sealed class GpuDenseMaskFrame
{
    internal const int MaximumPlanes=GpuCompositePlan.MaximumStages*ClipMask.MaxPerClip;
    internal sealed record Plane(DenseSubjectMatte Matte,double Time);
    private static readonly ConditionalWeakTable<GpuLayerConstants[],GpuDenseMaskFrame> Frames=new();
    private static readonly ConditionalWeakTable<DenseSubjectMatte,DenseSubjectCodec.Sampler> Samplers=new();
    private readonly Plane[] _planes;
    private readonly ushort[]? _packed;
    private GpuDenseMaskFrame(ushort[] packed){_planes=Array.Empty<Plane>();_packed=packed;}
    private GpuDenseMaskFrame(Plane[] planes)=>_planes=planes;
    internal int Count=>_packed is null?_planes.Length:_packed.Length/DenseSubjectCodec.Pixels;
    internal static void AttachPacked(GpuLayerConstants[] layers,ushort[] packed)
    {
        Frames.Remove(layers);
        if(packed.Length==0)return;
        if(packed.Length%DenseSubjectCodec.Pixels!=0 || packed.Length/DenseSubjectCodec.Pixels>MaximumPlanes)
            throw new InvalidDataException("Invalid worker matte payload.");
        Frames.Add(layers,new GpuDenseMaskFrame(packed));
    }

    internal static void Attach(GpuLayerConstants[] layers,List<Plane> planes)
    {
        if(planes.Count==0)return;
        if(planes.Count>MaximumPlanes)throw new NotSupportedException("Dense mask frame exceeds the native texture budget.");
        Frames.Add(layers,new(planes.ToArray()));
    }
    internal static GpuDenseMaskFrame? Get(GpuLayerConstants[] layers,double[] times)
    {
        Frames.TryGetValue(layers,out var frame);
        Span<bool> seen=stackalloc bool[MaximumPlanes];
        seen.Clear();
        int count=0;
        for(int i=0;i<layers.Length;i++)
        {
            if(times[i]<0)continue;
            ref var layer=ref layers[i];
            for(int m=0;m<ClipMask.MaxPerClip;m++)
            {
                if(m>=layer.Operation.Z || layer.MaskBank[m].X!=4)continue;
                float slice=layer.MaskBank[8+m*GpuLayerConstants.MaskVertexBudget].X;
                if(frame is null || !float.IsFinite(slice) || slice<0 || slice>=frame.Count ||
                    slice!=(int)slice || seen[(int)slice])
                    throw new InvalidOperationException("Native dense mask payload is missing or invalid.");
                seen[(int)slice]=true;count++;
            }
        }
        if(count!=(frame?.Count??0))
            throw new InvalidOperationException("Native dense mask payload does not match active stages.");
        return frame;
    }
    internal ushort[] Pack()
    {
        if(_packed is not null)return _packed;
        var result=new ushort[checked(Count*DenseSubjectCodec.Pixels)];
        for(int i=0;i<Count;i++)
        {
            var plane=_planes[i];
            var sampler=Samplers.GetValue(plane.Matte,m=>new(m));
            lock(sampler)
            {
                sampler.At(plane.Time);
                sampler.CopyPlane16(result.AsSpan(i*DenseSubjectCodec.Pixels,DenseSubjectCodec.Pixels));
            }
        }
        return result;
    }
}
