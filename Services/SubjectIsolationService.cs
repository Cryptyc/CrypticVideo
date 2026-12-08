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

    internal static async Task<MaskVertex[]> IsolateAsync(string path,double sourceTime,
        string model,CancellationToken token)
    {
        var file=new FileInfo(model);
        if(!file.Exists || file.Length<=0 || file.Length>256L*1024*1024 ||
            !file.Extension.Equals(".onnx",StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose a self-contained ONNX model no larger than 256 MiB.");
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

    private static MaskVertex[] Infer(byte[] rgb,string path,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var settings=new SessionOptions { IntraOpNumThreads=2,InterOpNumThreads=1,
            GraphOptimizationLevel=GraphOptimizationLevel.ORT_ENABLE_BASIC };
        using var session=new InferenceSession(path,settings);
        if(session.InputMetadata.Count!=1)throw new InvalidOperationException("Expected one RGB input.");
        var input=session.InputMetadata.First();var shape=input.Value.Dimensions;
        if(input.Value.ElementType!=typeof(float) || shape.Length!=4 ||
            (shape[0]!=1 && shape[0]!=-1) || shape[1]!=3 || shape[2]!=Side || shape[3]!=Side)
            throw new InvalidOperationException("Model must accept float32 [1,3,320,320] RGB.");
        var tensor=new DenseTensor<float>(new[]{1,3,Side,Side});
        var mean=new[]{.485f,.456f,.406f};var std=new[]{.229f,.224f,.225f};
        var max=Math.Max(1,(int)rgb.Max());
        for(var c=0;c<3;c++)
        for(var y=0;y<Side;y++)
        for(var x=0;x<Side;x++)
            tensor[0,c,y,x]=(rgb[(y*Side+x)*3+c]/(float)max-mean[c])/std[c];
        var output=session.OutputMetadata.First();var dims=output.Value.Dimensions;
        if(output.Value.ElementType!=typeof(float) || dims.Length!=4 ||
            (dims[0]!=1 && dims[0]!=-1) || dims[1]!=1 || dims[2]!=Side || dims[3]!=Side)
            throw new InvalidOperationException("Expected first fused float32 [1,1,320,320] foreground output.");
        token.ThrowIfCancellationRequested();
        using var options=new RunOptions();
        using var registration=token.Register(()=>{try {options.Terminate=true;}catch(ObjectDisposedException){}});
        try
        {
            using var results=session.Run(new[]{NamedOnnxValue.CreateFromTensor(input.Key,tensor)},
                new[]{output.Key},options);
            token.ThrowIfCancellationRequested();
            return Contour(results.First().AsTensor<float>().ToArray(),token);
        }
        catch(OnnxRuntimeException) when(token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }

    internal static MaskVertex[] Contour(float[] values,CancellationToken token)
    {
        if(values.Length!=Pixels || values.Any(v=>!float.IsFinite(v)))
            throw new InvalidOperationException("Invalid segmentation output.");
        var min=values.Min();var max=values.Max();
        if(max-min<1e-5f)throw new InvalidOperationException("Model found no distinct subject.");
        var threshold=min+(max-min)*.5f;
        var visited=new bool[Pixels];var best=new List<int>();var queue=new Queue<int>();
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
            if(component.Count>best.Count)best=component;
        }
        if(best.Count<64 || best.Count>Pixels*.98)throw new InvalidOperationException("No usable foreground region.");
        var inside=new bool[Pixels];foreach(var i in best)inside[i]=true;
        bool In(int x,int y)=>x>=0&&x<Side&&y>=0&&y<Side&&inside[y*Side+x];
        var edges=new Dictionary<(int X,int Y),List<(int X,int Y)>>();
        void Edge((int X,int Y) a,(int X,int Y) b)
        {
            if(!edges.TryGetValue(a,out var list))edges[a]=list=new();
            list.Add(b);
        }
        foreach(var i in best)
        {
            var x=i%Side;var y=i/Side;
            if(!In(x,y-1))Edge((x,y),(x+1,y));
            if(!In(x+1,y))Edge((x+1,y),(x+1,y+1));
            if(!In(x,y+1))Edge((x+1,y+1),(x,y+1));
            if(!In(x-1,y))Edge((x,y+1),(x,y));
        }
        List<(int X,int Y)> outer=new();double largest=0;
        foreach(var start in edges.Keys.ToArray())
        {
            while(edges.TryGetValue(start,out var remaining)&&remaining.Count>0)
            {
                token.ThrowIfCancellationRequested();
                var loop=new List<(int X,int Y)>();var current=start;
                var previous=(X:start.X-1,Y:start.Y);
                do
                {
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
                if(current!=start||loop.Count<3)continue;
                double area=0;
                for(var i=0;i<loop.Count;i++)
                {
                    var a=loop[i];var b=loop[(i+1)%loop.Count];
                    area+=(double)a.X*b.Y-(double)b.X*a.Y;
                }
                if(area>largest){largest=area;outer=loop;}
            }
        }
        if(outer.Count<3)throw new InvalidOperationException("Could not trace subject boundary.");
        static double Area((int X,int Y) a,(int X,int Y) b,(int X,int Y) c)
            =>Math.Abs((double)(b.X-a.X)*(c.Y-a.Y)-(double)(b.Y-a.Y)*(c.X-a.X));
        var points=outer.Where((b,i)=>Area(outer[(i+outer.Count-1)%outer.Count],b,
            outer[(i+1)%outer.Count])>0).ToList();
        // Bound the quadratic simplification stage for pathological noisy
        // predictions. Ask for a better model instead of freezing the editor.
        if(points.Count>4096)
            throw new InvalidOperationException("Foreground is too fragmented to form a reliable contour.");
        while(points.Count>ClipMask.MaxPolygonVertices)
        {
            token.ThrowIfCancellationRequested();
            var index=0;var error=double.PositiveInfinity;
            for(var i=0;i<points.Count;i++)
            {
                var area=Area(points[(i+points.Count-1)%points.Count],points[i],points[(i+1)%points.Count]);
                if(area<error){index=i;error=area;}
            }
            points.RemoveAt(index);
        }
        if(points.Count<3)throw new InvalidOperationException("Subject contour collapsed.");
        return points.Select(p=>new MaskVertex(p.X/(double)Side,p.Y/(double)Side)).ToArray();
    }
}
