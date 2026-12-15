using System.Diagnostics;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Local, deterministic translation, similarity and planar perspective tracking. FFmpeg decodes
/// grayscale frames; a bounded SAD search follows textured detail inside the
/// selected mask. No external cloud services or native CV libraries required.
/// This is intentionally a short, cancellable pass; long shots can be tracked
/// in successive passes from the playhead.
/// </summary>
internal static class MaskMotionTracker
{
    internal const int FrameWidth = 512;
    internal const int FrameHeight = 288;
    public const double MaxPassSeconds = 20;
    internal const int MaxAnalysisFrames = 512;

    // A bounded 512 x 288 frame bank plus two downsampled levels occupies
    // under 100 MiB even at 60 fps. Long shots can continue from the last key.
    internal sealed record TrackingWindow(long FirstFrame,int Stride,int Count,SequenceFrameRate Rate)
    {
        public double TimeAt(int i)=>(FirstFrame+(long)i*Stride)*Rate.Denominator/(double)Rate.Numerator;
        public double Start=>TimeAt(0);
    }

    internal static TrackingWindow Window(double duration,double playhead,bool backwards,
        SequenceFrameRate rate,MaskTrackingSampling sampling)
    {
        if(!rate.IsValid || !double.IsFinite(duration) || duration<=0 || !double.IsFinite(playhead))
            throw new ArgumentException("Invalid tracking timeline clock.");
        var last=Math.Max(0L,(long)Math.Ceiling(duration*rate.Value-1e-7)-1);
        var anchor=Math.Clamp((long)Math.Round(Math.Clamp(playhead,0,duration)*rate.Value),0,last);
        var stride=sampling==MaskTrackingSampling.EveryFrame?1:Math.Max(1,(int)Math.Round(rate.Value/8));
        var limit=Math.Min(MaxAnalysisFrames-1,(int)Math.Floor(MaxPassSeconds*rate.Value/stride));
        var intervals=(int)Math.Min(limit,backwards?anchor/stride:(last-anchor)/stride);
        return new TrackingWindow(backwards?anchor-(long)intervals*stride:anchor,stride,intervals+1,rate);
    }

    internal sealed class FramePyramid
    {
        internal readonly byte[][] Levels;
        internal FramePyramid(byte[] full)
        {
            if(full.Length!=FrameWidth*FrameHeight)throw new ArgumentException("Invalid tracking raster.");
            Levels=new byte[3][];
            Levels[2]=full;
            for(var level=1;level>=0;level--)
            {
                var width=FrameWidth>>(2-level);var height=FrameHeight>>(2-level);
                var source=Levels[level+1];var target=new byte[width*height];
                for(var y=0;y<height;y++)
                for(var x=0;x<width;x++)
                {
                    var i=(2*y)*(2*width)+2*x;
                    target[y*width+x]=(byte)((source[i]+source[i+1]+source[i+2*width]+source[i+2*width+1]+2)/4);
                }
                Levels[level]=target;
            }
        }
    }

    public static Task<TrackingResult<MaskTrackPoint>> TrackAsync(
        string path,double sourceIn,double duration,double playhead,
        ClipMask mask,bool backwards,CancellationToken cancellationToken,
        SequenceFrameRate? frameRate=null) =>
        TrackCoreAsync(path,sourceIn,duration,playhead,backwards,cancellationToken,
            frameRate??SequenceFrameRate.Fps30,mask.TrackingSampling,
            (frames,window,anchorTime,token)=>Analyze(frames,window,anchorTime,
                mask.CenterAt(anchorTime),backwards,token));

    public static Task<TrackingResult<MaskPolygonKey>> TrackContourAsync(
        string path,double sourceIn,double duration,double playhead,
        ClipMask mask,bool backwards,CancellationToken cancellationToken,double rasterAspect=16.0/9,
        SequenceFrameRate? frameRate=null) =>
        TrackCoreAsync(path,sourceIn,duration,playhead,backwards,cancellationToken,
            frameRate??SequenceFrameRate.Fps30,mask.TrackingSampling,
            (frames,window,anchorTime,token)=>AnalyzeContour(frames,window,anchorTime,mask,backwards,token,rasterAspect));

