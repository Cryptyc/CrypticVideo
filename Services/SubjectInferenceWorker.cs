using System.Runtime.InteropServices;
using System.Text;

namespace CrypticVideo.Services;

/// <summary>DirectML lives only in a bounded child. Parent admission is held
/// until confirmed exit; uncertain retirement quarantines native GPU work.</summary>
internal static class SubjectInferenceWorker
{
    private const string Argument="--subject-inference-worker";
    private const int Pixels=320*320,Bytes=Pixels*3;
    private static readonly SemaphoreSlim BatchGate=new(1,1);
    private static Task? _retirement;
    private sealed class RetirementException(Exception cause):InvalidOperationException("Subject inference worker is still retiring; retry after it exits.",cause) { }
    internal static bool IsMode(string[] args)=>args.Length==1 && args[0]==Argument;
    internal static T ConsumeBatch<T>(SubjectModelSettings model,IReadOnlyList<byte[]> frames,CancellationToken token,
        Func<Func<int,float[]>,T> consume)
    {
        if(frames.Count is <1 or >160 || frames.Any(f=>f.Length!=Bytes))
            throw new ArgumentException("Invalid subject inference batch.");
        BatchGate.Wait(token);
        try
        {
        if(_retirement is { IsCompleted:false })
            throw new InvalidOperationException("Previous subject inference worker is still retiring.");
        if(OperatingSystem.IsWindows() && SubjectModelCache.DirectMLBuild &&
            Environment.GetEnvironmentVariable("CRYPTICVIDEO_SUBJECT_CPU")!="1")
        {
            var gpu=GpuWorkloadAdmission.Shared.TryAcquireTracking();
            if(gpu is not null)
            {
                try {return RunChild(model,frames,gpu,token,consume);}
                catch(Exception ex) when(!token.IsCancellationRequested && ex is not RetirementException &&
                    (ex is IOException or InvalidDataException or InvalidOperationException or
                        OperationCanceledException or TimeoutException or System.ComponentModel.Win32Exception or NotSupportedException))
                {DiagnosticsLog.LogIgnored("Isolated subject inference; retrying CPU",ex);}
            }
        }
        token.ThrowIfCancellationRequested();
        return SubjectModelCache.Use(model,token,(session,ct)=>consume(i=>
            SubjectIsolationService.Predict(session,frames[i],ct)));
        }
        finally {BatchGate.Release();}
    }
    private static T RunChild<T>(SubjectModelSettings model,IReadOnlyList<byte[]> frames,
        GpuWorkloadAdmission.Lease gpu,CancellationToken token,Func<Func<int,float[]>,T> consume)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token,gpu.Preemption);
        ChildProcess? child=null;
        bool transferred=false;
        try
        {
            deadline.CancelAfter(TimeSpan.FromMinutes(10));
            var info=NativeExportWorker.CreateStartInfo();
            info.ArgumentList[info.ArgumentList.Count-1]=Argument;
            child=ChildProcess.Start(info,"Isolated subject inference",deadline.Token);
            return Exchange();
        }
        finally
        {
            try
            {
                if(child is not null)
                {
                    // The common helper owns the lease from here, including
                    // deferred cleanup. CPU fallback must not race retirement.
                    transferred=true;
                    try
                    {
                        ChildProcess.RetireOwnedAsync(child,gpu,drain=>{
                            _retirement=drain;
                            GpuWorkloadAdmission.Shared.TrackActiveRetirement(drain);
                        }).GetAwaiter().GetResult();
                    }
                    catch(Exception ex)
                    {
                        GpuWorkloadAdmission.Shared.TrackActiveRetirement(Task.FromException(ex));
                        throw new RetirementException(ex);
                    }
                }
            }
            finally {if(!transferred)gpu.Dispose();}
        }
        T Exchange()
        {
            var input=child!.Process.StandardInput.BaseStream;
            var output=child.Process.StandardOutput.BaseStream;
            using var header=new MemoryStream();
            using(var writer=new BinaryWriter(header,Encoding.UTF8,true))
            {writer.Write(model.Path);writer.Write(model.Sha256);writer.Write(frames.Count);}
            input.WriteAsync(header.ToArray(),deadline.Token).AsTask().GetAwaiter().GetResult();
            input.FlushAsync(deadline.Token).GetAwaiter().GetResult();
            var ready=new byte[1];
            using(var init=CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
            {
                init.CancelAfter(TimeSpan.FromSeconds(60));
                output.ReadExactlyAsync(ready,init.Token).AsTask().GetAwaiter().GetResult();
            }
            if(ready[0]!=0xac)throw new IOException("Subject worker startup failed.");
            var bytes=new byte[Pixels*4];
            int next=0;
            var result=consume(i=>{
                if(i!=next || i>=frames.Count)throw new InvalidOperationException("Subject inference must consume frames in order.");
                using var frame=CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                frame.CancelAfter(TimeSpan.FromSeconds(30));
                input.WriteAsync(frames[i],frame.Token).AsTask().GetAwaiter().GetResult();
                input.FlushAsync(frame.Token).GetAwaiter().GetResult();
                output.ReadExactlyAsync(bytes,frame.Token).AsTask().GetAwaiter().GetResult();
                var prediction=new float[Pixels];
                Buffer.BlockCopy(bytes,0,prediction,0,bytes.Length);
                if(prediction.Any(v=>!float.IsFinite(v)))throw new InvalidDataException("Invalid subject worker prediction.");
                next++;return prediction;
            });
            if(next!=frames.Count)throw new InvalidOperationException("Incomplete subject inference.");
            output.ReadExactlyAsync(ready,deadline.Token).AsTask().GetAwaiter().GetResult();
            if(ready[0]!=0xac)throw new IOException("Subject worker did not commit the batch.");
            deadline.Token.ThrowIfCancellationRequested();
            return result;
        }
    }
    internal static int Run()
    {
        try
        {
            using var input=Console.OpenStandardInput();
            using var output=Console.OpenStandardOutput();
            using var reader=new BinaryReader(input);
            var model=new SubjectModelSettings(reader.ReadString(),reader.ReadString());
            int count=reader.ReadInt32();
            if(count is <1 or >160 || model.Path.Length>32768 || model.Sha256.Length!=64)return 1;
            var status=SubjectModelCache.Use(model,CancellationToken.None,(session,ct)=>{
                output.WriteByte(0xac);output.Flush();
                var rgb=new byte[Bytes];var raw=new byte[Pixels*4];
                for(int i=0;i<count;i++)
                {
                    input.ReadExactly(rgb);
                    var prediction=SubjectIsolationService.Predict(session,rgb,ct);
                    Buffer.BlockCopy(prediction,0,raw,0,raw.Length);
                    output.Write(raw);output.Flush();
                }
                return 0;
            },allowGpu:true);
            output.WriteByte(0xac);output.Flush();return status;
        }
        catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
    }
}
