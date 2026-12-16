using System.Diagnostics;
using System.Globalization;
using CrypticVideo.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace CrypticVideo.Services;

/// <summary>Local U²-Net foreground inference; saves only an editable contour.</summary>
internal static class SubjectIsolationService
{
    internal const int Side=320;
    private const int Pixels=Side*Side;

    internal sealed record SubjectContour(MaskVertex[] Vertices,int[] RingCounts);

    internal static async Task<SubjectContour> IsolateAsync(string path,double sourceTime,
        SubjectModelSettings model,CancellationToken token)
    {
        if(!double.IsFinite(sourceTime) || sourceTime<0) throw new ArgumentException("Invalid source time.");
        var info=new ProcessStartInfo { FileName=FfmpegMediaService.FindTool("ffmpeg"),
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true };
        foreach(var arg in new[]{"-hide_banner","-loglevel","error","-nostdin","-ss",
            sourceTime.ToString("0.######",CultureInfo.InvariantCulture),"-i",path,
            "-an","-sn","-dn","-frames:v","1","-vf","scale=320:320,format=rgb24",
            "-pix_fmt","rgb24","-f","rawvideo","pipe:1"}) info.ArgumentList.Add(arg);
        var rgb=new byte[Pixels*3];
        await using(var child=await ChildProcess.StartScheduledAsync(info,"Subject isolation decode",
            token,GlobalResourceManager.Priority.Normal,cpu:1,executionLimit:TimeSpan.FromSeconds(45)))
        {
            await child.Process.StandardOutput.BaseStream.ReadExactlyAsync(rgb,child.ExecutionToken);
            await child.WaitForSuccessAsync("Subject frame decode failed",child.ExecutionToken);
        }
        using var lease=await GlobalResourceManager.Shared.AcquireAsync(
            GlobalResourceManager.Priority.Normal,2,1,token,"Local subject inference");
        return await Task.Run(()=>Infer(rgb,model,lease.Token),lease.Token);
    }

    private static SubjectContour Infer(byte[] rgb,SubjectModelSettings model,CancellationToken token) =>
        SubjectModelCache.Use(model,token,(session,runToken)=>ExtractContours(Predict(session,rgb,runToken),runToken));

