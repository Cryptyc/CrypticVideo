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
    private NativeOpticalFlowTracker(IntPtr module, IntPtr handle, Predict predict, Close close)
        => (_module, _handle, _predict, _close) = (module, handle, predict, close);

    internal static NativeOpticalFlowTracker? TryOpen()
    {
        if (!OperatingSystem.IsWindows() || !GpuOpticalFlowTiming.Enabled ||
            !GpuWorkloadAdmission.Shared.NativeGpuAllowed || !NativeGpuDecoder.IsInstalled) return null;
        IntPtr module=IntPtr.Zero;
        try
        {
            module=NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory,"gpu-native","CrypticVideo.GpuDecode.dll"));
            T Get<T>(string symbol) where T:Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module,symbol));
            var predict=Get<Predict>("cv_flow_tracker_predict");
            var close=Get<Close>("cv_flow_tracker_close");
            var handle=Get<Open>("cv_flow_tracker_open")();
            if(handle!=IntPtr.Zero) return new(module,handle,predict,close);
        }
        catch(Exception e) when(e is DllNotFoundException or EntryPointNotFoundException or
            BadImageFormatException or NotSupportedException) {}
        if(module!=IntPtr.Zero)NativeLibrary.Free(module);
        return null;
    }

    internal (double X,double Y)? Seed(byte[] first,byte[] second,double x,double y)
    {
        if(_failed || _handle==IntPtr.Zero || !GpuWorkloadAdmission.Shared.NativeGpuAllowed ||
            first.Length!=512*288 || second.Length!=first.Length) return null;
        int status=_predict(_handle,first,second,first.Length,(float)x,(float)y,out var dx,out var dy);
        if(status<0)_failed=true;
        return status==0 && float.IsFinite(dx) && float.IsFinite(dy) ? (x+dx,y+dy) : null;
    }

    public void Dispose()
    {
        if(_handle!=IntPtr.Zero) { _close(_handle); _handle=IntPtr.Zero; }
        if(_module!=IntPtr.Zero) { NativeLibrary.Free(_module); _module=IntPtr.Zero; }
    }
}
