using System.Runtime.InteropServices;
using CrypticVideo.Services;

namespace CrypticVideo.Services;

/// <summary>
/// Phase 3 optional native FFmpeg 9/D3D11VA decoder. The bridge is loaded
/// ONLY from CrypticVideo's private gpu-native directory. A missing module,
/// disabled driver, unsupported codec or ABI mismatch never prevents the
/// existing FFmpeg timeline renderer from starting.
/// </summary>
internal sealed class NativeGpuDecoder : IDisposable
{
    private readonly Api _api;
    private IntPtr _handle;
    public int OutputWidth { get; }
    public int OutputHeight { get; }
    public const int MaximumSurfaces = 3;

    internal sealed record DecodedFrame(int Slot, double SourceTime,
        int BitDepth);
    internal enum DecodeStatus { Success, Busy, Unsupported }

    private NativeGpuDecoder(Api api, IntPtr handle, int width, int height)
    {
        _api = api;
        _handle = handle;
        OutputWidth = width;
        OutputHeight = height;
    }

    public static bool IsInstalled => OperatingSystem.IsWindows() &&
        File.Exists(Path.Combine(AppContext.BaseDirectory, "gpu-native",
            "CrypticVideo.GpuDecode.dll")) &&
        File.Exists(Path.Combine(AppContext.BaseDirectory, "gpu-native",
            "avcodec-63.dll")) &&
        File.Exists(Path.Combine(AppContext.BaseDirectory, "gpu-native",
            "FFMPEG_GPU_SHARED_VERSION.txt"));

    public static NativeGpuDecoder Open(string path, int width, int height)
    {
        GpuWorkloadAdmission.Shared.RequireNativeGpu();
        if (!OperatingSystem.IsWindows() || !IsInstalled)
            throw new NotSupportedException(
                "Native GPU decoder is not installed. Run scripts/Build-GpuDecoder.ps1 " +
                "to install the pinned FFmpeg 9 shared libraries and native D3D11 bridge.");
        // FFmpeg library reads are synchronous inside the native worker.
        // For this opt-in path avoid potentially unbounded NAS/UNC stalls;
        // the existing FFmpeg subprocess has cancellable I/O and remains
        // the supported renderer for remote media.
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new NotSupportedException(
                "Use the existing FFmpeg compositor for network-share sources.");
        if (!File.Exists(path) || width < 2 || height < 2 ||
            width > 1920 || height > 1080 ||
            (width & 1) != 0 || (height & 1) != 0)
            throw new ArgumentException(
                "The native D3D11 decoder requires local video and bounded even output dimensions.");

        var api = Api.Load();
        if (api.Abi() != 3)
            throw new NotSupportedException("Native D3D11 decoder ABI mismatch. Rebuild Phase 3.");
        var status = api.Open(path, width, height, out var handle);
        if (status != 0 || handle == IntPtr.Zero)
            throw new InvalidOperationException(
                "Native FFmpeg D3D11VA could not open the clip: " +
                api.ErrorMessage(IntPtr.Zero));
        if (api.SurfaceCount(handle) != MaximumSurfaces)
        {
            api.Close(handle);
            throw new InvalidOperationException("Native GPU surface pool size mismatch.");
        }
        return new NativeGpuDecoder(api, handle, width, height);
    }

    /// <summary>
    /// Called by ONE background decoding worker at a time. The caller owns
    /// pool slot scheduling and must wait for Avalonia's present task to
    /// complete before reusing a slot. The native decoder never downloads
    /// pixel bytes into managed memory.
    /// </summary>
    public DecodeStatus Decode(double sourceTime, int slot,
        out DecodedFrame? result)
    {
        result = null;
        if (_handle == IntPtr.Zero)
            throw new ObjectDisposedException(nameof(NativeGpuDecoder));
        if (slot < 0 || slot >= MaximumSurfaces)
            throw new ArgumentOutOfRangeException(nameof(slot));
        var code = _api.Decode(_handle, sourceTime, slot,
            out var pts, out var depth);
        if (code == 1) return DecodeStatus.Busy;
        if (code != 0)
            throw new InvalidOperationException(
                "Persistent D3D11VA decode failed: " + _api.ErrorMessage(_handle));
        if (depth is not (8 or 10))
            throw new InvalidOperationException(
                "Native GPU converter returned an unknown bit depth.");
        result = new DecodedFrame(slot, pts, depth);
        return DecodeStatus.Success;
    }

