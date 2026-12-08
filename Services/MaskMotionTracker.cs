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
    private const int FrameWidth = 256;
    private const int FrameHeight = 144;
    private const int SamplesPerSecond = 8;
    public const double MaxPassSeconds = 20;

    public static Task<MaskTrackPoint[]> TrackAsync(
        string path, double sourceIn, double duration, double playhead,
        ClipMask mask, bool backwards, CancellationToken cancellationToken) =>
        TrackCoreAsync(path,sourceIn,duration,playhead,backwards,cancellationToken,
            (frames,from,anchorTime,token) => Analyze(frames,from,anchorTime,
                mask.CenterAt(anchorTime),backwards,token));

    public static Task<MaskPolygonKey[]> TrackContourAsync(
        string path, double sourceIn, double duration, double playhead,
        ClipMask mask, bool backwards, CancellationToken cancellationToken, double rasterAspect = 16.0/9) =>
        TrackCoreAsync(path,sourceIn,duration,playhead,backwards,cancellationToken,
            (frames,from,anchorTime,token) => AnalyzeContour(frames,from,anchorTime,mask,backwards,token,rasterAspect));

    private static async Task<T> TrackCoreAsync<T>(
        string path, double sourceIn, double duration, double playhead,
        bool backwards, CancellationToken cancellationToken,
        Func<IReadOnlyList<byte[]>,double,double,CancellationToken,T> analyze)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Tracking source is missing.", path);
        if (duration <= 0 || !double.IsFinite(duration) ||
            !double.IsFinite(sourceIn) || sourceIn < 0)
            throw new ArgumentException("Invalid clip timing.");
        playhead = Math.Clamp(playhead, 0, duration);
        var backSamples = Math.Floor(Math.Min(playhead,MaxPassSeconds)*SamplesPerSecond);
        var from = backwards ? playhead-backSamples/SamplesPerSecond : playhead;
        var to = backwards ? Math.Min(duration, playhead + 1.0 / SamplesPerSecond) :
            Math.Min(duration, playhead + MaxPassSeconds);
        if (to - from < 1.0 / SamplesPerSecond)
            throw new InvalidOperationException("Move the playhead further inside the clip.");

        var info = new ProcessStartInfo
        {
            FileName = FfmpegMediaService.FindTool("ffmpeg"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error",
            "-nostdin", "-ss", F(sourceIn + from), "-i", path, "-t", F(to - from),
            "-an", "-sn", "-dn", "-vf",
            $"fps={SamplesPerSecond},scale={FrameWidth}:{FrameHeight},format=gray",
            "-f", "rawvideo", "-pix_fmt", "gray", "pipe:1" })
            info.ArgumentList.Add(arg);

        await using var child = await ChildProcess.StartScheduledAsync(info, "FFmpeg for motion tracking",
            cancellationToken, GlobalResourceManager.Priority.Normal, cpu: 2);
        cancellationToken = child.ExecutionToken;
        var process = child.Process;
        var frames = new List<byte[]>();
        while (frames.Count < (int)Math.Ceiling((to - from) * SamplesPerSecond) + 1)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frame = new byte[FrameWidth * FrameHeight];
            var read = 0;
            while (read < frame.Length)
            {
                var count = await process.StandardOutput.BaseStream.ReadAsync(
                    frame.AsMemory(read), cancellationToken);
                if (count == 0) break;
                read += count;
            }
            if (read < frame.Length) break;
            frames.Add(frame);
        }
        // A short read can precede a normal end of process.
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0)
            throw new InvalidOperationException(ChildProcess.Failure(
                "FFmpeg tracking decode failed", await child.Errors.WaitAsync(cancellationToken)));
        cancellationToken.ThrowIfCancellationRequested();
        if (frames.Count < 2)
            throw new InvalidOperationException("There are not enough video frames to track.");

        return await Task.Run(() => analyze(frames,from,playhead,cancellationToken),
            cancellationToken);
    }

    private static MaskPolygonKey[] AnalyzeContour(IReadOnlyList<byte[]> frames,
        double from, double playhead, ClipMask mask, bool backwards, CancellationToken token, double rasterAspect)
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
                Math.Pow((y-a.Y)*FrameHeight,2)<144)) continue;
            try
            {
                trajectories.Add(Analyze(frames,from,playhead,(x,y),backwards,token,
                    simplify:false));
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

    private static MaskTrackPoint[] Analyze(IReadOnlyList<byte[]> frames,
        double from, double playhead, (double X, double Y) anchor,
        bool backwards, CancellationToken token, bool simplify = true)
    {
        // Anchor the exact playhead; seeked/fps-converted frames may be
        // displaced by up to one sample, but coordinates must not jump.
        var currentX = Math.Clamp((int)Math.Round(anchor.X * FrameWidth), 15, FrameWidth - 16);
        var currentY = Math.Clamp((int)Math.Round(anchor.Y * FrameHeight), 12, FrameHeight - 13);
        // Sub-pixel position. The template is cut at the rounded position,
        // but motion accumulates fractionally; otherwise slow movement
        // (around a pixel per sample) is systematically under-tracked.
        double startX = currentX, startY = currentY;
        double positionX = currentX, positionY = currentY;
        var points = new List<MaskTrackPoint> {
            new(playhead, anchor.X, anchor.Y)
        };
        var index = backwards ? frames.Count - 1 : 0;
        var delta = backwards ? -1 : 1;
        var previous = frames[index];
        var min = 255;
        var max = 0;
        for (var sy = -10; sy <= 10; sy += 2)
        for (var sx = -14; sx <= 14; sx += 2)
        {
            var v = previous[(currentY + sy) * FrameWidth + currentX + sx];
            min = Math.Min(min, v);
            max = Math.Max(max, v);
        }
        if (max - min < 18)
            throw new InvalidOperationException(
                "The mask centre is too featureless to track. Place it on a textured edge.");
        while (index + delta >= 0 && index + delta < frames.Count)
        {
            token.ThrowIfCancellationRequested();
            var nextIndex = index + delta;
            var next = frames[nextIndex];
            var template = previous;
            var originX = currentX;
            var originY = currentY;
            int Difference(int nx, int ny)
            {
                if (nx < 15 || nx >= FrameWidth - 15 || ny < 12 || ny >= FrameHeight - 12)
                    return int.MaxValue;
                var sum = 0;
                for (var sy = -10; sy <= 10; sy += 2)
                for (var sx = -14; sx <= 14; sx += 2)
                    sum += Math.Abs(template[(originY + sy) * FrameWidth + originX + sx] -
                        next[(ny + sy) * FrameWidth + nx + sx]);
                return sum;
            }
            var best = double.PositiveInfinity;
            var bx = currentX;
            var by = currentY;
            // Sample 17x13 texture points, two pixels apart. A moving
            // template adapts from frame to frame to follow gradual changes.
            for (var dy = -11; dy <= 11; dy++)
            for (var dx = -11; dx <= 11; dx++)
            {
                var nx = currentX + dx;
                var ny = currentY + dy;
                var difference = Difference(nx, ny);
                if (difference == int.MaxValue || difference >= best) continue;
                best = difference;
                bx = nx; by = ny;
            }
            // Strong cuts and occlusion should terminate the pass instead of
            // generating wildly incorrect tracking coordinates.
            if (best / 165.0 > 43)
                break;
            // Forward/backward consistency rejects ambiguous matches and occlusion.
            var reverseBest = double.PositiveInfinity;
            var reverseX = bx; var reverseY = by;
            for (var ry = -11; ry <= 11; ry++)
            for (var rx = -11; rx <= 11; rx++)
            {
                var nx = bx + rx; var ny = by + ry;
                if (nx < 15 || nx >= FrameWidth-15 || ny < 12 || ny >= FrameHeight-12)
                    continue;
                var error = 0;
                for (var sy = -10; sy <= 10; sy += 2)
                for (var sx = -14; sx <= 14; sx += 2)
                    error += Math.Abs(next[(by+sy)*FrameWidth+bx+sx] -
                        template[(ny+sy)*FrameWidth+nx+sx]);
                if (error < reverseBest)
                {
                    reverseBest = error; reverseX = nx; reverseY = ny;
                }
            }
            if (Math.Abs(reverseX-originX)>2 || Math.Abs(reverseY-originY)>2)
                break;
            positionX += bx - currentX + SubPixel(Difference(bx - 1, by), best, Difference(bx + 1, by));
            positionY += by - currentY + SubPixel(Difference(bx, by - 1), best, Difference(bx, by + 1));
            currentX = Math.Clamp((int)Math.Round(positionX), 15, FrameWidth - 16);
            currentY = Math.Clamp((int)Math.Round(positionY), 12, FrameHeight - 13);
            index = nextIndex;
            var t = backwards
                ? playhead-(frames.Count-1-index)/(double)SamplesPerSecond
                : playhead+index/(double)SamplesPerSecond;
            if(t<from-1e-7) break;
            t=Math.Max(from,t);
            points.Add(new MaskTrackPoint(t,
                Math.Clamp(anchor.X + (positionX - startX) / FrameWidth, 0, 1),
                Math.Clamp(anchor.Y + (positionY - startY) / FrameHeight, 0, 1)));
            previous = next;
        }
        if (points.Count < 2)
            throw new InvalidOperationException(
                "Tracking lost the selected detail immediately. Move the mask over a textured subject.");
        return simplify ? Simplify(points,120) : points.OrderBy(p=>p.Time).ToArray();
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
        seconds.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
}
