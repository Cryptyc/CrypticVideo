using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CrypticVideo.Services;

/// <summary>GPU tracking runs in a kill-on-close child. Only bounded grayscale
/// pairs and feature coordinates cross the pipe. The parent keeps the GPU
/// admission lease until process exit, even after preemption or timeout.</summary>
internal sealed class NativeOpticalFlowTracker : IDisposable
{
    internal const string Argument="--native-flow-tracker";
    private const int FrameBytes=512*288;
    private readonly ChildProcess _child;
    private readonly GpuWorkloadAdmission.Lease _lease;
    private readonly CancellationToken _preemption;
    private readonly object _gate=new();
    private CancellationTokenRegistration _withdrawal;
    private Task? _retirement;
    private byte[]? _first,_second;
    private NativeOpticalFlowTracker(ChildProcess child,GpuWorkloadAdmission.Lease lease)
    {
        _child=child;_lease=lease;_preemption=lease.Preemption;
    }
    internal static bool IsMode(string[] args)=>args.Length==1 && args[0]==Argument;

    internal static NativeOpticalFlowTracker? TryOpen()
    {
        if(!OperatingSystem.IsWindows() || !GpuOpticalFlowTiming.Enabled ||
            !NativeGpuDecoder.IsInstalled)return null;
        var lease=GpuWorkloadAdmission.Shared.TryAcquireTracking();
        if(lease is null)return null;
        NativeOpticalFlowTracker? owner=null;
        try
        {
            var info=NativeExportWorker.CreateStartInfo();
            info.ArgumentList[info.ArgumentList.Count-1]=Argument;
            var child=ChildProcess.Start(info,"Isolated GPU optical flow tracking",lease.Preemption);
            owner=new(child,lease);
            // Register after publication; cancellation may already be set.
            owner._withdrawal=lease.Preemption.Register(static state=>
                ((NativeOpticalFlowTracker)state!).BeginRetirement(),owner);
            byte[] reply=owner.Exchange(Array.Empty<byte>(),1);
            if(reply[0]!=0xac)throw new IOException("Tracking worker initialization failed.");
            return owner;
        }
        catch(Exception ex) when(ex is IOException or InvalidOperationException or
            OperationCanceledException or TimeoutException or System.ComponentModel.Win32Exception or
            NotSupportedException)
        {
            if(owner is null)lease.Dispose();else owner.Dispose();
            DiagnosticsLog.LogIgnored("Native flow tracking startup",ex);
            return null;
        }
    }

