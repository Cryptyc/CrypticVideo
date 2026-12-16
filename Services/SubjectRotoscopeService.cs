using System.Diagnostics;
using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Independent AI inference with stable editable temporal contour correspondence.</summary>
internal static class SubjectRotoscopeService
{
    internal const double MaxSeconds=120;
    private const int Side=SubjectIsolationService.Side;
    private const int Bytes=Side*Side*3;

    internal static async Task<ClipMask> AnalyzeAsync(string path,double sourceIn,double duration,
        SequenceFrameRate rate,SubjectModelSettings model,CancellationToken token,bool dense=false,IProgress<string>? progress=null)
    {
        if(!rate.IsValid || !double.IsFinite(sourceIn) || sourceIn<0 ||
            !double.IsFinite(duration) || duration<=0 || duration>MaxSeconds)
            throw new ArgumentException("Invalid AI roto clip timing (maximum 120 seconds).");
        var last=Math.Max(0L,(long)Math.Ceiling(duration*rate.Value-1e-7)-1);
        var stride=Math.Max(1L,Math.Max((long)Math.Round(rate.Value/8), (last+158)/159));
        var indices=new List<long>();
        for(long i=0;i<last;i+=stride)indices.Add(i);
        indices.Add(last);
        if(indices.Count<2 && !dense)throw new InvalidOperationException("AI roto needs at least two video frames.");
        double Time(long i)=>i*rate.Denominator/(double)rate.Numerator;
        var revision=MaskGeometry.FileRevision(path);
        if(revision.Length<0)throw new FileNotFoundException("AI source missing.",path);
        string? cache=null;
        if(dense)
        {
            await Task.Run(()=>SubjectModelCache.VerifyIdentity(model,token),token);
            cache=SubjectAnalysisCache.PathFor(path,revision,sourceIn,duration,rate,model);
            var cached=await SubjectAnalysisCache.ReadAsync(cache,token);
            if(cached is not null && MaskGeometry.FileRevision(path)==revision)
                return new ClipMask(Guid.NewGuid().ToString("N"),ClipMaskShape.DenseSubject,"AI soft matte",
                    Feather:0,DenseMatte:cached);
        }
        static string F(double x)=>x.ToString("0.#########",CultureInfo.InvariantCulture);
        var seek=Math.Max(0,Math.Floor(sourceIn)-1);
        var filter=$"trim=start={F(sourceIn-seek)},settb=AVTB,setpts=PTS+round(({F(seek-sourceIn)})/TB),"+
            $"fps={rate.Ffmpeg}:start_time=0,select=not(mod(n\\,{stride}))+eq(n\\,{last}),scale={Side}:{Side},format=rgb24";
        var info=new ProcessStartInfo { FileName=FfmpegMediaService.FindTool("ffmpeg"),
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true };
        foreach(var arg in new[]{"-hide_banner","-loglevel","error","-nostdin","-ss",F(seek),"-i",path,
            "-an","-sn","-dn","-vf",filter,"-fps_mode","passthrough","-frames:v",indices.Count.ToString(CultureInfo.InvariantCulture),
            "-pix_fmt","rgb24","-f","rawvideo","pipe:1"})info.ArgumentList.Add(arg);
        // Release decoder resources before acquiring the inference lease.
        var frames=new List<byte[]>(indices.Count);
        await using(var child=await ChildProcess.StartScheduledAsync(info,"AI roto decode",token,
            GlobalResourceManager.Priority.Normal,cpu:1,executionLimit:TimeSpan.FromMinutes(3)))
        {
            foreach(var _ in indices)
            {
                var rgb=new byte[Bytes];
                await child.Process.StandardOutput.BaseStream.ReadExactlyAsync(rgb,child.ExecutionToken);
                frames.Add(rgb);
            }
            await child.WaitForSuccessAsync("AI roto decode failed",child.ExecutionToken);
        }
        using var lease=await GlobalResourceManager.Shared.AcquireAsync(
            GlobalResourceManager.Priority.Normal,2,1,token,"AI roto inference");
        // Flow and inference must not compete for the exclusive GPU tracking permit.
        var motion=dense?await Task.Run(()=>{
            var fields=new SubjectMatteMotion.Field?[frames.Count];
            using var tracker=NativeOpticalFlowTracker.TryOpen();
            for(int i=1;i<frames.Count;i++)
            {
                lease.Token.ThrowIfCancellationRequested();
                progress?.Report($"AI motion analysis {i}/{frames.Count-1}…");
                fields[i]=SubjectMatteMotion.Estimate(frames[i-1],frames[i],lease.Token,tracker);
            }
            return fields;
        },lease.Token):null;
        var result=await Task.Run(()=>{
            var inferenceToken=lease.Token;
            var predictions=SubjectInferenceWorker.PredictBatch(model,frames,inferenceToken);
            var contours=new List<SubjectIsolationService.SubjectContour>(frames.Count);
            using var writer=new DenseSubjectCodec.Writer();
            for(int i=0;i<frames.Count;i++)
            {
                inferenceToken.ThrowIfCancellationRequested();
                progress?.Report($"AI segmentation {i+1}/{frames.Count}…");
                var prediction=predictions[i];
                if(dense)writer.Add(Time(indices[i]),DenseSubjectCodec.FromPrediction(prediction),
                    motion![i]);
                else contours.Add(Refine(SubjectIsolationService.ExtractContours(prediction,inferenceToken),prediction));
            }
            if(!dense)return Build(contours,indices.Select(Time).ToArray(),duration,inferenceToken);
            var mask=new ClipMask(Guid.NewGuid().ToString("N"),ClipMaskShape.DenseSubject,"AI soft matte",
                Feather:0,DenseMatte:writer.Finish());
            if(!ClipMask.IsValid(mask,duration))throw new InvalidOperationException("Invalid dense AI matte.");
            return mask;
        },lease.Token);
        lease.Token.ThrowIfCancellationRequested();
        if(MaskGeometry.FileRevision(path)!=revision)throw new InvalidOperationException("AI source changed during analysis.");
        if(cache is not null && result.DenseMatte is { } matte)
            await SubjectAnalysisCache.PublishAsync(cache,matte,()=>MaskGeometry.FileRevision(path)==revision,lease.Token);
        return result;
    }