    internal static float[] Predict(InferenceSession session,byte[] rgb,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var input=session.InputMetadata.First();
        var tensor=new DenseTensor<float>(new[]{1,3,Side,Side});
        var mean=new[]{.485f,.456f,.406f};var std=new[]{.229f,.224f,.225f};
        var max=Math.Max(1,(int)rgb.Max());
        for(var c=0;c<3;c++)
        for(var y=0;y<Side;y++)
        for(var x=0;x<Side;x++)
            tensor[0,c,y,x]=(rgb[(y*Side+x)*3+c]/(float)max-mean[c])/std[c];
        var output=session.OutputMetadata.First();
        token.ThrowIfCancellationRequested();
        using var options=new RunOptions();
        using var registration=token.Register(()=>{try {options.Terminate=true;}catch(ObjectDisposedException){}});
        try
        {
            using var results=session.Run(new[]{NamedOnnxValue.CreateFromTensor(input.Key,tensor)},
                new[]{output.Key},options);
            token.ThrowIfCancellationRequested();
            var prediction=results.First().AsTensor<float>();
            if(!prediction.Dimensions.ToArray().SequenceEqual(new[]{1,1,Side,Side}))
                throw new InvalidOperationException("Unexpected model output dimensions.");
            return prediction.ToArray();
        }
        catch(OnnxRuntimeException) when(token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }

    // Compatibility helper for existing single-region fixtures.
    internal static MaskVertex[] Contour(float[] values,CancellationToken token) =>
        ExtractContours(values,token).Vertices;

    internal static SubjectContour ExtractContours(float[] values,CancellationToken token)
    {
        if(values.Length!=Pixels || values.Any(v=>!float.IsFinite(v)))
            throw new InvalidOperationException("Invalid segmentation output.");
        var min=values.Min();var max=values.Max();
        if(max-min<1e-5f)throw new InvalidOperationException("Model found no distinct subject.");
        var threshold=min+(max-min)*.5f;
        var visited=new bool[Pixels];var inside=new bool[Pixels];var queue=new Queue<int>();
        var foreground=0;
        // Keep every significant connected component, excluding noise specks.
        for(var start=0;start<Pixels;start++)
        {
            if((start&1023)==0)token.ThrowIfCancellationRequested();
            if(visited[start] || values[start]<threshold)continue;
            var component=new List<int>();visited[start]=true;queue.Enqueue(start);
            while(queue.Count>0)
            {
                var i=queue.Dequeue();component.Add(i);
                if((component.Count&1023)==0)token.ThrowIfCancellationRequested();
                var x=i%Side;var y=i/Side;
                void Add(int nx,int ny)
                {
                    if(nx<0||nx>=Side||ny<0||ny>=Side)return;
                    var next=ny*Side+nx;
                    if(visited[next]||values[next]<threshold)return;
                    visited[next]=true;queue.Enqueue(next);
                }
                Add(x-1,y);Add(x+1,y);Add(x,y-1);Add(x,y+1);
            }
            if(component.Count<64)continue;
            foreach(var i in component)inside[i]=true;
            foreground+=component.Count;
        }
        if(foreground<64 || foreground>Pixels*.98)
            throw new InvalidOperationException("No usable foreground region.");
        bool In(int x,int y)=>x>=0&&x<Side&&y>=0&&y<Side&&inside[y*Side+x];
        var edges=new Dictionary<(int X,int Y),List<(int X,int Y)>>();
        void Edge((int X,int Y) a,(int X,int Y) b)
        {
            if(!edges.TryGetValue(a,out var list))edges[a]=list=new();
            list.Add(b);
        }
        for(var i=0;i<Pixels;i++)
        {
            if((i&1023)==0)token.ThrowIfCancellationRequested();
            if(!inside[i])continue;
            var x=i%Side;var y=i/Side;
            if(!In(x,y-1))Edge((x,y),(x+1,y));
            if(!In(x+1,y))Edge((x+1,y),(x+1,y+1));
            if(!In(x,y+1))Edge((x+1,y+1),(x,y+1));
            if(!In(x-1,y))Edge((x,y+1),(x,y));
        }
        static double Cross((int X,int Y) a,(int X,int Y) b,(int X,int Y) c)
            =>(double)(b.X-a.X)*(c.Y-a.Y)-(double)(b.Y-a.Y)*(c.X-a.X);
        static double SignedArea(IReadOnlyList<(int X,int Y)> loop)
        {
            double area=0;
            for(var i=0;i<loop.Count;i++)
            {
                var a=loop[i];var b=loop[(i+1)%loop.Count];
                area+=(double)a.X*b.Y-(double)b.X*a.Y;
            }
            return area*.5;
        }
        var rings=new List<List<(int X,int Y)>>();
        foreach(var start in edges.Keys.ToArray())
        {
            while(edges.TryGetValue(start,out var remaining)&&remaining.Count>0)
            {
                token.ThrowIfCancellationRequested();
                var loop=new List<(int X,int Y)>();var current=start;
                var previous=(X:start.X-1,Y:start.Y);
                do
                {
                    if((loop.Count&1023)==0)token.ThrowIfCancellationRequested();
                    loop.Add(current);
                    if(!edges.TryGetValue(current,out var next)||next.Count==0)break;
                    var dx=current.X-previous.X;var dy=current.Y-previous.Y;
                    int Rank((int X,int Y) q)
                    {
                        var vx=q.X-current.X;var vy=q.Y-current.Y;
                        var cross=dx*vy-dy*vx;var dot=dx*vx+dy*vy;
                        return cross>0?0:dot>0?1:cross<0?2:3;
                    }
                    var end=next.OrderBy(Rank).First();next.Remove(end);previous=current;current=end;
                }while(current!=start);
                if(current!=start||loop.Count<3||Math.Abs(SignedArea(loop))<64)continue;
                var points=loop.Where((p,i)=>Cross(loop[(i+loop.Count-1)%loop.Count],p,
                    loop[(i+1)%loop.Count])!=0).ToList();
                if(points.Count>=3)rings.Add(points);
            }
        }
        if(rings.Count==0)throw new InvalidOperationException("Could not trace subject boundaries.");
        if(rings.Count>ClipMask.MaxPolygonRings || rings.Sum(r=>r.Count)>4096)
            throw new InvalidOperationException("Foreground has too many significant contours. Choose a cleaner frame or model.");
        // Allocate the shared detail budget by removing the smallest
        // triangle globally. Preserve ring orientation, and reject
        // shortcuts that cross other boundary segments.
        static bool Crossing((int X,int Y) a,(int X,int Y) b,(int X,int Y) c,(int X,int Y) d)
            =>Cross(a,b,c)*Cross(a,b,d)<0 && Cross(c,d,a)*Cross(c,d,b)<0;
        bool SafeRemoval(int ring,int i)
        {
            var points=rings[ring];var n=points.Count;
            var prev=(i+n-1)%n;var next=(i+1)%n;
            var a=points[prev];var b=points[next];
            for(var j=0;j<rings.Count;j++)
            {
                var other=rings[j];
                for(var k=0;k<other.Count;k++)
                {
                    if(j==ring && (k==prev||k==i))continue;
                    if(Crossing(a,b,other[k],other[(k+1)%other.Count]))return false;
                }
            }
            return true;
        }
        // Remove low-area vertices with a bounded number of candidate
        // intersection checks per step. Reject unrepresentable geometry
        // rather than connecting rings or silently erasing a hole.
        var total=rings.Sum(r=>r.Count);
        while(total>ClipMask.MaxPolygonVertices)
        {
            token.ThrowIfCancellationRequested();
            var candidates=new List<(double Error,int Ring,int Index)>();
            for(var j=0;j<rings.Count;j++)
            {
                var r=rings[j];if(r.Count<=4)continue;
                for(var i=0;i<r.Count;i++)
                    candidates.Add((Math.Abs(Cross(r[(i+r.Count-1)%r.Count],r[i],r[(i+1)%r.Count])),j,i));
            }
            var found=false;
            foreach(var candidate in candidates.OrderBy(c=>c.Error).Take(64))
            {
                if(!SafeRemoval(candidate.Ring,candidate.Index))continue;
                var r=rings[candidate.Ring];var original=SignedArea(r);
                var point=r[candidate.Index];r.RemoveAt(candidate.Index);
                var after=SignedArea(r);
                if(Math.Sign(original)!=Math.Sign(after) || Math.Abs(after)<1)
                {r.Insert(candidate.Index,point);continue;}
                total--;found=true;break;
            }
            if(!found)throw new InvalidOperationException("Subject detail exceeds the editable contour budget.");
        }
        // Validate the simplified topology against the original foreground.
        // A removed tiny hole/speck is permitted; large coverage errors are not.
        int difference=0;
        for(var y=0;y<Side;y+=2)
        {
            token.ThrowIfCancellationRequested();
            for(var x=0;x<Side;x+=2)
            {
                var covered=false;var px=x+.5;var py=y+.5;
                foreach(var r in rings)
                for(var i=0;i<r.Count;i++)
                {
                    var a=r[i];var b=r[(i+1)%r.Count];
                    if((a.Y>py)!=(b.Y>py) && px<a.X+(py-a.Y)*(b.X-a.X)/(b.Y-a.Y))covered=!covered;
                }
                if(covered!=inside[y*Side+x])difference++;
            }
        }
        if(difference*4>Math.Max(128,foreground*.18))
            throw new InvalidOperationException("Subject detail cannot be represented reliably with 64 editable vertices.");
        return new(rings.SelectMany(r=>r.Select(p=>new MaskVertex(p.X/(double)Side,p.Y/(double)Side))).ToArray(),
            rings.Select(r=>r.Count).ToArray());
    }
}