    public IntPtr SharedHandle(int slot)
    {
        if (_handle == IntPtr.Zero)
            throw new ObjectDisposedException(nameof(NativeGpuDecoder));
        if (slot < 0 || slot >= MaximumSurfaces)
            throw new ArgumentOutOfRangeException(nameof(slot));
        var handle = _api.SharedHandle(_handle, slot);
        if (handle == IntPtr.Zero)
            throw new InvalidOperationException("D3D11 shared texture handle unavailable.");
        // Borrowed IDXGIResource handle; DO NOT CloseHandle it.
        return handle;
    }

    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (handle != IntPtr.Zero) _api.Close(handle);
    }

    // The app already has FFmpeg statically installed for its subprocess
    // compositor. Do NOT use that incompatible executable to resolve C API
    // functions; the native DLL loads only the private pinned shared SDK.
    private sealed class Api
    {
        private const string Module = "CrypticVideo.GpuDecode.dll";
        private static readonly Lazy<Api> Instance =
            new(LoadOnce, LazyThreadSafetyMode.ExecutionAndPublication);
        private readonly IntPtr _module;
        private readonly AbiFn _abi;
        private readonly OpenFn _open;
        private readonly DecodeFn _decode;
        private readonly SharedHandleFn _sharedHandle;
        private readonly ErrorFn _error;
        private readonly CountFn _count;
        private readonly CloseFn _close;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint AbiFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate int OpenFn([MarshalAs(UnmanagedType.LPWStr)] string path,
            int width, int height, out IntPtr decoder);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int DecodeFn(IntPtr decoder, double seconds, int slot,
            out double pts, out int bitDepth);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr SharedHandleFn(IntPtr decoder, int slot);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr ErrorFn(IntPtr decoder);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int CountFn(IntPtr decoder);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void CloseFn(IntPtr decoder);

        private Api(IntPtr module)
        {
            _module = module;
            T Export<T>(string name) where T : Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(
                    NativeLibrary.GetExport(module, name));
            _abi = Export<AbiFn>("cv_gpu_abi");
            _open = Export<OpenFn>("cv_gpu_open");
            _decode = Export<DecodeFn>("cv_gpu_decode");
            _sharedHandle = Export<SharedHandleFn>("cv_gpu_shared_handle");
            _error = Export<ErrorFn>("cv_gpu_error");
            _count = Export<CountFn>("cv_gpu_surface_count");
            _close = Export<CloseFn>("cv_gpu_close");
        }

        private static Api LoadOnce()
        {
            var path = Path.Combine(AppContext.BaseDirectory, "gpu-native", Module);
            // Runtime resolver loads the DLL from an exact path; the module's
            // own LoadLibraryExW resolves FFmpeg DLL dependencies exclusively
            // from that same directory with DLL_LOAD_DIR.
            var module = NativeLibrary.Load(path);
            try { return new Api(module); }
            catch
            {
                NativeLibrary.Free(module);
                throw;
            }
        }
        public static Api Load() => Instance.Value;
        public uint Abi() => _abi();
        public int Open(string path, int width, int height, out IntPtr decoder) =>
            _open(path, width, height, out decoder);
        public int Decode(IntPtr decoder, double time, int slot,
            out double pts, out int bits) =>
            _decode(decoder, time, slot, out pts, out bits);
        public IntPtr SharedHandle(IntPtr decoder, int slot) =>
            _sharedHandle(decoder, slot);
        public string ErrorMessage(IntPtr decoder) =>
            Marshal.PtrToStringUni(_error(decoder)) ?? "Unknown FFmpeg/D3D11 error.";
        public int SurfaceCount(IntPtr decoder) => _count(decoder);
        public void Close(IntPtr decoder) => _close(decoder);
    }
}