    // Approximate local soft-edge width. This is not dense hair matting.
    internal static SubjectIsolationService.SubjectContour Refine(
        SubjectIsolationService.SubjectContour contour,float[] prediction)
    {
        var lo=prediction.Min();var range=prediction.Max()-lo;
        if(range<=1e-5f)return contour;
        var vertices=contour.Vertices.Select(v=>{
            var x=Math.Clamp((int)Math.Round(v.X*Side-.5),0,Side-1);
            var y=Math.Clamp((int)Math.Round(v.Y*Side-.5),0,Side-1);
            int uncertain=0,count=0;
            for(int dy=-3;dy<=3;dy++)
            for(int dx=-3;dx<=3;dx++)
            {
                var px=x+dx;var py=y+dy;
                if(px<0||px>=Side||py<0||py>=Side)continue;
                var p=(prediction[py*Side+px]-lo)/range;
                if(p>.15f&&p<.85f)uncertain++;
                count++;
            }
            return v with { EdgeFeather=.002+.02*uncertain/Math.Max(1,count) };
        }).ToArray();
        return new(vertices,contour.RingCounts);
    }

    internal static ClipMask Build(IReadOnlyList<SubjectIsolationService.SubjectContour> frames,
        IReadOnlyList<double> times,double duration,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(frames.Count<2 || frames.Count!=times.Count || frames.Count>ClipMask.MaxGeneratedPolygonKeys)
            throw new InvalidOperationException("Invalid AI roto sample bank.");
        var first=frames[0];var rings=Split(first);
        var counts=first.RingCounts.ToArray();
        while(counts.Sum()<ClipMask.MaxPolygonVertices)
        {
            var i=Enumerable.Range(0,rings.Length).MaxBy(j=>Perimeter(rings[j])/counts[j]);
            counts[i]++;
        }
        var previous=rings.Select((ring,i)=>Resample(ring,counts[i])).ToArray();
        CheckCoverage(rings,previous,token);
        var keys=new List<MaskPolygonKey>{new(times[0],previous.SelectMany(v=>v).ToArray(),true)};
        for(var f=1;f<frames.Count;f++)
        {
            token.ThrowIfCancellationRequested();
            var raw=Split(frames[f]);
            if(raw.Length!=previous.Length)
                throw new InvalidOperationException($"Subject topology changed at {times[f]:0.00}s. Split the shot or use manual roto.");
            var used=new HashSet<int>();
            var next=new MaskVertex[previous.Length][];
            for(var i=0;i<previous.Length;i++)
            {
                var prior=previous[i];
                var candidates=Enumerable.Range(0,raw.Length).Where(j=>!used.Contains(j) &&
                    Math.Sign(Area(raw[j]))==Math.Sign(Area(prior))).ToArray();
                if(candidates.Length==0)throw new InvalidOperationException("Subject ring orientation changed.");
                var chosen=candidates.MinBy(j=>RingCost(prior,raw[j]));
                if(RingCost(prior,raw[chosen])>.18)
                    throw new InvalidOperationException($"Subject correspondence lost at {times[f]:0.00}s.");
                used.Add(chosen);
                var sampled=Resample(raw[chosen],counts[i]);
                var shift=Enumerable.Range(0,sampled.Length).MinBy(k=>
                    Enumerable.Range(0,prior.Length).Sum(j=>Distance2(prior[j],sampled[(j+k)%sampled.Length])));
                next[i]=Enumerable.Range(0,prior.Length).Select(j=>sampled[(j+shift)%sampled.Length]).ToArray();
                var dx=next[i].Average(v=>v.X)-prior.Average(v=>v.X);
                var dy=next[i].Average(v=>v.Y)-prior.Average(v=>v.Y);
                for(var j=0;j<prior.Length;j++)
                {
                    var a=prior[j];var b=next[i][j];
                    var ex=b.X-a.X-dx;var ey=b.Y-a.Y-dy;
                    if(ex*ex+ey*ey<4.0/(Side*Side))
                        next[i][j]=b with { X=b.X-.35*ex,Y=b.Y-.35*ey,
                            EdgeFeather=.65*(b.EdgeFeather??.01)+.35*(a.EdgeFeather??.01) };
                }
            }
            CheckCoverage(raw,next,token);
            keys.Add(new(times[f],next.SelectMany(v=>v).ToArray(),true));
            previous=next;
        }
        var mask=ClipMask.CreatePolygon("AI roto") with {
            PolygonVertices=keys[0].Vertices,PolygonRingCounts=counts,PolygonKeys=keys.ToArray(),
            Application=MaskApplication.Clip,TrackingMode=MaskTrackingMode.Similarity };
        if(!ClipMask.IsValid(mask,duration))throw new InvalidOperationException("Invalid AI roto mask.");
        return mask;
    }

