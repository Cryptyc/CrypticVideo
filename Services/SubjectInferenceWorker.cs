using System.Runtime.InteropServices;
using System.Text;

namespace CrypticVideo.Services;

/// <summary>DirectML lives only in a bounded child. Parent admission is held
/// until confirmed exit; uncertain retirement quarantines native GPU work.</summary>
internal static class SubjectInferenceWorker
{
    private const string Argument="--subject-inference-worker";
    private const int Pixels=320*320,Bytes=Pixels*3;
    internal static bool IsMode(string[] args)=>args.Length==1 && args[0]==Argument;
    internal static float[][] PredictBatch(SubjectModelSettings model,IReadOnlyList<byte[]> frames,CancellationToken token)
    {
        if(frames.Count is <1 or >160 || frames.Any(f=>f.Length!=Bytes))
            throw new ArgumentException("Invalid subject inference batch.");
        if(OperatingSystem.IsWindows() && SubjectModelCache.DirectMLBuild &&
            Environment.GetEnvironmentVariable("CRYPTICVIDEO_SUBJECT_CPU")!="1")
        {
            using var gpu=GpuWorkloadAdmission.Shared.TryAcquireTracking();
            if(gpu is not null)
            {
                try {return RunChild(model,frames,gpu,token);}
                catch(Exception ex) when(!token.IsCancellationRequested &&
                    ex is IOException or InvalidDataException or InvalidOperationException or
                        OperationCanceledException or TimeoutException or System.ComponentModel.Win32Exception or NotSupportedException)
                {DiagnosticsLog.LogIgnored("Isolated subject inference; retrying CPU",ex);}
            }
        }
        token.ThrowIfCancellationRequested();
        return SubjectModelCache.Use(model,token,(session,ct)=>frames.Select(f=>
            SubjectIsolationService.Predict(session,f,ct)).ToArray());
    }
    private static float[][] RunChild(SubjectModelSettings model,IReadOnlyList<byte[]> frames,
        GpuWorkloadAdmission.Lease gpu,CancellationToken token)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token,gpu.Preemption);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var info=NativeExportWorker.CreateStartInfo();
        info.ArgumentList[info.ArgumentList.Count-1]=Argument;
        var child=ChildProcess.Start(info,"Isolated subject inference",deadline.Token);
        try
        {
            return Exchange().GetAwaiter().GetResult();
        }
        finally
        {
            try
            {
                ChildProcess.StopAndWaitAsync(child.Process).GetAwaiter().GetResult();
                child.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch(Exception ex)
            {
                GpuWorkloadAdmission.Shared.TrackActiveRetirement(Task.FromException(ex));
                throw;
            }
        }
        async Task<float[][]> Exchange()
        {
            var input=child.Process.StandardInput.BaseStream;
            var output=child.Process.StandardOutput.BaseStream;
            using var header=new MemoryStream();
            using(var writer=new BinaryWriter(header,Encoding.UTF8,true))
            {writer.Write(model.Path);writer.Write(model.Sha256);writer.Write(frames.Count);}
            await input.WriteAsync(header.ToArray(),deadline.Token).ConfigureAwait(false);
            await input.FlushAsync(deadline.Token).ConfigureAwait(false);
            var ready=new byte[1];
            using(var init=CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
            {
                init.CancelAfter(TimeSpan.FromSeconds(60));
                await output.ReadExactlyAsync(ready,init.Token).ConfigureAwait(false);
            }
            if(ready[0]!=0xac)throw new IOException("Subject worker startup failed.");
            var result=new float[frames.Count][];
            var bytes=new byte[Pixels*4];
            for(int i=0;i<frames.Count;i++)
            {
                using var frame=CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                frame.CancelAfter(TimeSpan.FromSeconds(30));
                await input.WriteAsync(frames[i],frame.Token).ConfigureAwait(false);
                await input.FlushAsync(frame.Token).ConfigureAwait(false);
                await output.ReadExactlyAsync(bytes,frame.Token).ConfigureAwait(false);
                result[i]=new float[Pixels];
                Buffer.BlockCopy(bytes,0,result[i],0,bytes.Length);
                if(result[i].Any(v=>!float.IsFinite(v)))throw new InvalidDataException("Invalid subject worker prediction.");
            }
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
            return SubjectModelCache.Use(model,CancellationToken.None,(session,ct)=>{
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
        }
        catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
    }
}
