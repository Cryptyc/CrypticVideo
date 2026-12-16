using System.Buffers.Binary;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

// Explicit per-session proof, never a persistent machine-wide approval.
// Capture the same renderer's pre-display 10-bit transfer signal; no 8-bit
// tone map, encoder or display shoulder can hide a colour conversion error.
internal static class NativeMotionHdrQualification
{
    internal const string OptInVariable="CRYPTICVIDEO_EXPERIMENTAL_RESIDENT_HDR_MONITOR";
    internal static bool Enabled=>Environment.GetEnvironmentVariable(OptInVariable)=="1";

    internal static void ValidateAdmission(GpuCompositePlan plan,int width,int height)
    {
        var scene=plan.Graph.Snapshot;
        if(!Enabled || !plan.HasResidentMotion || !plan.ExactFramePlayback ||
            plan.NativeHdrProfile is not (VideoColourSpace.Rec2020Pq or VideoColourSpace.Rec2020Hlg) ||
            width<128 || height<128 || width>3840 || height>2160 ||
            (width&1)!=0 || (height&1)!=0 || scene.DurationSeconds is <=0 or >30 ||
            plan.Layers.Any(l=>l.MotionRole==0 || !l.Clip.IsStillImage || l.OrderedEffects ||
                l.Clip.TimeRemap.Enabled || !l.Clip.SourcePath.EndsWith(".png",StringComparison.OrdinalIgnoreCase)))
            throw new NotSupportedException("Resident HDR monitoring requires an opted-in bounded still-artwork group session.");
        _=NativeMotionResidentPlan.ParityFrames(scene,width,height);
    }

    internal static async Task ProveAsync(NativeGpuCompositor native,GpuCompositePlan plan,
        int width,int height,CancellationToken token)
    {
        ValidateAdmission(plan,width,height);
        var scene=plan.Graph.Snapshot;
        var frames=NativeMotionResidentPlan.ParityFrames(scene,width,height);
        var settings=new ExportSettings("motion-hdr-proof.mp4","hevc",width,height,12000,
            OutputColour:plan.NativeHdrProfile);
        var script=Path.Combine(Path.GetTempPath(),"cv-motion-hdr-proof-"+Guid.NewGuid().ToString("N")+".ffgraph");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var packed=new byte[checked(width*height*4)];
        var yuv=new byte[checked(width*height*3)];
        try
        {
            await NativeGpuExportService.ReadSamplesAsync(
                MotionParentParity.ReferenceInput(scene,settings,frames,script,"yuv420p10le"),
                "Resident HDR monitor reference",frames.Length,yuv.Length,(i,reference)=>
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    var frame=plan.Evaluate(SequenceTimecode.SecondsAt(frames[i],scene.FrameRate));
                    var wait=System.Diagnostics.Stopwatch.StartNew();
                    while(native.Render(frame.Times,frame.Layers,0,out _)==NativeGpuCompositor.FrameStatus.Busy)
                    {
                        timeout.Token.ThrowIfCancellationRequested();
                        if(wait.Elapsed>TimeSpan.FromSeconds(2))throw new TimeoutException("HDR proof GPU busy.");
                        Thread.Sleep(5);
                    }
                    native.CaptureHdrSignalFrame(0,packed);
                    ConvertToYuv420(packed,yuv,width,height);
                    if(!PassesSignalParity(reference,yuv,width,height))
                        throw new NotSupportedException($"Resident HDR signal failed independent parity at frame {frames[i]}.");
                },timeout.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            RendererProfiler.Observe("Qualified resident HDR monitor frames",frames.Length);
        }
        catch(OperationCanceledException) when(!token.IsCancellationRequested)
        { throw new TimeoutException("Resident HDR confidence proof exceeded its startup budget."); }
        finally
        {
            try { File.Delete(script); }
            catch(IOException ex) { DiagnosticsLog.LogIgnored("HDR motion proof cleanup",ex); }
            catch(UnauthorizedAccessException ex) { DiagnosticsLog.LogIgnored("HDR motion proof cleanup",ex); }
        }
    }

    // A sparse title cannot be qualified merely because almost every
    // pixel is black. In addition to the existing whole-frame policy,
    // measure the union of non-black luma/non-neutral chroma samples.
    internal static bool PassesSignalParity(ReadOnlySpan<byte> expected,ReadOnlySpan<byte> actual,int width,int height)
    {
        if(!HdrScopeMath.PassesTenBitYuv420Parity(expected,actual,width,height))return false;
        int plane=checked(width*height*2),chroma=plane/4;
        static bool ActivePlane(ReadOnlySpan<byte> a,ReadOnlySpan<byte> b,int neutral)
        {
            long count=0,error=0,large=0,severe=0;
            for(int i=0;i<a.Length;i+=2)
            {
                int x=BinaryPrimitives.ReadUInt16LittleEndian(a.Slice(i,2));
                int y=BinaryPrimitives.ReadUInt16LittleEndian(b.Slice(i,2));
                if(Math.Abs(x-neutral)<=4 && Math.Abs(y-neutral)<=4)continue;
                int delta=Math.Abs(x-y);
                count++;error+=delta;
                if(delta>16)large++;
                if(delta>32)severe++;
            }
            return error<=4*count && large*20<=count && severe*100<=count;
        }
        return ActivePlane(expected[..plane],actual[..plane],64) &&
            ActivePlane(expected.Slice(plane,chroma),actual.Slice(plane,chroma),512) &&
            ActivePlane(expected[(plane+chroma)..],actual[(plane+chroma)..],512);
    }

    // DXGI R10G10B10A2 is full-range transfer encoded Rec.2020 RGB. Convert
    // independently to limited-range YUV using the nonconstant luminance
    // matrix and centered 2x2 chroma. Compare the actual 10-bit planes.
    internal static void ConvertToYuv420(ReadOnlySpan<byte> packed,Span<byte> yuv,int width,int height)
    {
        if(width<=0 || height<=0 || (width&1)!=0 || (height&1)!=0 ||
            (long)width*height*4!=packed.Length || (long)width*height*3!=yuv.Length)
            throw new ArgumentException("Invalid HDR proof raster.");
        int pixels=width*height, plane=pixels*2, chroma=pixels/2;
        static void Put(Span<byte> output,int at,double value) =>
            BinaryPrimitives.WriteUInt16LittleEndian(output.Slice(at,2),(ushort)Math.Clamp(Math.Round(value),0,1023));
        for(int y=0;y<height;y+=2)
        for(int x=0;x<width;x+=2)
        {
            double cb=0,cr=0;
            for(int dy=0;dy<2;dy++)
            for(int dx=0;dx<2;dx++)
            {
                int at=(y+dy)*width+x+dx;
                uint word=BinaryPrimitives.ReadUInt32LittleEndian(packed.Slice(at*4,4));
                double r=(word&1023)/1023d,g=((word>>10)&1023)/1023d,b=((word>>20)&1023)/1023d;
                double l=.2627*r+.6780*g+.0593*b;
                Put(yuv,at*2,64+876*l);
                cb+=(b-l)/(2*(1-.0593));cr+=(r-l)/(2*(1-.2627));
            }
            int uv=(y/2*(width/2)+x/2)*2;
            Put(yuv,plane+uv,512+896*cb/4);
            Put(yuv,plane+chroma+uv,512+896*cr/4);
        }
    }
}
