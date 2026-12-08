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

    public static Task<MaskTrackPoint[]> TrackAsync(
        string path,double sourceIn,double duration,double playhead,
        ClipMask mask,bool backwards,CancellationToken cancellationToken,
        SequenceFrameRate? frameRate=null) =>
        TrackCoreAsync(path,sourceIn,duration,playhead,backwards,cancellationToken,
            frameRate??SequenceFrameRate.Fps30,mask.TrackingSampling,
            (frames,window,anchorTime,token)=>Analyze(frames,window,anchorTime,
                mask.CenterAt(anchorTime),backwards,token));

    public static Task<MaskPolygonKey[]> TrackContourAsync(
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

    private static MaskPolygonKey[] AnalyzeContour(IReadOnlyList<FramePyramid> frames,
        TrackingWindow window,double playhead,ClipMask mask,bool backwards,CancellationToken token,double rasterAspect)
    {
        var outline = mask.OutlineAt(playhead);
        if (outline.Count < 3) throw new InvalidOperationException("Draw a polygon first.");
        var left = outline.Min(v=>v.X); var right = outline.Max(v=>v.X);
        var top = outline.Min(v=>v.Y); var bottom = outline.Max(v=>v.Y);
        bool Inside(double x,double y)
        {
            var inside=false;
            for(var i=0;i<outline.Count;i++)
            {
                var a=outline[i]; var b=outline[(i+1)%outline.Count];
                if ((a.Y>y)!=(b.Y>y) && x<a.X+(y-a.Y)*(b.X-a.X)/(b.Y-a.Y))
                    inside=!inside;
            }
            return inside;
        }
        var planar = mask.TrackingMode == MaskTrackingMode.PlanarPerspective;
        var grid = planar ? new[] {.15,.38,.62,.85} : new[] {.2,.5,.8};
        var trajectories = new List<MaskTrackPoint[]>();
        var anchors = new List<(double X,double Y)>();
        foreach (var fy in grid)
        foreach (var fx in grid)
        {
            token.ThrowIfCancellationRequested();
            var x=left+(right-left)*fx; var y=top+(bottom-top)*fy;
            if (x<.07 || x>.93 || y<.09 || y>.91 || !Inside(x,y)) continue;
            if (anchors.Any(a=>Math.Pow((x-a.X)*FrameWidth,2)+
                Math.Pow((y-a.Y)*FrameHeight,2)<576)) continue;
            try
            {
                trajectories.Add(Analyze(frames,window,playhead,(x,y),backwards,token));
                anchors.Add((x,y));
            }
            catch (InvalidOperationException) { /* Insufficient texture at this anchor. */ }
        }
        var minimum = planar ? 4 : 2;
        if (trajectories.Count < minimum)
            throw new InvalidOperationException(planar
                ? "Planar tracking needs at least four well-separated textured regions on the same surface."
                : "Rotation/scale tracking needs at least two textured regions.");
        var original = mask.VerticesAt(playhead);
        var result = new List<MaskPolygonKey> {
            new(playhead,mask.UntrackedVerticesAt(playhead).ToArray()) };
        var times=trajectories.SelectMany(p=>p.Select(k=>k.Time))
            .Where(t=>Math.Abs(t-playhead)>.0005).Distinct().OrderBy(t=>Math.Abs(t-playhead));
        // Coordinates are source-normalized; fit rotation and scale in
        // fitted-raster pixel geometry rather than the stretched analysis grid.
        var ratio = rasterAspect;
        foreach(var time in times)
        {
            token.ThrowIfCancellationRequested();
            var matches=trajectories.Where(p=>time>=p[0].Time && time<=p[^1].Time)
                .Select(p=>
                {
                    var start=backwards?p[^1]:p[0];
                    var end=At(p,time);
                    return (X:start.X*ratio,Y:start.Y,U:end.X*ratio,V:end.Y);
                }).ToArray();
            PlanarHomography homography;
            if (planar)
            {
                if(!PlanarHomography.TryFit(matches,token,out homography)) break;
            }
            else
            {
                if(!TryFitSimilarity(matches,out var fit)) break;
                homography = new PlanarHomography(fit.A,-fit.B,fit.Tx,
                    fit.B,fit.A,fit.Ty,0,0);
            }
            // A projective pole must not cross the selected plane. Reject a
            // horizon crossing or a collapsed contour rather than distorting it.
            if (outline.Any(v=>homography.Denominator(v.X*ratio,v.Y)<.08)) break;
            (double X,double Y) Map(double x,double y)
            {
                var mapped=homography.Map(x*ratio,y);
                return (mapped.X/ratio,mapped.Y);
            }
            (double X,double Y) Tangent(MaskVertex v,double hx,double hy)
            {
                var vector=homography.MapVector(v.X*ratio,v.Y,hx*ratio,hy);
                return (vector.X/ratio,vector.Y);
            }
            var centre=mask.CenterAt(time);
            var dx=centre.X-mask.CenterX; var dy=centre.Y-mask.CenterY;
            var vertices=original.Select(v=>
            {
                var p=Map(v.X,v.Y); var a=Tangent(v,v.InX,v.InY);
                var b=Tangent(v,v.OutX,v.OutY);
                return v with { X=p.X-dx,Y=p.Y-dy,InX=a.X,InY=a.Y,
                    OutX=b.X,OutY=b.Y };
            }).ToArray();
            // Reject an unsupported/out-of-image contour instead of clipping
            // a transformed anchor and silently deforming the shape.
            if(vertices.Any(v=>!double.IsFinite(v.X+v.Y+v.InX+v.InY+v.OutX+v.OutY) ||
                v.X<0 || v.X>1 || v.Y<0 || v.Y>1 ||
                Math.Abs(v.InX)>1 || Math.Abs(v.InY)>1 ||
                Math.Abs(v.OutX)>1 || Math.Abs(v.OutY)>1)) break;
            result.Add(new MaskPolygonKey(time,vertices));
        }
        if(result.Count<2) throw new InvalidOperationException("Contour tracking lost the selected surface.");
        return result.OrderBy(k=>k.Time).ToArray();
    }

    private static MaskTrackPoint At(IReadOnlyList<MaskTrackPoint> points,double time)
    {
        for(var i=1;i<points.Count;i++)
        {
            var a=points[i-1]; var b=points[i];
            if(time>b.Time) continue;
            var t=Math.Clamp((time-a.Time)/Math.Max(1e-9,b.Time-a.Time),0,1);
            return new(time,a.X+(b.X-a.X)*t,a.Y+(b.Y-a.Y)*t);
        }
        return points[^1];
    }

    internal static bool TryFitSimilarity(
        IReadOnlyList<(double X,double Y,double U,double V)> matches,
        out (double A,double B,double Tx,double Ty) fit)
    {
        fit=default;
        if(matches.Count<2) return false;
        var x=matches.Average(p=>p.X); var y=matches.Average(p=>p.Y);
        var u=matches.Average(p=>p.U); var v=matches.Average(p=>p.V);
        var denom=matches.Sum(p=>(p.X-x)*(p.X-x)+(p.Y-y)*(p.Y-y));
        if(denom<.0025) return false;
        var a=matches.Sum(p=>(p.X-x)*(p.U-u)+(p.Y-y)*(p.V-v))/denom;
        var b=matches.Sum(p=>(p.X-x)*(p.V-v)-(p.Y-y)*(p.U-u))/denom;
        var tx=u-a*x+b*y; var ty=v-b*x-a*y;
        var scale=Math.Sqrt(a*a+b*b);
        if(!double.IsFinite(scale) || scale<.25 || scale>4 ||
            matches.Any(p=>Math.Pow(a*p.X-b*p.Y+tx-p.U,2)+
                Math.Pow(b*p.X+a*p.Y+ty-p.V,2)>.0009)) return false;
        fit=(a,b,tx,ty);
        return true;
    }

    // Coarse search covers large displacements, then progressively smaller
    // windows refine the same feature at half and full resolution.
    internal static bool TryMatch(FramePyramid previous,FramePyramid next,double x,double y,
        CancellationToken token,out (double X,double Y) match)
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
            var predictedX=predicted?bestX*2:originX;
            var predictedY=predicted?bestY*2:originY;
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
        return true;
    }

    private static MaskTrackPoint[] Analyze(IReadOnlyList<FramePyramid> frames,
        TrackingWindow window,double playhead,(double X,double Y) anchor,
        bool backwards,CancellationToken token)
    {
        double x=Math.Clamp(anchor.X*FrameWidth,32,FrameWidth-33);
        double y=Math.Clamp(anchor.Y*FrameHeight,24,FrameHeight-25);
        var startX=x;var startY=y;
        var points=new List<MaskTrackPoint>{new(playhead,anchor.X,anchor.Y)};
        var index=backwards?frames.Count-1:0;var delta=backwards?-1:1;
        while(index+delta>=0&&index+delta<frames.Count)
        {
            token.ThrowIfCancellationRequested();
            var next=index+delta;
            if(!TryMatch(frames[index],frames[next],x,y,token,out var forward) ||
                !TryMatch(frames[next],frames[index],forward.X,forward.Y,token,out var reverse) ||
                Math.Abs(reverse.X-x)>3 || Math.Abs(reverse.Y-y)>3)break;
            x=forward.X;y=forward.Y;index=next;
            var nx=anchor.X+(x-startX)/FrameWidth;
            var ny=anchor.Y+(y-startY)/FrameHeight;
            if(nx<0||nx>1||ny<0||ny>1)break;
            points.Add(new MaskTrackPoint(window.TimeAt(index),nx,ny));
        }
        if(points.Count<2)throw new InvalidOperationException(
            "Tracking lost the selected detail immediately. Move the mask over a textured subject.");
        return points.OrderBy(p=>p.Time).ToArray();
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