    private byte[] Exchange(byte[] request,int length)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(_preemption);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var kill=deadline.Token.Register(()=>ChildProcess.Kill(_child.Process));
        return ExchangeAsync().GetAwaiter().GetResult();
        async Task<byte[]> ExchangeAsync()
        {
            if(request.Length>0)
            {
                await _child.Process.StandardInput.BaseStream.WriteAsync(request,deadline.Token).ConfigureAwait(false);
                await _child.Process.StandardInput.BaseStream.FlushAsync(deadline.Token).ConfigureAwait(false);
            }
            var reply=new byte[length];
            await _child.Process.StandardOutput.BaseStream.ReadExactlyAsync(reply,deadline.Token).ConfigureAwait(false);
            return reply;
        }
    }

    internal (double X,double Y)? Seed(byte[] first,byte[] second,double x,double y)
    {
        lock(_gate)if(_retirement is not null)return null;
        if(_preemption.IsCancellationRequested || first.Length!=FrameBytes || second.Length!=FrameBytes ||
            !double.IsFinite(x) || !double.IsFinite(y))return null;
        try
        {
            bool newPair=!ReferenceEquals(first,_first) || !ReferenceEquals(second,_second);
            using var packet=new MemoryStream(newPair?2*FrameBytes+9:9);
            using(var writer=new BinaryWriter(packet,System.Text.Encoding.UTF8,true))
            {
                writer.Write((byte)(newPair?1:2));
                if(newPair){writer.Write(first);writer.Write(second);}
                writer.Write((float)x);writer.Write((float)y);
            }
            var reply=Exchange(packet.ToArray(),9);
            _first=first;_second=second;
            if(reply[0]==2)throw new IOException("Native tracking device failed.");
            float dx=BitConverter.ToSingle(reply,1),dy=BitConverter.ToSingle(reply,5);
            return reply[0]==0 && float.IsFinite(dx) && float.IsFinite(dy)?(x+dx,y+dy):null;
        }
        catch(Exception ex) when(ex is IOException or InvalidOperationException or
            OperationCanceledException or TimeoutException or ObjectDisposedException)
        {
            DiagnosticsLog.LogIgnored("Native flow tracking prediction",ex);
            Dispose();return null;
        }
    }

    private Task BeginRetirement()
    {
        lock(_gate)
        {
            if(_retirement is not null)return _retirement;
            // Start outside the cancellation callback and scheduler lock.
            _retirement=Task.Run(async ()=>
            {
                try
                {
                    await ChildProcess.StopAndWaitAsync(_child.Process).ConfigureAwait(false);
                    await _child.DisposeAsync().ConfigureAwait(false);
                }
                catch(Exception ex)
                {
                    // A worker which cannot be killed is not safe to replace.
                    GpuWorkloadAdmission.Shared.TrackActiveRetirement(Task.FromException(ex));
                    throw;
                }
                finally
                {
                    _withdrawal.Unregister();
                    _lease.Dispose();
                }
            });
            GpuWorkloadAdmission.Shared.TrackActiveRetirement(_retirement,TimeSpan.FromSeconds(20));
            return _retirement;
        }
    }
    public void Dispose()
    {
        try {BeginRetirement().GetAwaiter().GetResult();}
        catch(Exception ex){DiagnosticsLog.LogIgnored("Native flow tracking retirement",ex);}
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Open();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Predict(IntPtr handle,
        [In] byte[] first,[In] byte[] second,int length,float x,float y,out float dx,out float dy);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Close(IntPtr handle);
    internal static int Run()
    {
        IntPtr module=IntPtr.Zero,handle=IntPtr.Zero;
        Close? close=null;
        try
        {
            using var input=Console.OpenStandardInput();
            using var output=Console.OpenStandardOutput();
            using var reader=new BinaryReader(input);
            using var writer=new BinaryWriter(output);
            module=NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory,"gpu-native","CrypticVideo.GpuDecode.dll"));
            T Get<T>(string symbol) where T:Delegate=>Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module,symbol));
            var predict=Get<Predict>("cv_flow_tracker_predict");
            close=Get<Close>("cv_flow_tracker_close");
            handle=Get<Open>("cv_flow_tracker_open")();
            if(handle==IntPtr.Zero)return 1;
            writer.Write((byte)0xac);writer.Flush();
            var first=new byte[FrameBytes];var second=new byte[FrameBytes];
            bool havePair=false;
            for(;;)
            {
                int command=input.ReadByte();
                if(command<0)return 0;
                if(command==1)
                {
                    input.ReadExactly(first);input.ReadExactly(second);havePair=true;
                }
                else if(command!=2 || !havePair)throw new InvalidDataException("Invalid tracking request.");
                float x=reader.ReadSingle(),y=reader.ReadSingle();
                if(!float.IsFinite(x) || !float.IsFinite(y))throw new InvalidDataException("Invalid tracking point.");
                int status=predict(handle,first,second,FrameBytes,x,y,out float dx,out float dy);
                writer.Write((byte)(status<0?2:status==0?0:1));writer.Write(dx);writer.Write(dy);writer.Flush();
                if(status<0)return 1;
            }
        }
        catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
        finally
        {
            if(handle!=IntPtr.Zero)close?.Invoke(handle);
            if(module!=IntPtr.Zero)NativeLibrary.Free(module);
        }
    }
}