    private static async Task<T> TrackCoreAsync<T>(
        string path,double sourceIn,double duration,double playhead,
        bool backwards,CancellationToken cancellationToken,SequenceFrameRate rate,MaskTrackingSampling sampling,
        Func<IReadOnlyList<FramePyramid>,TrackingWindow,double,CancellationToken,T> analyze)
    {
        if(!File.Exists(path))throw new FileNotFoundException("Tracking source is missing.",path);
        if(!double.IsFinite(sourceIn)||sourceIn<0)throw new ArgumentException("Invalid source timing.");
        var window=Window(duration,playhead,backwards,rate,sampling);
        if(window.Count<2)throw new InvalidOperationException("Move the playhead further inside the clip.");
        // Use the same timestamp lattice as stable timeline preview/export.
        // Seek before the window, keep the original clip-local phase, then
        // sample CFR frames at the exact sequence rate (including NTSC).
        var seek=Math.Max(0,Math.Floor(sourceIn+window.Start)-1);
        var origin=sourceIn;
        var filter=$"trim=start={F(Math.Max(0,origin-seek))},settb=AVTB,"+
            $"setpts=PTS+round(({F(seek-origin)})/TB),fps={rate.Ffmpeg}:start_time={F(window.Start)}";
        if(window.Stride>1)filter+=$",select=not(mod(n\\,{window.Stride}))";
        filter+=$",scale={FrameWidth}:{FrameHeight}:flags=area,format=gray";
        var info=new ProcessStartInfo {
            FileName=FfmpegMediaService.FindTool("ffmpeg"),UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true };
        foreach(var arg in new[]{"-hide_banner","-loglevel","error","-nostdin","-ss",F(seek),"-i",path,
            "-an","-sn","-dn","-vf",filter,"-fps_mode","passthrough",
            "-frames:v",window.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-f","rawvideo","-pix_fmt","gray","pipe:1"})info.ArgumentList.Add(arg);
        await using var child=await ChildProcess.StartScheduledAsync(info,"FFmpeg for multiresolution tracking",
            cancellationToken,GlobalResourceManager.Priority.Normal,cpu:2,executionLimit:TimeSpan.FromMinutes(5));
        cancellationToken=child.ExecutionToken;
        var process=child.Process;
        var frames=new List<FramePyramid>(window.Count);
        for(var i=0;i<window.Count;i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frame=new byte[FrameWidth*FrameHeight];
            var read=0;
            while(read<frame.Length)
            {
                var count=await process.StandardOutput.BaseStream.ReadAsync(frame.AsMemory(read),cancellationToken);
                if(count==0)break;
                read+=count;
            }
            if(read<frame.Length)break;
            frames.Add(new FramePyramid(frame));
        }
        await child.WaitForSuccessAsync("FFmpeg tracking decode failed",cancellationToken);
        if(frames.Count<2 || (backwards && frames.Count!=window.Count))
            throw new InvalidOperationException("Tracking source ended before the requested anchor frame.");
        var anchorTime=window.TimeAt(backwards?window.Count-1:0);
        return await Task.Run(()=>analyze(frames,window,anchorTime,cancellationToken),cancellationToken);
    }

    internal enum TrackingState { Reliable, LowConfidence, Offscreen, Lost, Reacquired }
    internal sealed record TrackingSample(double Time,double Confidence,int Visible,int Inliers,
        TrackingState State);
    internal sealed record TrackingReport(IReadOnlyList<TrackingSample> Samples,
        double RequestedStart,double RequestedEnd,string StopReason,double SampleSpacing,int RequestedSamples)
    {
        public int MeasuredCount=>Samples.Count(s=>s.State!=TrackingState.Lost);
        public int LostCount=>Math.Max(0,RequestedSamples-MeasuredCount);
        public double MeanConfidence=>RequestedSamples<=0?0:Samples.Sum(s=>s.Confidence)/RequestedSamples;
        public TrackingSample? At(double time)
        {
            if(Samples.Count==0 || time<RequestedStart-1e-6 || time>RequestedEnd+1e-6)return null;
            // Unexamined tail is lost, not a held high-confidence sample.
            var min=Samples.Min(s=>s.Time);var max=Samples.Max(s=>s.Time);
            if(time<min-SampleSpacing*.5 || time>max+SampleSpacing*.5)
                return new(time,0,0,0,TrackingState.Lost);
            return Samples.MinBy(s=>Math.Abs(s.Time-time));
        }
    }
    internal sealed record TrackingResult<T>(T[] Keys,TrackingReport Report);
    private sealed class Feature(double x,double y,int index,double? observedX=null,double? observedY=null)
    {
        internal readonly double X=x,Y=y;
        internal double LastX=observedX??x,LastY=observedY??y;
        internal int LastIndex=index;
    }

    internal static bool IsVisibleFeature(double x,double y) =>
        x>=32d/FrameWidth && x<=(FrameWidth-33d)/FrameWidth &&
        y>=24d/FrameHeight && y<=(FrameHeight-25d)/FrameHeight;

    private static bool MatchFeature(IReadOnlyList<FramePyramid> frames,Feature feature,
        int next,(double X,double Y) predicted,CancellationToken token,out (double X,double Y) point,
        NativeOpticalFlowTracker? gpu=null)
    {
        point=default;
        var x=feature.LastX*FrameWidth;var y=feature.LastY*FrameHeight;
        var seed=gpu?.Seed(frames[feature.LastIndex].Levels[2],frames[next].Levels[2],x,y);
        token.ThrowIfCancellationRequested();
        bool Verify((double X,double Y) candidate,out (double X,double Y) result)
        {
            result=default;
            if(!IsVisibleFeature(candidate.X/FrameWidth,candidate.Y/FrameHeight) ||
                !TryMatch(frames[feature.LastIndex],frames[next],x,y,token,out var forward,candidate) ||
                !IsVisibleFeature(forward.X/FrameWidth,forward.Y/FrameHeight) ||
                !TryMatch(frames[next],frames[feature.LastIndex],forward.X,forward.Y,token,
                    out var reverse,(x,y)) ||
                Math.Abs(reverse.X-x)>3 || Math.Abs(reverse.Y-y)>3)return false;
            result=(forward.X/FrameWidth,forward.Y/FrameHeight);
            return true;
        }
        return (seed is {} hint && Verify(hint,out point)) ||
            Verify((predicted.X*FrameWidth,predicted.Y*FrameHeight),out point);
    }

    internal static bool TryTransformContour(IReadOnlyList<MaskVertex> original,
        PlanarHomography homography,double ratio,double dx,double dy,out MaskVertex[] vertices)
    {
        vertices=Array.Empty<MaskVertex>();
        if(!double.IsFinite(ratio) || ratio<=0)return false;
        // The entire cubic control hull must stay on the same side of the
        // projective horizon; checking anchors alone misses tangent poles.
        foreach(var v in original)
            if(new[]{(v.X,v.Y),(v.X+v.InX,v.Y+v.InY),(v.X+v.OutX,v.Y+v.OutY)}
                .Any(p=>homography.Denominator(p.Item1*ratio,p.Item2)<.08))return false;
        var result=original.Select(v=>{
            var p=homography.Map(v.X*ratio,v.Y);
            var a=homography.MapVector(v.X*ratio,v.Y,v.InX*ratio,v.InY);
            var b=homography.MapVector(v.X*ratio,v.Y,v.OutX*ratio,v.OutY);
            return v with {X=p.X/ratio-dx,Y=p.Y-dy,InX=a.X/ratio,InY=a.Y,
                OutX=b.X/ratio,OutY=b.Y};
        }).ToArray();
        if(result.Any(v=>!ClipMask.IsContourCoordinate(v.X)||!ClipMask.IsContourCoordinate(v.Y)||
            !double.IsFinite(v.InX+v.InY+v.OutX+v.OutY) ||
            Math.Abs(v.InX)>1 || Math.Abs(v.InY)>1 || Math.Abs(v.OutX)>1 || Math.Abs(v.OutY)>1))
            return false;
        vertices=result;return true;
    }

    internal static TrackingResult<MaskPolygonKey> AnalyzeContour(IReadOnlyList<FramePyramid> frames,
        TrackingWindow window,double playhead,ClipMask mask,bool backwards,CancellationToken token,double rasterAspect)
    {
        var plan=mask.TessellationPlan();
        var outline=mask.OutlineAt(playhead,plan);
        var nextIndices=mask.OutlineNextIndices(plan);
        if(outline.Count<3)throw new InvalidOperationException("Draw a polygon first.");
        // Sample the visible intersection of the contour, not its entire
        // off-image bounding box. This permits restarting a partial track.
        var left=Math.Max(.07,outline.Min(v=>v.X));var right=Math.Min(.93,outline.Max(v=>v.X));
        var top=Math.Max(.09,outline.Min(v=>v.Y));var bottom=Math.Min(.91,outline.Max(v=>v.Y));
        bool Inside(double x,double y)
        {
            var inside=false;
            for(var i=0;i<outline.Count;i++)
            {
                var a=outline[i];var b=outline[nextIndices[i]];
                if((a.Y>y)!=(b.Y>y) && x<a.X+(y-a.Y)*(b.X-a.X)/(b.Y-a.Y))inside=!inside;
            }
            return inside;
        }
        var planar=mask.TrackingMode==MaskTrackingMode.PlanarPerspective;
        var minimum=planar?4:2;
        var grid=planar?new[]{.1,.36,.64,.9}:new[]{.15,.5,.85};
        var index=backwards?frames.Count-1:0;var step=backwards?-1:1;
        var features=new List<Feature>();
        if(left<right && top<bottom)
        foreach(var fy in grid)
        foreach(var fx in grid)
        {
            token.ThrowIfCancellationRequested();
            var x=left+(right-left)*fx;var y=top+(bottom-top)*fy;
            if(!IsVisibleFeature(x,y)||!Inside(x,y)||
                features.Any(a=>Math.Pow((x-a.X)*FrameWidth,2)+Math.Pow((y-a.Y)*FrameHeight,2)<576))continue;
            // Verify local texture at the anchor, without advancing the
            // track. An untextured patch must not count as a feature.
            if(TryMatch(frames[index],frames[index],x*FrameWidth,y*FrameHeight,token,out _))
                features.Add(new Feature(x,y,index));
        }
        var result=new List<MaskPolygonKey>();
        var samples=new List<TrackingSample>();
        string reason="";
        TrackingResult<MaskPolygonKey> Finish() => new(result.OrderBy(k=>k.Time).ToArray(),
            new TrackingReport(samples.OrderBy(s=>s.Time).ToArray(),window.Start,
                window.TimeAt(window.Count-1),reason,window.TimeAt(1)-window.Start,window.Count));
        if(features.Count<minimum)
        {
            reason=$"Need {minimum} well-separated visible textured features.";
            samples.Add(new(playhead,0,features.Count,0,TrackingState.Lost));
            return Finish();
        }
        var original=mask.VerticesAt(playhead);
        result.Add(new(playhead,mask.UntrackedVerticesAt(playhead).ToArray()));
        samples.Add(new(playhead,1,features.Count,features.Count,TrackingState.Reliable));
        var ratio=rasterAspect;
        var last=new PlanarHomography(1,0,0,0,1,0,0,0);
        var previous=last;var lastIndex=index;var previousIndex=index;
        var gaps=0;
        // Reacquisition is bounded to three samples / 0.35 seconds.
        // Missing frames never become generated measured keys.
        var maxGap=Math.Max(1,Math.Min(3,(int)Math.Floor(.35*window.Rate.Value/window.Stride)));
        using var gpu=NativeOpticalFlowTracker.TryOpen();
        for(var next=index+step;next>=0 && next<frames.Count;next+=step)
        {
            token.ThrowIfCancellationRequested();
            var time=window.TimeAt(next);
            var found=new List<(Feature Feature,double X,double Y,double U,double V)>();
            var visible=0;
            foreach(var feature in features)
            {
                var p=last.Map(feature.X*ratio,feature.Y);
                var q=previous.Map(feature.X*ratio,feature.Y);
                var delta=lastIndex==previousIndex?0:(next-lastIndex)/(double)(lastIndex-previousIndex);
                // Use the previous reliable transform as a short-term
                // velocity predictor, not as evidence for a new fit.
                var predicted=(X:(p.X+(p.X-q.X)*delta)/ratio,Y:p.Y+(p.Y-q.Y)*delta);
                if(gpu is null && !IsVisibleFeature(predicted.X,predicted.Y))continue;
                visible++;
                if(MatchFeature(frames,feature,next,predicted,token,out var point,gpu))
                    found.Add((feature,feature.X*ratio,feature.Y,point.X*ratio,point.Y));
            }
            var matches=found.Select(p=>(p.X,p.Y,p.U,p.V)).ToArray();
            PlanarHomography fit=default;
            int[] inliers=Array.Empty<int>();
            bool accepted;
            if(planar)accepted=PlanarHomography.TryFit(matches,token,out fit,out inliers);
            else
            {
                accepted=TryFitSimilarity(matches,token,out var similarity,out inliers);
                if(accepted)fit=new(similarity.A,-similarity.B,similarity.Tx,
                    similarity.B,similarity.A,similarity.Ty,0,0);
            }
            var centre=mask.CenterAt(time);
            var dx=centre.X-mask.CenterX;var dy=centre.Y-mask.CenterY;
            // Do not accept a minimal accidental fit among mostly failed
            // visible features. Off-image features are excluded from this denominator.
            if(!accepted || inliers.Length<Math.Max(minimum,(int)Math.Ceiling(visible*.4)) ||
                !TryTransformContour(original,fit,ratio,dx,dy,out var vertices))
            {
                gaps++;
                samples.Add(new(time,0,visible,0,TrackingState.Lost));
                if(gaps>=maxGap)
                {
                    reason=visible<minimum?"Too few visible features; surface left the frame.":
                        "Consensus lost or projective contour became unstable.";
                    break;
                }
                continue;
            }
            // Only consensus-approved features may advance their template.
            foreach(var i in inliers)
            {
                var match=found[i];var feature=match.Feature;
                feature.LastX=match.U/ratio;feature.LastY=match.V;feature.LastIndex=next;
            }
            var rms=Math.Sqrt(inliers.Average(i=>PlanarHomography.Error(fit,matches[i])));
            var quality=Math.Clamp((double)inliers.Length/Math.Max(minimum,visible)*
                (1-.5*Math.Min(1,rms/PlanarHomography.InlierError))*
                (inliers.Length==minimum?.8:1),0,1);
            var offscreen=vertices.Any(v=>v.X+dx<0 || v.X+dx>1 || v.Y+dy<0 || v.Y+dy>1);
            var state=gaps>0?TrackingState.Reacquired:quality<.7?TrackingState.LowConfidence:
                offscreen?TrackingState.Offscreen:TrackingState.Reliable;
            samples.Add(new(time,quality,visible,inliers.Length,state));
            result.Add(new(time,vertices,Generated:true));
            previous=last;previousIndex=lastIndex;last=fit;lastIndex=next;gaps=0;
            // Re-seed newly visible parts of the same plane after a strong
            // fit. Back-project new templates into the original coordinate
            // system, so subsequent poses still use one consistent frame of
            // reference. Keep old off-screen templates until their slots
            // are needed; never replace a feature accepted in this frame.
            if(quality>=.75 && inliers.Length>=minimum)
            {
                var projected=outline.Select(v=>{
                    var q=fit.Map(v.X*ratio,v.Y);return (X:q.X/ratio,Y:q.Y);
                }).ToArray();
                var l=Math.Max(.07,projected.Min(v=>v.X));var r=Math.Min(.93,projected.Max(v=>v.X));
                var t=Math.Max(.09,projected.Min(v=>v.Y));var b=Math.Min(.91,projected.Max(v=>v.Y));
                if(l<r && t<b)
                foreach(var fy in grid)
                foreach(var fx in grid)
                {
                    token.ThrowIfCancellationRequested();
                    var x=l+(r-l)*fx;var y=t+(b-t)*fy;
                    if(!IsVisibleFeature(x,y) ||
                        !fit.TryInversePoint(x*ratio,y,out var source) ||
                        !Inside(source.X/ratio,source.Y) ||
                        features.Any(a=>Math.Pow((source.X/ratio-a.X)*FrameWidth,2)+
                            Math.Pow((source.Y-a.Y)*FrameHeight,2)<576))continue;
                    if(features.Any(a=>a.LastIndex==next &&
                        Math.Pow((x-a.LastX)*FrameWidth,2)+Math.Pow((y-a.LastY)*FrameHeight,2)<576))continue;
                    var stale=features.Where(a=>Math.Abs(next-a.LastIndex)>maxGap+1)
                        .OrderByDescending(a=>Math.Abs(next-a.LastIndex)).FirstOrDefault();
                    if(features.Count>=16 && stale is null)continue;
                    if(!TryMatch(frames[next],frames[next],x*FrameWidth,y*FrameHeight,token,out _))continue;
                    if(features.Count>=16)features.Remove(stale!);
                    features.Add(new Feature(source.X/ratio,source.Y,next,x,y));
                }
            }
        }
        if(string.IsNullOrEmpty(reason))
            reason=frames.Count<window.Count?"Source ended before the requested window.":"Requested pass completed.";
        return Finish();
    }

    internal static bool TryFitSimilarity(
        IReadOnlyList<(double X,double Y,double U,double V)> matches,
        out (double A,double B,double Tx,double Ty) fit) =>
        TryFitSimilarity(matches,CancellationToken.None,out fit,out _);

    internal static bool TryFitSimilarity(
        IReadOnlyList<(double X,double Y,double U,double V)> matches,CancellationToken token,
        out (double A,double B,double Tx,double Ty) fit,out int[] inliers)
    {
        fit=default;inliers=Array.Empty<int>();
        if(matches.Count is <2 or >16 || matches.Any(p=>!double.IsFinite(p.X+p.Y+p.U+p.V)))return false;
        const double tolerance=.018;
        static bool Solve(IReadOnlyList<(double X,double Y,double U,double V)> points,
            out (double A,double B,double Tx,double Ty) result)
        {
            result=default;
            var x=points.Average(p=>p.X);var y=points.Average(p=>p.Y);
            var u=points.Average(p=>p.U);var v=points.Average(p=>p.V);
            var denom=points.Sum(p=>(p.X-x)*(p.X-x)+(p.Y-y)*(p.Y-y));
            if(denom<1e-6)return false;
            var a=points.Sum(p=>(p.X-x)*(p.U-u)+(p.Y-y)*(p.V-v))/denom;
            var b=points.Sum(p=>(p.X-x)*(p.V-v)-(p.Y-y)*(p.U-u))/denom;
            var scale=Math.Sqrt(a*a+b*b);
            if(!double.IsFinite(scale)||scale<.25||scale>4)return false;
            result=(a,b,u-a*x+b*y,v-b*x-a*y);return true;
        }
        double Error((double A,double B,double Tx,double Ty) model,int i)
        {
            var p=matches[i];
            var x=model.A*p.X-model.B*p.Y+model.Tx-p.U;
            var y=model.B*p.X+model.A*p.Y+model.Ty-p.V;
            return x*x+y*y;
        }
        int[] best=Array.Empty<int>();var error=double.PositiveInfinity;
        void Score((double A,double B,double Tx,double Ty) candidate)
        {
            var ids=Enumerable.Range(0,matches.Count).Where(i=>Error(candidate,i)<=tolerance*tolerance).ToArray();
            var sum=ids.Sum(i=>Error(candidate,i));
            if(ids.Length>best.Length || (ids.Length==best.Length && sum<error)){best=ids;error=sum;}
        }
        if(Solve(matches,out var all))Score(all);
        if(best.Length<matches.Count)
        for(var i=0;i<matches.Count-1;i++)
        for(var j=i+1;j<matches.Count;j++)
        {
            token.ThrowIfCancellationRequested();
            if(Solve(new[]{matches[i],matches[j]},out var hypothesis))Score(hypothesis);
        }
        var minimum=Math.Max(2,(int)Math.Ceiling(matches.Count*.6));
        if(best.Length<minimum)return false;
        for(var pass=0;pass<3;pass++)
        {
            if(!Solve(best.Select(i=>matches[i]).ToArray(),out var refined))return false;
            var ids=Enumerable.Range(0,matches.Count).Where(i=>Error(refined,i)<=tolerance*tolerance).ToArray();
            if(ids.Length<minimum)return false;
            if(ids.SequenceEqual(best)){fit=refined;inliers=ids;return true;}
            best=ids;
        }
        return false;
    }

    // Coarse search covers large displacements, then progressively smaller
    // windows refine the same feature at half and full resolution.
    internal static bool TryMatch(FramePyramid previous,FramePyramid next,double x,double y,
        CancellationToken token,out (double X,double Y) match,
        (double X,double Y)? prediction=null)
    {
        match=default;
        int bestX=0,bestY=0;
        var predicted=false;
        for(var level=0;level<3;level++)
        {
            token.ThrowIfCancellationRequested();
            var scale=1<<(2-level);
            var width=FrameWidth/scale;var height=FrameHeight/scale;
            var radiusX=level==0?7:level==1?11:22;
            var radiusY=level==0?5:level==1?8:16;
            var step=level==2?3:2;
            var source=previous.Levels[level];var target=next.Levels[level];
            var originX=(int)Math.Round(x/scale);var originY=(int)Math.Round(y/scale);
            bool Inside(int px,int py)=>px>=radiusX && py>=radiusY &&
                px<width-radiusX && py<height-radiusY;
            if(!Inside(originX,originY))
            {
                if(level<2 && !predicted)continue;
                return false;
            }
            if(!predicted)
            {
                var min=255;var max=0;
                for(var sy=-radiusY;sy<=radiusY;sy+=step)
                for(var sx=-radiusX;sx<=radiusX;sx+=step)
                {
                    var v=source[(originY+sy)*width+originX+sx];
                    min=Math.Min(min,v);max=Math.Max(max,v);
                }
                if(max-min<12)
                {
                    // Fine texture may disappear entirely at a coarse level.
                    if(level<2)continue;
                    return false;
                }
            }
            int Difference(int px,int py)
            {
                if(!Inside(px,py))return int.MaxValue;
                var sum=0;
                for(var sy=-radiusY;sy<=radiusY;sy+=step)
                for(var sx=-radiusX;sx<=radiusX;sx+=step)
                    sum+=Math.Abs(source[(originY+sy)*width+originX+sx]-
                        target[(py+sy)*width+px+sx]);
                return sum;
            }
            var predictedX=predicted?bestX*2:prediction.HasValue?(int)Math.Round(prediction.Value.X/scale):originX;
            var predictedY=predicted?bestY*2:prediction.HasValue?(int)Math.Round(prediction.Value.Y/scale):originY;
            var search=predicted?3:12;
            var best=int.MaxValue;var bestDistance=int.MaxValue;
            for(var dy=-search;dy<=search;dy++)
            for(var dx=-search;dx<=search;dx++)
            {
                var nx=predictedX+dx;var ny=predictedY+dy;
                var cost=Difference(nx,ny);var distance=dx*dx+dy*dy;
                if(cost==int.MaxValue || cost>best || (cost==best && distance>=bestDistance))continue;
                best=cost;bestDistance=distance;bestX=nx;bestY=ny;
            }
            var samples=(2*radiusX/step+1)*(2*radiusY/step+1);
            if(best==int.MaxValue || best/(double)samples>43)
            {
                if(level<2 && !predicted)continue;
                return false;
            }
            predicted=true;
            if(level==2)
            {
                match=(x+bestX-originX+SubPixel(Difference(bestX-1,bestY),best,Difference(bestX+1,bestY)),
                    y+bestY-originY+SubPixel(Difference(bestX,bestY-1),best,Difference(bestX,bestY+1)));
            }
        }
        return predicted;
    }

    private static TrackingResult<MaskTrackPoint> Analyze(IReadOnlyList<FramePyramid> frames,
        TrackingWindow window,double playhead,(double X,double Y) anchor,
        bool backwards,CancellationToken token)
    {
        double x=Math.Clamp(anchor.X*FrameWidth,32,FrameWidth-33);
        double y=Math.Clamp(anchor.Y*FrameHeight,24,FrameHeight-25);
        var startX=x;var startY=y;
        var points=new List<MaskTrackPoint>{new(playhead,anchor.X,anchor.Y)};
        var samples=new List<TrackingSample>{new(playhead,1,1,1,TrackingState.Reliable)};
        var reason="Requested pass completed.";
        var index=backwards?frames.Count-1:0;var delta=backwards?-1:1;
        using var gpu=NativeOpticalFlowTracker.TryOpen();
        while(index+delta>=0&&index+delta<frames.Count)
        {
            token.ThrowIfCancellationRequested();
            var next=index+delta;
            var seed=gpu?.Seed(frames[index].Levels[2],frames[next].Levels[2],x,y);
            token.ThrowIfCancellationRequested();
            bool Match((double X,double Y)? prediction, out (double X,double Y) forward,
                out (double X,double Y) reverse)
            {
                reverse=default;
                return TryMatch(frames[index],frames[next],x,y,token,out forward,prediction) &&
                    TryMatch(frames[next],frames[index],forward.X,forward.Y,token,out reverse) &&
                    Math.Abs(reverse.X-x)<=3 && Math.Abs(reverse.Y-y)<=3;
            }
            if(!Match(seed,out var forward,out var reverse) &&
                (seed is null || !Match(null,out forward,out reverse)))
            {
                reason="Translation feature lost.";
                samples.Add(new(window.TimeAt(next),0,1,0,TrackingState.Lost));break;
            }
            var confidence=Math.Clamp(1-Math.Sqrt(Math.Pow(reverse.X-x,2)+Math.Pow(reverse.Y-y,2))/6,0,1);
            x=forward.X;y=forward.Y;index=next;
            var nx=anchor.X+(x-startX)/FrameWidth;
            var ny=anchor.Y+(y-startY)/FrameHeight;
            if(nx<0||nx>1||ny<0||ny>1)
            {
                reason="Translation centre left the frame.";
                samples.Add(new(window.TimeAt(index),0,0,0,TrackingState.Lost));break;
            }
            samples.Add(new(window.TimeAt(index),confidence,1,1,
                confidence<.7?TrackingState.LowConfidence:TrackingState.Reliable));
            points.Add(new MaskTrackPoint(window.TimeAt(index),nx,ny));
        }
        if(reason=="Requested pass completed." && frames.Count<window.Count)
            reason="Source ended before the requested window.";
        return new(points.OrderBy(p=>p.Time).ToArray(),new TrackingReport(
            samples.OrderBy(s=>s.Time).ToArray(),window.Start,window.TimeAt(window.Count-1),reason,
            window.TimeAt(1)-window.Start,window.Count));
    }

    /// <summary>
    /// Equiangular line fit of the SAD minimum and its two neighbours; the
    /// standard sub-pixel estimator for absolute-difference costs.
    /// </summary>
    private static double SubPixel(int before, double centre, int after)
    {
        if (before == int.MaxValue || after == int.MaxValue) return 0;
        var rise = Math.Max(before, after) - centre;
        return rise <= 0 ? 0 : Math.Clamp((before - after) / (2 * rise), -.5, .5);
    }

    /// <summary>Bound the complexity of serialized tracks and FFmpeg expressions.</summary>
    public static MaskTrackPoint[] Simplify(IEnumerable<MaskTrackPoint> input, int limit)
    {
        var points = input.OrderBy(p => p.Time)
            .GroupBy(p => Math.Round(p.Time, 5))
            .Select(g => g.Last()).ToArray();
        if (points.Length <= 2) return points;
        var keep = new bool[points.Length];
        keep[0] = keep[^1] = true;
        void Reduce(int first, int last, double tolerance)
        {
            var a = points[first];
            var b = points[last];
            var maxError = tolerance;
            var best = -1;
            for (var i = first + 1; i < last; i++)
            {
                var fraction = (points[i].Time - a.Time) /
                    Math.Max(1e-9, b.Time - a.Time);
                var dx = points[i].X - (a.X + (b.X - a.X) * fraction);
                var dy = points[i].Y - (a.Y + (b.Y - a.Y) * fraction);
                var error = Math.Sqrt(dx * dx + dy * dy);
                if (error <= maxError) continue;
                maxError = error;
                best = i;
            }
            if (best < 0) return;
            keep[best] = true;
            Reduce(first, best, tolerance);
            Reduce(best, last, tolerance);
        }
        var errorLimit = .002;
        do
        {
            Array.Fill(keep, false);
            keep[0] = keep[^1] = true;
            Reduce(0, points.Length - 1, errorLimit);
            errorLimit *= 1.5;
        } while (keep.Count(value => value) > limit);
        return points.Where((p, i) => keep[i]).ToArray();
    }

    private static string F(double seconds) =>
        seconds.ToString("0.###############", System.Globalization.CultureInfo.InvariantCulture);
}
