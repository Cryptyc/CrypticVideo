using System.Runtime.InteropServices;

namespace CrypticVideo.Services;

/// <summary>Optional GPU seed for CPU-verified translation, similarity and planar tracking.
/// One native device/session per bounded pass; the latest pair's fields are reused for all features.</summary>
internal sealed class NativeOpticalFlowTracker : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr Open();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Predict(IntPtr handle, [In] byte[] first, [In] byte[] second,
        int length, float x, float y, out float dx, out float dy);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Close(IntPtr handle);
    private IntPtr _module, _handle;
    private readonly Predict _predict;
    private readonly Close _close;
    private bool _failed;
    private readonly GpuWorkloadAdmission.Lease _lease;
    private static Timer Watchdog(string operation)=>new(_=>GpuWorkloadAdmission.Shared.TrackActiveRetirement(
        Task.FromException(new TimeoutException("Optical flow tracking "+operation+" timed out."))),null,
        TimeSpan.FromSeconds(5),Timeout.InfiniteTimeSpan);
    private NativeOpticalFlowTracker(IntPtr module, IntPtr handle, Predict predict, Close close,GpuWorkloadAdmission.Lease lease)
        => (_module, _handle, _predict, _close,_lease) = (module, handle, predict, close,lease);

    internal static NativeOpticalFlowTracker? TryOpen()
    {
        if (!OperatingSystem.IsWindows() || !GpuOpticalFlowTiming.Enabled ||
            !GpuWorkloadAdmission.Shared.NativeGpuAllowed || !NativeGpuDecoder.IsInstalled) return null;
        var lease=GpuWorkloadAdmission.Shared.TryAcquireTracking();
        if(lease is null)return null;
        IntPtr module=IntPtr.Zero;
        try
        {
            module=NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory,"gpu-native","CrypticVideo.GpuDecode.dll"));
            T Get<T>(string symbol) where T:Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module,symbol));
            var predict=Get<Predict>("cv_flow_tracker_predict");
            var close=Get<Close>("cv_flow_tracker_close");
            using var watchdog=Watchdog("open");
            var handle=Get<Open>("cv_flow_tracker_open")();
            if(handle!=IntPtr.Zero) return new(module,handle,predict,close,lease);
        }
        catch(Exception e) when(e is DllNotFoundException or EntryPointNotFoundException or
            BadImageFormatException or NotSupportedException) {}
        if(module!=IntPtr.Zero)NativeLibrary.Free(module);
        lease.Dispose();
        return null;
    }

    internal (double X,double Y)? Seed(byte[] first,byte[] second,double x,double y)
    {
        if(_failed || _handle==IntPtr.Zero)return null;
        if(_lease.Preemption.IsCancellationRequested) {Dispose();return null;}
        if( !GpuWorkloadAdmission.Shared.NativeGpuAllowed ||
            first.Length!=512*288 || second.Length!=first.Length) return null;
        using var watchdog=Watchdog("predict");
        int status=_predict(_handle,first,second,first.Length,(float)x,(float)y,out var dx,out var dy);
        if(status<0) {
            _failed=true;
            GpuWorkloadAdmission.Shared.TrackActiveRetirement(Task.FromException(new InvalidOperationException("Native tracking failed or timed out.")));
            Dispose();
        }
        return status==0 && float.IsFinite(dx) && float.IsFinite(dy) ? (x+dx,y+dy) : null;
    }

    public void Dispose()
    {
        if(_handle==IntPtr.Zero && _module==IntPtr.Zero)return;
        try {
            using var watchdog=Watchdog("close");
            if(_handle!=IntPtr.Zero) { _close(_handle); _handle=IntPtr.Zero; }
            if(_module!=IntPtr.Zero) { NativeLibrary.Free(_module); _module=IntPtr.Zero; }
        } finally {_lease.Dispose();}
    }
}