    private static MaskVertex[][] Split(SubjectIsolationService.SubjectContour contour)
    {
        var offset=0;
        return contour.RingCounts.Select(n=>{
            var ring=contour.Vertices.Skip(offset).Take(n).ToArray();offset+=n;return ring;
        }).ToArray();
    }
    private static double Distance2(MaskVertex a,MaskVertex b)=>
        (a.X-b.X)*(a.X-b.X)+(a.Y-b.Y)*(a.Y-b.Y);
    private static double Perimeter(MaskVertex[] ring)=>Enumerable.Range(0,ring.Length)
        .Sum(i=>Math.Sqrt(Distance2(ring[i],ring[(i+1)%ring.Length])));
    private static double Area(MaskVertex[] ring)=>Enumerable.Range(0,ring.Length)
        .Sum(i=>ring[i].X*ring[(i+1)%ring.Length].Y-ring[i].Y*ring[(i+1)%ring.Length].X)*.5;
    private static double RingCost(MaskVertex[] a,MaskVertex[] b)
    {
        var dx=a.Average(v=>v.X)-b.Average(v=>v.X);
        var dy=a.Average(v=>v.Y)-b.Average(v=>v.Y);
        return Math.Sqrt(dx*dx+dy*dy)+.04*Math.Abs(Math.Log(
            Math.Max(1e-6,Math.Abs(Area(a)))/Math.Max(1e-6,Math.Abs(Area(b)))));
    }
    private static MaskVertex[] Resample(MaskVertex[] ring,int count)
    {
        var perimeter=Perimeter(ring);
        if(perimeter<1e-6)throw new InvalidOperationException("Degenerate subject contour.");
        var result=new MaskVertex[count];
        int edge=0;double walked=0;
        for(var j=0;j<count;j++)
        {
            var distance=perimeter*j/count;
            double length;
            while(edge<ring.Length-1 && walked+(length=Math.Sqrt(Distance2(ring[edge],ring[(edge+1)%ring.Length])))<distance)
            {walked+=length;edge++;}
            var a=ring[edge];var b=ring[(edge+1)%ring.Length];
            length=Math.Sqrt(Distance2(a,b));
            var t=length<1e-9?0:Math.Clamp((distance-walked)/length,0,1);
            result[j]=new(a.X+(b.X-a.X)*t,a.Y+(b.Y-a.Y)*t,
                EdgeFeather:(a.EdgeFeather??.01)*(1-t)+(b.EdgeFeather??.01)*t);
        }
        return result;
    }

    private static void CheckCoverage(MaskVertex[][] raw,MaskVertex[][] fit,CancellationToken token)
    {
        static bool Contains(MaskVertex[][] rings,double x,double y)
        {
            bool inside=false;
            foreach(var ring in rings)
            for(var i=0;i<ring.Length;i++)
            {
                var a=ring[i];var b=ring[(i+1)%ring.Length];
                if((a.Y>y)!=(b.Y>y) && x<a.X+(y-a.Y)*(b.X-a.X)/(b.Y-a.Y))inside=!inside;
            }
            return inside;
        }
        int area=0,error=0;
        for(int y=0;y<64;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<64;x++)
            {
                var a=Contains(raw,(x+.5)/64,(y+.5)/64);
                var b=Contains(fit,(x+.5)/64,(y+.5)/64);
                if(a)area++;
                if(a!=b)error++;
            }
        }
        if(error>Math.Max(8,area*.15))
            throw new InvalidOperationException("AI contour exceeds the stable editable shape budget.");
    }
}
