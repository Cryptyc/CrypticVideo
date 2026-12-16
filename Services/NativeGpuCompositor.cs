using System.Runtime.InteropServices;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Managed binding to Phase 4 HLSL renderer. The bridge is in the same
/// optional app-private DLL as Phase 3's FFmpeg D3D11VA decoder and uses
/// a fixed 3-output texture pool. No media pixels cross this ABI.
/// </summary>
internal sealed class NativeGpuCompositor : IDisposable
{
    private IntPtr _handle;
    private readonly Api _api;
    private string[] _sourcePaths;
    private IDisposable? _qualifiedSourceLease;
    public const int MaximumSurfaces = 3;

    public enum FrameStatus { Presented, Busy }

    internal static string InspectDisplay(IntPtr window)
    {
        if (!OperatingSystem.IsWindows() || window == IntPtr.Zero ||
            !NativeGpuDecoder.IsInstalled) return "DXGI display information unavailable.";
        try { return Api.Current.InspectDisplay(window); }
        catch (Exception ex) when (ex is NotSupportedException or
            DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        { return "DXGI display information unavailable; rebuild the optional native DLL."; }
    }
    internal void OpenHdrWindow(IntPtr window, int peak, int cll, int fall) => _api.OpenHdrWindow(_handle,window,peak,cll,fall);
    internal bool ValidateHdrDisplay() => _api.ValidateHdrDisplay(_handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int HdrMayPresent();
    internal bool PresentHdr(int slot) => _api.PresentHdr(_handle,slot);
    internal bool PresentHdrChecked(int slot,HdrMayPresent valid) => _api.PresentHdrChecked(_handle,slot,valid);
    internal void SetHdrDisplayPolicy(bool referencePq,int peak) => _api.SetHdrDisplayPolicy(_handle,referencePq,peak);
    internal void RequestScopes(bool enabled) => _api.RequestScopes(_handle, enabled);
    internal ColorScopeSample? ReadScopes()
    {
        if (!_api.HasScopes) return null;
        var bins = new int[ColorScopeAnalyzer.NativeWordCount];
        using var pin = new PinnedArray<int>(bins);
        return _api.ReadScopes(_handle, pin.Pointer, bins.Length)
            ? ColorScopeAnalyzer.FromNativeBins(bins) : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct FrameMetrics
    {
        public readonly double GpuMs;
        public readonly double DecodeMs;
        public readonly ulong UsageBytes;
        public readonly ulong BudgetBytes;

        public FrameMetrics(double gpuMs, double decodeMs,
            ulong usageBytes, ulong budgetBytes)
        {
            GpuMs = gpuMs;
            DecodeMs = decodeMs;
            UsageBytes = usageBytes;
            BudgetBytes = budgetBytes;
        }
        public static FrameMetrics Unavailable => new(-1, -1, 0, 0);
        public bool HasGpuTiming => double.IsFinite(GpuMs) && GpuMs >= 0;
        public double? MemoryRatio => BudgetBytes == 0 ? null :
            (double)UsageBytes / BudgetBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct MaskCacheStats
    {
        public readonly ulong Hits,Misses,GeometryBytes,HeaderBytes,RasterBytes,DirectDraws;
    }

    internal MaskCacheStats? ReadMaskCacheStats() =>
        _handle==IntPtr.Zero?null:_api.MaskStats(_handle);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct IncrementalCacheStats
    {
        public readonly ulong FramesWithReuse, StagesReused, CheckpointsWritten, ResidentBytes, Evictions;
        public readonly ulong EffectHits, EffectWrites, EffectResidentBytes, EffectEvictions;
    }

    internal IncrementalCacheStats? ReadIncrementalCacheStats() =>
        _handle == IntPtr.Zero ? null : _api.IncrementalStats(_handle);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct ScrubCacheStats
    {
        public readonly ulong PrefixHits, FinalHits, Writes, Evictions, ResidentBytes;
    }

    internal ScrubCacheStats? ReadScrubCacheStats() =>
        _handle == IntPtr.Zero ? null : _api.ScrubStats(_handle);

    internal void SetScrubCache(bool enabled)
    {
        if (_handle == IntPtr.Zero)
            throw new ObjectDisposedException(nameof(NativeGpuCompositor));
        _api.SetScrubCache(_handle, enabled);
    }

    // Called by the same single worker as Render, before returning to UI.
    internal FrameMetrics ReadMetrics() =>
        _handle == IntPtr.Zero ? FrameMetrics.Unavailable :
            _api.Metrics(_handle);

    internal void ReadFlowWitnesses(byte[] output)
    {
        if(output.Length!=FlowParityWitnesses.WireBytes || _api.FlowWitnesses(_handle,output)!=0)
            throw new InvalidOperationException("Native flow witness read failed.");
    }

    internal sealed record AdapterIdentity(string Description, uint VendorId, uint DeviceId, string? DxgiDriverVersion);
    internal AdapterIdentity? ReadAdapterIdentity() =>
        _handle == IntPtr.Zero ? null : _api.AdapterIdentityOf(_handle);

    internal double? ReadInputWaitMs() =>
        _handle == IntPtr.Zero ? null : _api.InputWaitMs(_handle);

    private NativeGpuCompositor(IntPtr handle, Api api, IReadOnlyList<string> paths)
    {
        _handle = handle;
        _api = api;
        _sourcePaths = paths.ToArray();
    }

    internal bool SupportsStillRebinding => !_sourcePaths.Any(NativeMotionResidentPlan.IsMarker) && _api.SupportsStillRebinding;

    // The render worker applies exactly the source snapshot associated
    // with its evaluated uniforms, never the mutable current UI plan.
    internal bool SupportsRollingRebinding => !_sourcePaths.Any(NativeMotionResidentPlan.IsMarker) && _api.SupportsRollingRebinding;

    internal sealed class DecoderReservation : IDisposable
    {
        private readonly Api _api;
        private IntPtr _handle;
        internal IntPtr Handle => _handle;
        private DecoderReservation(Api api, IntPtr handle) { _api = api; _handle = handle; }
        internal static DecoderReservation Open(int width, int height)
        {
            GpuWorkloadAdmission.Shared.RequireNativeGpu();
            var api = Api.Current;
            var handle = api.OpenReservation(width, height);
            if (handle == IntPtr.Zero) throw new InvalidOperationException("Cannot create native decoder reservation.");
            return new DecoderReservation(api, handle);
        }
        internal void Prepare(string path, double time, bool strict)
        {
            if (_handle == IntPtr.Zero) throw new ObjectDisposedException(nameof(DecoderReservation));
            GpuWorkloadAdmission.Shared.RequireNativeGpu();
            _api.AddReservation(_handle, path, time, strict);
        }
        public void Dispose() => DisposeUnpooled();
        internal void DisposeUnpooled()
        {
            var handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
            if (handle != IntPtr.Zero) _api.CloseReservation(handle);
        }
    }

    internal int ApplySourcePaths(IReadOnlyList<string> paths, bool rolling = false,
        NativeGpuCompositor? prepared = null, DecoderReservation? reservation = null)
    {
        if (_handle == IntPtr.Zero)
            throw new ObjectDisposedException(nameof(NativeGpuCompositor));
        if (_sourcePaths.Any(NativeMotionResidentPlan.IsMarker) || paths.Any(NativeMotionResidentPlan.IsMarker))
        {
            if (prepared is null && reservation is null &&
                _sourcePaths.SequenceEqual(paths, StringComparer.OrdinalIgnoreCase)) return 0;
            throw new NotSupportedException("Resident group bindings require a new compositor.");
        }
        if (rolling)
        {
            if (prepared is null && reservation is null &&
                _sourcePaths.SequenceEqual(paths, StringComparer.OrdinalIgnoreCase)) return 0;
            int transferred = _api.RebindSources(_handle, paths, prepared?._handle ?? IntPtr.Zero,
                reservation?.Handle ?? IntPtr.Zero);
            if (transferred < 0)
                throw new InvalidOperationException("Native rolling source rebind failed: " + _api.Error(_handle));
            _sourcePaths = paths.ToArray();
            RendererProfiler.Observe("Rolling decoder reservations transferred", transferred);
            return transferred;
        }
        if (paths.Count != _sourcePaths.Length)
            throw new InvalidOperationException("GPU source topology changed.");
        for (var i = 0; i < paths.Count; i++)
        {
            if (string.Equals(_sourcePaths[i], paths[i], StringComparison.OrdinalIgnoreCase))
                continue;
            if (!_api.ReplaceStill(_handle, i, paths[i]))
                throw new InvalidOperationException("Native GPU still replacement failed: " + _api.Error(_handle));
            _sourcePaths[i] = paths[i];
        }
        return 0;
    }

    public static NativeGpuCompositor Open(GpuCompositePlan plan, int width,
        int height) => OpenPaths(plan.SourcePaths, width, height, (int)plan.NativeHdrProfile);

    internal static NativeGpuCompositor OpenHdrMonitor(GpuCompositePlan plan, int width, int height,
        CancellationToken token = default)
    {
        if (plan.NativeHdrProfile is not (VideoColourSpace.Rec2020Pq or VideoColourSpace.Rec2020Hlg) ||
            plan.Layers.Any(layer => !layer.IsAdjustment && layer.MotionRole != 1 && layer.DeliveryGeometry is null))
            throw new NotSupportedException("Unified HDR monitoring requires an original HDR delivery-raster plan.");
        var rasters = plan.Layers.SelectMany(layer => new[]
        {
            layer.DeliveryGeometry?.RasterWidth ?? 0, layer.DeliveryGeometry?.RasterHeight ?? 0
        }).ToArray();
        var colour=plan.Graph.Snapshot.ColourSettings ?? new ColourManagementSettings();
        if(!plan.HasResidentMotion)
            return OpenPaths(plan.SourcePaths,width,height,(int)plan.NativeHdrProfile,
                deliveryRasters:rasters,hdrSourceProfiles:plan.HdrSourceProfiles(),
                hdrPeakNits:colour.HdrPeakNits,sdrWhiteNits:colour.SdrWhiteNits);
        NativeMotionHdrQualification.ValidateAdmission(plan,width,height);
        var lease=new NativeGpuExportService.SourceReadLease(plan.Graph.Snapshot,token);
        NativeGpuCompositor? native=null;
        try
        {
            native=OpenPaths(plan.SourcePaths,width,height,(int)plan.NativeHdrProfile,
                deliveryRasters:rasters,hdrSourceProfiles:plan.HdrSourceProfiles(),
                hdrPeakNits:colour.HdrPeakNits,sdrWhiteNits:colour.SdrWhiteNits);
            NativeMotionHdrQualification.ProveAsync(native,plan,width,height,token).GetAwaiter().GetResult();
            native._qualifiedSourceLease=lease;
            return native;
        }
        catch
        {
            try { native?.DisposeUnpooled(); }
            finally { lease.Dispose(); }
            throw;
        }
    }

    // The isolated export worker receives only source paths and evaluated
    // frame uniforms, not a live project or serialized render graph.
    internal static NativeGpuCompositor OpenPaths(IReadOnlyList<string> paths,
        int width, int height, int hdrProfile = 0, bool transparent = false,
        int[]? deliveryRasters = null, int[]? hdrSourceProfiles = null,
        int hdrPeakNits = 1000, int sdrWhiteNits = 203)
    {
        if (hdrSourceProfiles is not null &&
            (hdrProfile is not (1 or 2) || deliveryRasters is null ||
             hdrSourceProfiles.Length != paths.Count || hdrSourceProfiles.Any(p=>p is < 0 or > 2) ||
             hdrPeakNits is < 400 or > 10000 || sdrWhiteNits is < 80 or > 300))
            throw new ArgumentException("Invalid native HDR source colour contract.", nameof(hdrSourceProfiles));
        if (deliveryRasters is not null && ((transparent && (hdrSourceProfiles is null || paths.Count!=1)) || deliveryRasters.Length != paths.Count * 2))
            throw new ArgumentException("Invalid delivery raster table.", nameof(deliveryRasters));
        using var nativeFrame=GpuWorkloadAdmission.Shared.EnterNativeFrame();
        if (!NativeGpuDecoder.IsInstalled)
            throw new NotSupportedException(
                "The optional native FFmpeg 9 D3D11VA library is not installed. " +
                "Build with -p:BuildNativeGpuDecoder=true on Windows.");
        if (paths.Count is < 1 or > GpuCompositePlan.MaximumStages)
            throw new ArgumentOutOfRangeException(nameof(paths));
        if (!OperatingSystem.IsWindows() || width < 2 || height < 2 ||
            width > HighFidelityPreviewPolicy.MaximumWidth ||
            height > HighFidelityPreviewPolicy.MaximumHeight || (width & 1) != 0 ||
            (height & 1) != 0)
            throw new NotSupportedException(
                "Native D3D11 compositing requires Windows and even ≤3840×2160 output.");
        if (Marshal.SizeOf<GpuLayerConstants>() != GpuLayerConstants.AbiBytes)
            throw new InvalidOperationException(
                "GPU HLSL constant layout does not match the native ABI.");

        // Api checks the ABI before binding the remaining exports.
        var api = Api.Current;

        // Explicit UTF-16 argv array. The native API copies no pointer after
        // return; allocate/unwind every string even when an opener fails.
        var strings = new List<IntPtr>(paths.Count);
        IntPtr pointerArray = IntPtr.Zero;
        try
        {
            foreach (var path in paths)
                strings.Add(Marshal.StringToHGlobalUni(path));
            pointerArray = Marshal.AllocHGlobal(IntPtr.Size * strings.Count);
            Marshal.Copy(strings.ToArray(), 0, pointerArray, strings.Count);
            using var rasterPin = deliveryRasters is null ? null : new PinnedArray<int>(deliveryRasters);
            using var profilePin = hdrSourceProfiles is null ? null : new PinnedArray<int>(hdrSourceProfiles);
            var result = api.Open(pointerArray, strings.Count, width, height, hdrProfile,
                out var handle, transparent, rasterPin?.Pointer ?? IntPtr.Zero,
                profilePin?.Pointer ?? IntPtr.Zero, hdrPeakNits, sdrWhiteNits);
            if (result != 0 || handle == IntPtr.Zero)
                throw new NotSupportedException(
                    "Native GPU compositor could not initialise. It needs a " +
                    "D3D11 feature-level 11 GPU able to share all decoder textures. " + api.Error(IntPtr.Zero));
            if (api.SurfaceCount(handle) != MaximumSurfaces)
            {
                api.Close(handle);
                throw new InvalidOperationException(
                    "Native compositing output pool does not contain three textures.");
            }
            return new NativeGpuCompositor(handle, api, paths);
        }
        finally
        {
            foreach (var ptr in strings) Marshal.FreeHGlobal(ptr);
            if (pointerArray != IntPtr.Zero)
                Marshal.FreeHGlobal(pointerArray);
        }
    }

    /// <summary>
    /// Called by one background worker at a time. Do not resubmit an output
    /// slot until its corresponding Avalonia UpdateWithKeyedMutexAsync
    /// completes. Busy means keep existing software frame, never allocate.
    /// </summary>
    public FrameStatus Render(double[] sourceTimes,
        GpuLayerConstants[] layers, int slot, out int activeLayers)
    {
        if (_handle == IntPtr.Zero)
            throw new ObjectDisposedException(nameof(NativeGpuCompositor));
        if (sourceTimes.Length != layers.Length ||
            sourceTimes.Length is < 1 or > GpuCompositePlan.MaximumStages ||
            slot is < 0 or >= MaximumSurfaces)
            throw new ArgumentException(
                "Invalid Phase 5 compositing stage count, parameters or output slot.");
        using var nativeFrame=GpuWorkloadAdmission.Shared.EnterNativeFrame();
        using var times = new PinnedArray<double>(sourceTimes);
        using var constants = new PinnedArray<GpuLayerConstants>(layers);
        var dense=GpuDenseMaskFrame.Get(layers,sourceTimes);
        int status;
        if(dense is null)
            status=_api.Render(_handle,times.Pointer,constants.Pointer,slot,out activeLayers);
        else
        {
            _api.RequireDenseMasks();
            var planes=dense.Pack();
            using var pinned=new PinnedArray<ushort>(planes);
            status=_api.RenderDense(_handle,times.Pointer,constants.Pointer,layers.Length,
                pinned.Pointer,dense.Count,planes.Length,slot,out activeLayers);
        }
        if (status == 1) return FrameStatus.Busy;
        if (status != 0)
            throw new InvalidOperationException(
                "D3D11 HLSL GPU compositing failed: " + _api.Error(_handle));
        if(RendererProfiler.Enabled && ReadMaskCacheStats() is { } masks)
        {
            RendererProfiler.Observe("GPU mask cache hits (session)",masks.Hits);
            RendererProfiler.Observe("GPU mask raster misses (session)",masks.Misses);
            RendererProfiler.Observe("GPU mask geometry upload bytes (session)",masks.GeometryBytes);
            RendererProfiler.Observe("GPU mask header upload bytes (session)",masks.HeaderBytes);
            RendererProfiler.Observe("GPU mask resident bytes",masks.RasterBytes);
        }
        if (RendererProfiler.Enabled && ReadIncrementalCacheStats() is { } graph)
        {
            RendererProfiler.Observe("GPU graph frames with prefix reuse (session)", graph.FramesWithReuse);
            RendererProfiler.Observe("GPU graph stages reused (session)", graph.StagesReused);
            RendererProfiler.Observe("GPU graph checkpoints written (session)", graph.CheckpointsWritten);
            RendererProfiler.Observe("GPU graph resident prefix bytes", graph.ResidentBytes);
            RendererProfiler.Observe("GPU graph prefix evictions (session)", graph.Evictions);
            RendererProfiler.Observe("GPU graph independent effect hits (session)", graph.EffectHits);
            RendererProfiler.Observe("GPU graph independent effect writes (session)", graph.EffectWrites);
            RendererProfiler.Observe("GPU graph resident effect bytes", graph.EffectResidentBytes);
            RendererProfiler.Observe("GPU graph effect evictions (session)", graph.EffectEvictions);
        }
        if (RendererProfiler.Enabled && ReadScrubCacheStats() is { } scrub)
        {
            RendererProfiler.Observe("GPU scrub history prefix hits (session)", scrub.PrefixHits);
            RendererProfiler.Observe("GPU scrub history final hits (session)", scrub.FinalHits);
            RendererProfiler.Observe("GPU scrub history writes (session)", scrub.Writes);
            RendererProfiler.Observe("GPU scrub history evictions (session)", scrub.Evictions);
            RendererProfiler.Observe("GPU scrub history resident bytes", scrub.ResidentBytes);
        }
        return FrameStatus.Presented;
    }

    /// <summary>Return a rendered but superseded GPU frame to its output
    /// pool without importing it into Avalonia. The native ABI has supported
    /// this keyed-mutex 1→0 discard since the live-update renderer; no
    /// staging texture or CPU pixel copy is needed.</summary>
    public void DiscardFrame(int slot)
    {
        if (_handle == IntPtr.Zero)
            throw new ObjectDisposedException(nameof(NativeGpuCompositor));
        if (slot is < 0 or >= MaximumSurfaces)
            throw new ArgumentOutOfRangeException(nameof(slot));
        if (_api.Discard(_handle, slot) != 0)
            throw new InvalidOperationException(
                "Native scrub frame discard failed: " + _api.Error(_handle));
    }

    /// <summary>BGRA readback for independent parity and offline lossless
    /// pre-render workers only, never the live GPU-first surface.
    /// The native code consumes mutex key 1
    /// and restores 0 even if staging allocation or mapping fails.</summary>
    public byte[] CaptureFrame(int slot, int width, int height) =>
        CaptureCore(slot, width, height, retainForPng: false);

    // Native qualification reads the very texture that the encoder will
    // consume next, not a separately rendered approximation.
    internal byte[] CaptureFrameForPngTest(int slot, int width, int height) =>
        CaptureCore(slot, width, height, retainForPng: true);

    private byte[] CaptureCore(int slot, int width, int height, bool retainForPng)
    {
        if (_handle == IntPtr.Zero)
            throw new ObjectDisposedException(nameof(NativeGpuCompositor));
        if (slot is < 0 or >= MaximumSurfaces ||
            width is < 2 or > HighFidelityPreviewPolicy.MaximumWidth ||
            height is < 2 or > HighFidelityPreviewPolicy.MaximumHeight)
            throw new ArgumentOutOfRangeException(nameof(slot));
        var pixels = new byte[checked(width * height * 4)];
        using var pin = new PinnedArray<byte>(pixels);
        if (_api.Capture(_handle, slot, pin.Pointer, pixels.Length, retainForPng) != 0)
            throw new InvalidOperationException(
                "GPU parity capture failed: " + _api.Error(_handle));
        return pixels;
    }

    internal void CaptureHdrSignalFrame(int slot,byte[] packed10)
    {
        if(_handle==IntPtr.Zero)throw new ObjectDisposedException(nameof(NativeGpuCompositor));
        if(slot is <0 or >=MaximumSurfaces || packed10.Length==0 || packed10.Length%4!=0)
            throw new ArgumentException("Invalid packed HDR signal capture.");
        using var pin=new PinnedArray<byte>(packed10);
        if(_api.CaptureHdrSignal(_handle,slot,pin.Pointer,packed10.Length)!=0)
            throw new InvalidOperationException("HDR signal capture failed: "+_api.Error(_handle));
    }

    internal void CaptureHdrAlphaFrame(int slot,byte[] rgba16)
    {
        if (_handle==IntPtr.Zero) throw new ObjectDisposedException(nameof(NativeGpuCompositor));
        if (slot is < 0 or >= MaximumSurfaces || rgba16.Length==0 || rgba16.Length%8!=0)
            throw new ArgumentException("Invalid RGBA16 capture buffer.");
        using var pin=new PinnedArray<byte>(rgba16);
        if(_api.CaptureHdrAlpha(_handle,slot,pin.Pointer,rgba16.Length)!=0)
            throw new InvalidOperationException("HDR alpha capture failed: "+_api.Error(_handle));
    }

    internal static int MaximumPngPacket(int width, int height) =>
        checked((3 + (9 * (4 * width + 1) + 80 + 31) / 32) * height * 4 + 128);

    internal void BeginPngEncoding()
    {
        if (_handle == IntPtr.Zero) throw new ObjectDisposedException(nameof(NativeGpuCompositor));
        _api.BeginPng(_handle);
    }

    internal int EncodePngPacket(int slot, byte[] packet)
    {
        if (_handle == IntPtr.Zero) throw new ObjectDisposedException(nameof(NativeGpuCompositor));
        using var pin = new PinnedArray<byte>(packet);
        return _api.EncodePng(_handle, slot, pin.Pointer, packet.Length);
    }

    // Additive export binding. ABI-8 preview DLLs without export stay usable and
    // simply cannot enter the opt-in native export path.
    internal void BeginExport(string path, bool hevc, int rateNumerator,
        int rateDenominator, int bitrateKbps,int hdrProfile=0,int cll=0,int fall=0)
        => BeginExport(path, hevc ? ExportVideoCodec.Hevc : ExportVideoCodec.H264,
            rateNumerator, rateDenominator, bitrateKbps, hdrProfile, cll, fall);

    internal void BeginExport(string path, ExportVideoCodec codec, int rateNumerator,
        int rateDenominator, int bitrateKbps, int hdrProfile=0, int cll=0, int fall=0)
    {
        if (_handle == IntPtr.Zero)
            throw new ObjectDisposedException(nameof(NativeGpuCompositor));
        _api.BeginExport(_handle, path, codec, rateNumerator, rateDenominator, bitrateKbps,hdrProfile,cll,fall);
    }

    internal void EncodeExportFrame(int slot, long index)
    {
        if (_handle == IntPtr.Zero)
            throw new ObjectDisposedException(nameof(NativeGpuCompositor));
        _api.EncodeExportFrame(_handle, slot, index);
    }

    internal void FinishExport(long count)
    {
        if (_handle == IntPtr.Zero)
            throw new ObjectDisposedException(nameof(NativeGpuCompositor));
        _api.FinishExport(_handle, count);
    }

    public IntPtr SharedHandle(int slot)
    {
        if (_handle == IntPtr.Zero)
            throw new ObjectDisposedException(nameof(NativeGpuCompositor));
        if (slot is < 0 or >= MaximumSurfaces)
            throw new ArgumentOutOfRangeException(nameof(slot));
        var shared = _api.SharedHandle(_handle, slot);
        if (shared == IntPtr.Zero)
            throw new InvalidOperationException(
                "GPU composed frame is not exported as a keyed DXGI texture.");
        return shared;
    }

    public void Dispose() => Dispose(discardDecoders: false);

    internal void Dispose(bool discardDecoders)
    {
        var handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        try
        {
            if (discardDecoders) _api.TrimPool(clear: true);
            if (handle != IntPtr.Zero) _api.Close(handle);
        }
        finally { Interlocked.Exchange(ref _qualifiedSourceLease,null)?.Dispose(); }
    }

    internal void DisposeUnpooled()
    {
        var handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        try { if (handle != IntPtr.Zero) _api.CloseUnpooled(handle); }
        finally { Interlocked.Exchange(ref _qualifiedSourceLease,null)?.Dispose(); }
    }

    internal static void ClearDecoderPool() => Api.ClearLoadedPool();

    internal static string DecoderPoolDiagnostics => Api.LoadedPoolDiagnostics;

    internal ulong TrimPausedResources()
    {
        if (_handle == IntPtr.Zero) return 0;
        return _api.TrimPaused(_handle);
    }

    private sealed class PinnedArray<T> : IDisposable where T : struct
    {
        private GCHandle _pin;
        public IntPtr Pointer => _pin.AddrOfPinnedObject();
        public PinnedArray(T[] array) =>
            _pin = GCHandle.Alloc(array, GCHandleType.Pinned);
        public void Dispose()
        {
            if (_pin.IsAllocated) _pin.Free();
        }
    }

    private sealed class Api
    {
        private const uint ExpectedAbi = 31;
        private static readonly Lazy<Api> Loader =
            new(OpenExports, LazyThreadSafetyMode.ExecutionAndPublication);
        private readonly AbiDelegate _abi;
        private readonly OpenDelegate _open;
        private readonly OpenDelegate? _openAlpha;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int HdrOpenDelegate(IntPtr paths,int count,int width,int height,int profile,out IntPtr handle);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int HdrWindowDelegate(IntPtr handle,IntPtr window,int peak,int cll,int fall);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int HdrPresentDelegate(IntPtr handle,int slot);
        private readonly HdrOpenDelegate? _hdrOpen;
        private readonly HdrWindowDelegate? _hdrWindow;
        private readonly HdrPresentDelegate? _hdrPresent;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int HdrPresentCheckedDelegate(IntPtr handle,int slot,HdrMayPresent valid);
        private readonly HdrPresentCheckedDelegate? _hdrPresentChecked;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int HdrDisplayPolicyDelegate(IntPtr handle,int referencePq,int peak);
        private readonly HdrDisplayPolicyDelegate? _hdrDisplayPolicy;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int HdrValidateDelegate(IntPtr handle);
        private readonly HdrValidateDelegate? _hdrValidate;
        private readonly FrameDelegate _frame;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int DenseFrameDelegate(IntPtr handle,IntPtr times,IntPtr parameters,int stages,
            IntPtr alpha,int slices,int samples,int slot,out int active);
        private readonly DenseFrameDelegate? _denseFrame;
        internal void RequireDenseMasks()
        {
            if(_denseFrame is null)throw new NotSupportedException("Rebuild the native GPU DLL for dense AI masks.");
        }
        internal int RenderDense(IntPtr handle,IntPtr times,IntPtr parameters,int stages,
            IntPtr alpha,int slices,int samples,int slot,out int active)
        {
            RequireDenseMasks();
            return _denseFrame!(handle,times,parameters,stages,alpha,slices,samples,slot,out active);
        }
        private readonly DiscardDelegate _discard;
        private readonly CaptureDelegate _capture;
        private readonly CaptureDelegate? _captureForPngTest;
        private readonly SharedDelegate _shared;
        private readonly CountDelegate _count;
        private readonly ErrorDelegate _error;
        private readonly CloseDelegate _close;
        private readonly CloseDelegate? _closeUnpooled;
        private readonly ExportOpenDelegate? _exportOpen;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int DeliveryOpenDelegate(IntPtr paths, int count, int width, int height,
            int hdrProfile, IntPtr rasters, out IntPtr handle);
        private readonly DeliveryOpenDelegate? _deliveryOpen;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int HdrDeliveryOpenDelegate(IntPtr paths,int count,int width,int height,
            int hdrProfile,IntPtr rasters,IntPtr profiles,int peak,int white,out IntPtr handle);
        private readonly HdrDeliveryOpenDelegate? _hdrDeliveryOpen, _hdrAlphaOpen;
        private readonly CaptureDelegate? _hdrAlphaCapture, _hdrSignalCapture;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl,CharSet=CharSet.Unicode)]
        private delegate int HdrExportOpenDelegate(IntPtr handle,[MarshalAs(UnmanagedType.LPWStr)] string path,int hevc,int numerator,int denominator,int bitrate,int cll,int fall);
        private readonly HdrExportOpenDelegate? _hdrExportOpen;
        private readonly ExportFrameDelegate? _exportFrame;
        private readonly ExportFinishDelegate? _exportFinish;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate int ExportOpenDelegate(IntPtr handle,
            [MarshalAs(UnmanagedType.LPWStr)] string path, int hevc,
            int rateNumerator, int rateDenominator, int bitrateKbps);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ExportFrameDelegate(IntPtr handle, int slot, long index);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ExportFinishDelegate(IntPtr handle, long count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ScopeRequestDelegate(IntPtr handle, int enabled);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ScopeReadDelegate(IntPtr handle, IntPtr output, int capacity);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int InspectDisplayDelegate(IntPtr window, out int bits, out int space,
            out float minNits, out float maxNits, out float fullNits);
        private readonly InspectDisplayDelegate? _inspectDisplay;
        public string InspectDisplay(IntPtr window)
        {
            if (_inspectDisplay is null || _inspectDisplay(window, out var bits,
                out var space, out var min, out var max, out var full) != 0)
                return "DXGI output information unavailable (legacy driver or native DLL).";
            // DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020 == 12.
            var signal = space == 12 ? "HDR PQ output active" :
                space == 0 ? "SDR Rec.709 output" : $"DXGI colour space {space}";
            var luminance = float.IsFinite(max) && max > 0
                ? $" · reported peak {max:0} nits" : "";
            if (float.IsFinite(full) && full > 0) luminance += $" · full-field {full:0} nits";
            if (float.IsFinite(min) && min > 0) luminance += $" · minimum {min:0.####} nits";
            return $"{signal} · {bits} bits/channel{luminance}. Native HDR presentation is opt-in; SDR preview remains available.";
        }
        private readonly ScopeRequestDelegate? _scopeRequest;
        private readonly ScopeReadDelegate? _scopeRead;
        public bool HasScopes => _scopeRequest is not null && _scopeRead is not null;
        public void RequestScopes(IntPtr handle, bool enabled)
        {
            if (HasScopes) _scopeRequest!(handle, enabled ? 1 : 0);
        }
        public bool ReadScopes(IntPtr handle, IntPtr output, int capacity) =>
            HasScopes && _scopeRead!(handle, output, capacity) == 0;
        private readonly MetricsDelegate? _metrics;
        private readonly FlowWitnessDelegate _flowWitness;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate int AdapterInfoDelegate(IntPtr handle,
            [Out] System.Text.StringBuilder name, int capacity, out uint vendor, out uint device, out ulong driver);
        private readonly AdapterInfoDelegate? _adapterInfo;
        internal AdapterIdentity? AdapterIdentityOf(IntPtr handle)
        {
            if (_adapterInfo is null) return null;
            var name = new System.Text.StringBuilder(128);
            if (_adapterInfo(handle,name,name.Capacity,out var vendor,out var device,out var driver) != 0)
                return null;
            string? version = driver == 0 ? null : string.Join(".",
                (driver >> 48) & 65535, (driver >> 32) & 65535,
                (driver >> 16) & 65535, driver & 65535);
            return new AdapterIdentity(name.ToString(),vendor,device,version);
        }
        private readonly MaskStatsDelegate? _maskStats;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int MaskStatsDelegate(IntPtr handle,out MaskCacheStats stats);
        internal MaskCacheStats? MaskStats(IntPtr handle) =>
            _maskStats is not null && _maskStats(handle,out var stats)==0?stats:null;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PngOpenDelegate(IntPtr handle);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PngPacketDelegate(IntPtr handle, int slot, IntPtr buffer, int capacity);
        private readonly PngOpenDelegate? _pngOpen;
        private readonly PngPacketDelegate? _pngPacket;
        internal void BeginPng(IntPtr handle)
        {
            if (_pngOpen is null || _pngPacket is null)
                throw new NotSupportedException("Rebuild native GPU DLL for lossless PNG encoding.");
            if (_pngOpen(handle) != 0)
                throw new InvalidOperationException("GPU PNG encoder open failed: " + Error(handle));
        }
        internal int EncodePng(IntPtr handle, int slot, IntPtr buffer, int capacity)
        {
            int length = _pngPacket?.Invoke(handle, slot, buffer, capacity) ?? -1;
            if (length <= 0 || length > capacity)
                throw new InvalidOperationException("GPU PNG encoding failed: " + Error(handle));
            return length;
        }
        private readonly RebindSourcesDelegate? _rebindSources;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int RebindSourcesDelegate(IntPtr handle, IntPtr paths, int count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int RebindPreparedDelegate(IntPtr handle, IntPtr paths, int count, IntPtr prepared);
        private readonly RebindPreparedDelegate? _rebindPrepared;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr ReservationOpenDelegate(int width, int height);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate int ReservationAddDelegate(IntPtr handle,
            [MarshalAs(UnmanagedType.LPWStr)] string path, double time, int strict);
        private readonly ReservationOpenDelegate _reservationOpen;
        private readonly ReservationAddDelegate _reservationAdd;
        private readonly CloseDelegate _reservationClose;
        private readonly RebindPreparedDelegate _rebindReservation;
        internal IntPtr OpenReservation(int width, int height) => _reservationOpen(width, height);
        internal void AddReservation(IntPtr handle, string path, double time, bool strict)
        {
            if (_reservationAdd(handle, path, time, strict ? 1 : 0) != 0)
                throw new InvalidOperationException("Decoder reservation open, memory or boundary preparation failed.");
        }
        internal void CloseReservation(IntPtr handle) => _reservationClose(handle);
        internal bool SupportsRollingRebinding => _rebindSources is not null && _rebindPrepared is not null;
        internal int RebindSources(IntPtr handle, IReadOnlyList<string> paths, IntPtr prepared, IntPtr reservation)
        {
            if (_rebindSources is null || paths.Count is < 1 or > GpuCompositePlan.MaximumStages)
                return -1;
            var strings = new List<IntPtr>();
            IntPtr array = IntPtr.Zero;
            try
            {
                foreach (var path in paths) strings.Add(Marshal.StringToHGlobalUni(path));
                array = Marshal.AllocHGlobal(IntPtr.Size * strings.Count);
                Marshal.Copy(strings.ToArray(), 0, array, strings.Count);
                if (reservation != IntPtr.Zero)
                    return _rebindReservation(handle, array, strings.Count, reservation);
                return prepared != IntPtr.Zero && _rebindPrepared is not null
                    ? _rebindPrepared(handle, array, strings.Count, prepared)
                    : _rebindSources(handle, array, strings.Count);
            }
            finally
            {
                foreach (var ptr in strings) Marshal.FreeHGlobal(ptr);
                if (array != IntPtr.Zero) Marshal.FreeHGlobal(array);
            }
        }
        private readonly ReplaceStillDelegate? _replaceStill;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate int ReplaceStillDelegate(IntPtr handle, int index,
            [MarshalAs(UnmanagedType.LPWStr)] string path);
        internal bool SupportsStillRebinding => _replaceStill is not null;
        internal bool ReplaceStill(IntPtr handle, int index, string path) =>
            _replaceStill is not null && _replaceStill(handle, index, path) == 0;
        private readonly IncrementalStatsDelegate? _incrementalStats;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int IncrementalStatsDelegate(IntPtr handle, out IncrementalCacheStats stats);
        internal IncrementalCacheStats? IncrementalStats(IntPtr handle) =>
            _incrementalStats is not null && _incrementalStats(handle, out var stats) == 0 ? stats : null;
        private readonly SetScrubCacheDelegate? _setScrubCache;
        private readonly ScrubStatsDelegate? _scrubStats;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void SetScrubCacheDelegate(IntPtr handle, int enabled);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ScrubStatsDelegate(IntPtr handle, out ScrubCacheStats stats);
        internal void SetScrubCache(IntPtr handle, bool enabled) =>
            _setScrubCache?.Invoke(handle, enabled ? 1 : 0);
        internal ScrubCacheStats? ScrubStats(IntPtr handle) =>
            _scrubStats is not null && _scrubStats(handle, out var stats) == 0 ? stats : null;
        private readonly InputWaitDelegate? _inputWait;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate double InputWaitDelegate(IntPtr handle);
        private readonly TrimPoolDelegate? _trimPool;
        private readonly TrimPausedDelegate? _trimPaused;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int TrimPausedDelegate(IntPtr handle, out ulong evictions);
        private readonly PoolStatsDelegate? _poolStats;
        private readonly Timer? _poolTimer;
        [StructLayout(LayoutKind.Sequential)]
        private struct PoolStats
        {
            public ulong Hits, Misses, Returns, Evictions, Idle, EstimatedBytes;
        }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void EnablePoolDelegate();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void TrimPoolDelegate(int clear);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PoolStatsDelegate(out PoolStats stats);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate uint AbiDelegate();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int OpenDelegate(IntPtr paths, int count,
            int width, int height, out IntPtr handle);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int FrameDelegate(IntPtr handle, IntPtr times,
            IntPtr parameters, int slot, out int activeLayers);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int DiscardDelegate(IntPtr handle, int slot);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int CaptureDelegate(IntPtr handle, int slot,
            IntPtr destination, int capacity);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate IntPtr SharedDelegate(IntPtr handle, int slot);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int CountDelegate(IntPtr handle);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate IntPtr ErrorDelegate(IntPtr handle);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void CloseDelegate(IntPtr handle);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int MetricsDelegate(IntPtr handle, out FrameMetrics metrics);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FlowWitnessDelegate(IntPtr handle,[Out] byte[] output,int bytes);
        internal int FlowWitnesses(IntPtr handle,byte[] output)=>_flowWitness(handle,output,output.Length);

        private Api(IntPtr dll)
        {
            T Get<T>(string name) where T : Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(
                    NativeLibrary.GetExport(dll, name));
            _abi = Get<AbiDelegate>("cv_composite_abi");
            // Check the version first: an older DLL may lack exports that
            // this build binds, and its missing-entry-point error would hide
            // the real cause.
            if (_abi() != ExpectedAbi)
                throw new NotSupportedException(
                    "GPU compositor ABI mismatch. Rebuild the native GPU DLL " +
                    "with -p:BuildNativeGpuDecoder=true (GPU optical flow ABI 31).");
            _flowWitness=Get<FlowWitnessDelegate>("cv_composite_flow_witnesses");
            _reservationOpen = Get<ReservationOpenDelegate>("cv_reservation_open");
            _reservationAdd = Get<ReservationAddDelegate>("cv_reservation_add");
            _reservationClose = Get<CloseDelegate>("cv_reservation_close");
            _rebindReservation = Get<RebindPreparedDelegate>("cv_composite_rebind_reservation");
            _open = Get<OpenDelegate>("cv_composite_open");
            if (NativeLibrary.TryGetExport(dll, "cv_composite_open_alpha", out var openAlpha))
                _openAlpha = Marshal.GetDelegateForFunctionPointer<OpenDelegate>(openAlpha);
            if (NativeLibrary.TryGetExport(dll,"cv_composite_hdr_validate",out var hdrValidate))
                _hdrValidate=Marshal.GetDelegateForFunctionPointer<HdrValidateDelegate>(hdrValidate);
            if (NativeLibrary.TryGetExport(dll,"cv_composite_open_hdr",out var hdrOpen) &&
                NativeLibrary.TryGetExport(dll,"cv_composite_hdr_window_unified",out var hdrWindow) &&
                NativeLibrary.TryGetExport(dll,"cv_composite_hdr_present",out var hdrPresent))
            {
                _hdrOpen=Marshal.GetDelegateForFunctionPointer<HdrOpenDelegate>(hdrOpen);
                _hdrWindow=Marshal.GetDelegateForFunctionPointer<HdrWindowDelegate>(hdrWindow);
                _hdrPresent=Marshal.GetDelegateForFunctionPointer<HdrPresentDelegate>(hdrPresent);
            }
            if(NativeLibrary.TryGetExport(dll,"cv_composite_hdr_present_checked",out var checkedPresent))
                _hdrPresentChecked=Marshal.GetDelegateForFunctionPointer<HdrPresentCheckedDelegate>(checkedPresent);
            if(NativeLibrary.TryGetExport(dll,"cv_composite_hdr_display_policy",out var hdrDisplayPolicy))
                _hdrDisplayPolicy=Marshal.GetDelegateForFunctionPointer<HdrDisplayPolicyDelegate>(hdrDisplayPolicy);
            _frame = Get<FrameDelegate>("cv_composite_render");
            if(NativeLibrary.TryGetExport(dll,"cv_composite_render_dense",out var denseFrame))
                _denseFrame=Marshal.GetDelegateForFunctionPointer<DenseFrameDelegate>(denseFrame);
            _discard = Get<DiscardDelegate>("cv_composite_discard");
            _capture = Get<CaptureDelegate>("cv_composite_capture");
            if (NativeLibrary.TryGetExport(dll, "cv_composite_capture_for_png_test", out var captureForPng))
                _captureForPngTest = Marshal.GetDelegateForFunctionPointer<CaptureDelegate>(captureForPng);
            _shared = Get<SharedDelegate>("cv_composite_shared_handle");
            _count = Get<CountDelegate>("cv_composite_surface_count");
            _error = Get<ErrorDelegate>("cv_composite_error");
            _close = Get<CloseDelegate>("cv_composite_close");
            if (NativeLibrary.TryGetExport(dll, "cv_query_hdr_output", out var inspectDisplay))
                _inspectDisplay = Marshal.GetDelegateForFunctionPointer<InspectDisplayDelegate>(inspectDisplay);
            if (NativeLibrary.TryGetExport(dll, "cv_composite_request_scopes", out var scopeRequest) &&
                NativeLibrary.TryGetExport(dll, "cv_composite_read_scopes", out var scopeRead))
            {
                _scopeRequest = Marshal.GetDelegateForFunctionPointer<ScopeRequestDelegate>(scopeRequest);
                _scopeRead = Marshal.GetDelegateForFunctionPointer<ScopeReadDelegate>(scopeRead);
            }
            if (NativeLibrary.TryGetExport(dll,"cv_composite_open_hdr_delivery",out var hdrDeliveryOpen))
                _hdrDeliveryOpen=Marshal.GetDelegateForFunctionPointer<HdrDeliveryOpenDelegate>(hdrDeliveryOpen);
            if (NativeLibrary.TryGetExport(dll,"cv_composite_open_hdr_alpha",out var hdrAlphaOpen) &&
                NativeLibrary.TryGetExport(dll,"cv_composite_capture_hdr_alpha",out var hdrAlphaCapture))
            {
                _hdrAlphaOpen=Marshal.GetDelegateForFunctionPointer<HdrDeliveryOpenDelegate>(hdrAlphaOpen);
                _hdrAlphaCapture=Marshal.GetDelegateForFunctionPointer<CaptureDelegate>(hdrAlphaCapture);
            }
            if(NativeLibrary.TryGetExport(dll,"cv_composite_capture_hdr_signal",out var hdrSignalCapture))
                _hdrSignalCapture=Marshal.GetDelegateForFunctionPointer<CaptureDelegate>(hdrSignalCapture);
            if (NativeLibrary.TryGetExport(dll,"cv_composite_export_open_hdr",out var hdrExportOpen))
                _hdrExportOpen=Marshal.GetDelegateForFunctionPointer<HdrExportOpenDelegate>(hdrExportOpen);
            if (NativeLibrary.TryGetExport(dll, "cv_composite_export_abi", out var exportAbi) &&
                Marshal.GetDelegateForFunctionPointer<AbiDelegate>(exportAbi)() == 8 &&
                NativeLibrary.TryGetExport(dll, "cv_composite_open_delivery", out var deliveryOpen) &&
                NativeLibrary.TryGetExport(dll, "cv_composite_export_open", out var exportOpen) &&
                NativeLibrary.TryGetExport(dll, "cv_composite_export_frame", out var exportFrame) &&
                NativeLibrary.TryGetExport(dll, "cv_composite_export_finish", out var exportFinish))
            {
                _exportOpen = Marshal.GetDelegateForFunctionPointer<ExportOpenDelegate>(exportOpen);
                _deliveryOpen = Marshal.GetDelegateForFunctionPointer<DeliveryOpenDelegate>(deliveryOpen);
                _exportFrame = Marshal.GetDelegateForFunctionPointer<ExportFrameDelegate>(exportFrame);
                _exportFinish = Marshal.GetDelegateForFunctionPointer<ExportFinishDelegate>(exportFinish);
            }
            if (NativeLibrary.TryGetExport(dll, "cv_composite_close_unpooled", out var unpooled))
                _closeUnpooled = Marshal.GetDelegateForFunctionPointer<CloseDelegate>(unpooled);
            if (NativeLibrary.TryGetExport(dll, "cv_composite_adapter_info", out var adapterInfo))
                _adapterInfo = Marshal.GetDelegateForFunctionPointer<AdapterInfoDelegate>(adapterInfo);
            if (NativeLibrary.TryGetExport(dll, "cv_composite_metrics", out var metrics))
                _metrics = Marshal.GetDelegateForFunctionPointer<MetricsDelegate>(metrics);
            if(NativeLibrary.TryGetExport(dll,"cv_composite_mask_cache_stats",out var maskStats))
                _maskStats=Marshal.GetDelegateForFunctionPointer<MaskStatsDelegate>(maskStats);
            if (NativeLibrary.TryGetExport(dll, "cv_composite_png_open", out var pngOpen) &&
                NativeLibrary.TryGetExport(dll, "cv_composite_png_packet", out var pngPacket))
            {
                _pngOpen = Marshal.GetDelegateForFunctionPointer<PngOpenDelegate>(pngOpen);
                _pngPacket = Marshal.GetDelegateForFunctionPointer<PngPacketDelegate>(pngPacket);
            }
            if (NativeLibrary.TryGetExport(dll, "cv_composite_rebind_sources", out var rebindSources))
                _rebindSources = Marshal.GetDelegateForFunctionPointer<RebindSourcesDelegate>(rebindSources);
            if (NativeLibrary.TryGetExport(dll, "cv_composite_rebind_prepared", out var rebindPrepared))
                _rebindPrepared = Marshal.GetDelegateForFunctionPointer<RebindPreparedDelegate>(rebindPrepared);
            if (NativeLibrary.TryGetExport(dll, "cv_composite_replace_still", out var replaceStill))
                _replaceStill = Marshal.GetDelegateForFunctionPointer<ReplaceStillDelegate>(replaceStill);
            if (NativeLibrary.TryGetExport(dll, "cv_composite_prefix_cache_stats", out var graphStats))
                _incrementalStats = Marshal.GetDelegateForFunctionPointer<IncrementalStatsDelegate>(graphStats);
            if (NativeLibrary.TryGetExport(dll, "cv_composite_set_scrub_cache", out var setScrub))
                _setScrubCache = Marshal.GetDelegateForFunctionPointer<SetScrubCacheDelegate>(setScrub);
            if (NativeLibrary.TryGetExport(dll, "cv_composite_scrub_cache_stats", out var scrubStats))
                _scrubStats = Marshal.GetDelegateForFunctionPointer<ScrubStatsDelegate>(scrubStats);
            if (NativeLibrary.TryGetExport(dll, "cv_composite_input_wait_ms", out var inputWait))
                _inputWait = Marshal.GetDelegateForFunctionPointer<InputWaitDelegate>(inputWait);
            if (NativeLibrary.TryGetExport(dll, "cv_composite_trim_paused", out var paused))
                _trimPaused = Marshal.GetDelegateForFunctionPointer<TrimPausedDelegate>(paused);
            if (NativeLibrary.TryGetExport(dll, "cv_composite_enable_decoder_pool", out var enable) &&
                NativeLibrary.TryGetExport(dll, "cv_composite_trim_decoder_pool", out var trim))
            {
                _trimPool = Marshal.GetDelegateForFunctionPointer<TrimPoolDelegate>(trim);
                if (NativeLibrary.TryGetExport(dll, "cv_composite_decoder_pool_stats", out var stats))
                    _poolStats = Marshal.GetDelegateForFunctionPointer<PoolStatsDelegate>(stats);
                // Native module stays loaded for the process lifetime. Timer
                // expiry also works when playback and all compositors stop.
                _poolTimer = new Timer(_ => TrimPool(clear: false), null,
                    TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
                Marshal.GetDelegateForFunctionPointer<EnablePoolDelegate>(enable)();
                AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                {
                    _poolTimer?.Dispose();
                    TrimPool(clear: true);
                };
            }
        }
        private static Api OpenExports()
        {
            var path = Path.Combine(AppContext.BaseDirectory, "gpu-native",
                "CrypticVideo.GpuDecode.dll");
            var module = NativeLibrary.Load(path);
            try { return new Api(module); }
            catch
            {
                NativeLibrary.Free(module);
                throw;
            }
        }
        public static Api Current => Loader.Value;
        public static void ClearLoadedPool()
        {
            if (Loader.IsValueCreated) Loader.Value.TrimPool(clear: true);
        }
        public double? InputWaitMs(IntPtr handle)
        {
            var value = _inputWait?.Invoke(handle);
            return value is { } ms && double.IsFinite(ms) && ms >= 0 ? ms : null;
        }
        public void TrimPool(bool clear) => _trimPool?.Invoke(clear ? 1 : 0);
        public ulong TrimPaused(IntPtr handle)
        {
            if (_trimPaused is null) return 0;
            if (_trimPaused(handle, out var evictions) != 0)
                throw new InvalidOperationException("Native GPU paused-resource trim failed.");
            return evictions;
        }
        public static string LoadedPoolDiagnostics =>
            Loader.IsValueCreated ? Loader.Value.PoolDiagnostics() : "Not initialised";
        private string PoolDiagnostics()
        {
            if (_poolStats is null) return "Unavailable (legacy native DLL)";
            if (_poolStats(out var stats) != 0) return "Sampling…";
            return $"idle {stats.Idle}/2 · estimated {stats.EstimatedBytes / (1024d * 1024d):0} MiB" +
                $" · lifetime hits/misses {stats.Hits}/{stats.Misses}" +
                $" · returns/evictions {stats.Returns}/{stats.Evictions}";
        }
        public void BeginExport(IntPtr handle, string path, ExportVideoCodec codec,
            int numerator, int denominator, int bitrate,int hdrProfile,int cll,int fall)
        {
            if (hdrProfile != 0)
            {
                if (_hdrExportOpen is null || _exportOpen is null)
                    throw new NotSupportedException("Rebuild the native DLL for HDR export.");
                if (_hdrExportOpen(handle,path,(int)codec,numerator,denominator,bitrate,cll,fall)!=0)
                    throw new InvalidOperationException("Native HDR encoder failed: "+Error(handle));
                return;
            }
            if (_exportOpen is null)
                throw new NotSupportedException("Native export ABI unavailable; rebuild the optional GPU DLL.");
            if (_exportOpen(handle, path, (int)codec, numerator, denominator, bitrate) != 0)
                throw new InvalidOperationException("Native GPU encoder open failed: " + Error(handle));
        }

        public void EncodeExportFrame(IntPtr handle, int slot, long index)
        {
            if (_exportFrame is null || _exportFrame(handle, slot, index) != 0)
                throw new InvalidOperationException("Native GPU encoder frame failed: " + Error(handle));
        }

        public void FinishExport(IntPtr handle, long count)
        {
            if (_exportFinish is null || _exportFinish(handle, count) != 0)
                throw new InvalidOperationException("Native GPU encoder finish failed: " + Error(handle));
        }

        public uint Abi() => _abi();
        public void OpenHdrWindow(IntPtr handle,IntPtr window,int peak,int cll,int fall)
        {
            if (_hdrWindow is null) throw new NotSupportedException("Rebuild the native DLL for unified HDR monitoring.");
            if (_hdrWindow(handle,window,peak,cll,fall)!=0)
                throw new InvalidOperationException("Native HDR window failed: "+Error(handle));
        }
        public bool ValidateHdrDisplay(IntPtr handle)
        {
            var status=_hdrValidate?.Invoke(handle) ?? -1;
            if(status is not (0 or 1)) throw new InvalidOperationException("Native HDR display unavailable: "+Error(handle));
            return status==1;
        }
        public void SetHdrDisplayPolicy(IntPtr handle,bool referencePq,int peak)
        {
            if(_hdrDisplayPolicy is null && !referencePq && peak==0)return;
            if((_hdrDisplayPolicy?.Invoke(handle,referencePq?1:0,peak) ?? -1)!=0)
                throw new InvalidOperationException("Native HDR display policy unavailable; rebuild the DLL.");
        }
        public bool PresentHdr(IntPtr handle,int slot)
        {
            var status=_hdrPresent?.Invoke(handle,slot) ?? -1;
            if(status==1) return false;
            if(status!=0) throw new InvalidOperationException("Native HDR presentation failed: "+Error(handle));
            return true;
        }
        public bool PresentHdrChecked(IntPtr handle,int slot,HdrMayPresent valid)
        {
            if(_hdrPresentChecked is null)throw new NotSupportedException("Rebuild native HDR DLL for checked presentation.");
            var status=_hdrPresentChecked(handle,slot,valid);
            GC.KeepAlive(valid);
            if(status==1)return false;
            if(status!=0)throw new InvalidOperationException("Native HDR presentation failed: "+Error(handle));
            return true;
        }
        public int Open(IntPtr paths, int count, int width, int height, int hdrProfile,
            out IntPtr handle, bool transparent = false, IntPtr deliveryRasters = default,
            IntPtr hdrSourceProfiles = default,int hdrPeakNits=1000,int sdrWhiteNits=203)
        {
            using var measurement = RendererProfiler.Measure("Native compositor open");
            if (hdrSourceProfiles != IntPtr.Zero)
            {
                var open=transparent?_hdrAlphaOpen:_hdrDeliveryOpen;
                if (open is null)
                    throw new NotSupportedException("Rebuild the native DLL for the requested HDR colour/alpha contract.");
                return open(paths,count,width,height,hdrProfile,deliveryRasters,
                    hdrSourceProfiles,hdrPeakNits,sdrWhiteNits,out handle);
            }
            if (deliveryRasters != IntPtr.Zero)
            {
                if (_deliveryOpen is null) throw new NotSupportedException("Rebuild native DLL for export ABI 8.");
                return _deliveryOpen(paths, count, width, height, hdrProfile, deliveryRasters, out handle);
            }
            if (transparent)
            {
                if (hdrProfile != 0 || _openAlpha is null)
                    throw new NotSupportedException("Rebuild the native DLL for transparent SDR intermediates.");
                return _openAlpha(paths, count, width, height, out handle);
            }
            if (hdrProfile != 0)
            {
                if (_hdrOpen is null) throw new NotSupportedException("Rebuild native DLL for HDR.");
                return _hdrOpen(paths,count,width,height,hdrProfile,out handle);
            }
            return _open(paths, count, width, height, out handle);
        }
        public int Render(IntPtr handle, IntPtr times, IntPtr parameters,
            int slot, out int active) =>
            _frame(handle, times, parameters, slot, out active);
        public int Discard(IntPtr handle, int slot) => _discard(handle, slot);
        public int Capture(IntPtr handle, int slot, IntPtr destination,
            int capacity, bool retainForPng = false) =>
            retainForPng
                ? (_captureForPngTest ?? throw new NotSupportedException("Rebuild native DLL for exact PNG qualification."))(handle, slot, destination, capacity)
                : _capture(handle, slot, destination, capacity);
        public int CaptureHdrSignal(IntPtr handle,int slot,IntPtr destination,int capacity) =>
            (_hdrSignalCapture ?? throw new NotSupportedException("Rebuild native DLL for HDR resident signal qualification."))
                (handle,slot,destination,capacity);
        public int CaptureHdrAlpha(IntPtr handle,int slot,IntPtr destination,int capacity) =>
            (_hdrAlphaCapture ?? throw new NotSupportedException("Rebuild native DLL for HDR alpha capture."))
                (handle,slot,destination,capacity);
        public IntPtr SharedHandle(IntPtr handle, int slot) => _shared(handle, slot);
        public int SurfaceCount(IntPtr handle) => _count(handle);
        public string Error(IntPtr handle) =>
            Marshal.PtrToStringUni(_error(handle)) ??
            "Unknown HLSL/D3D11 compositing error.";
        public FrameMetrics Metrics(IntPtr handle) =>
            _metrics is not null && _metrics(handle, out var sample) == 0
                ? sample : FrameMetrics.Unavailable;
        public void Close(IntPtr handle) => _close(handle);
        public void CloseUnpooled(IntPtr handle)
        {
            if (_closeUnpooled is not null) _closeUnpooled(handle);
            else
            {
                // Intermediate PR DLLs may support pooling but not a
                // per-handle discard. Clear the epoch before closing.
                TrimPool(clear: true);
                _close(handle);
            }
        }
    }
}
