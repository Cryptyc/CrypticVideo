using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrypticVideo.Services;

namespace CrypticVideo.Controls;

/// <summary>
/// Phase 3 GPU-native single-clip preview: a persistent FFmpeg D3D11VA
/// decoder, NV12/P010 Direct3D VideoProcessor conversion, and direct
/// Avalonia import of bounded shared keyed-mutex BGRA textures.
///
/// The existing FFmpeg-rendered preview lives underneath. No user clip,
/// audio, effect or export state is mutated when enabling/failing this path.
/// </summary>
internal sealed class NativeGpuVideoSurface : Control
{
    private const int PoolSize = NativeGpuDecoder.MaximumSurfaces;
    private readonly Task?[] _pending = new Task?[PoolSize];
    private readonly ICompositionImportedGpuImage?[] _imports =
        new ICompositionImportedGpuImage?[PoolSize];
    private readonly DispatcherTimer _resize = new()
        { Interval = TimeSpan.FromMilliseconds(280) };
    private CompositionDrawingSurface? _surface;
    private CompositionSurfaceVisual? _visual;
    private ICompositionGpuInterop? _interop;
    private NativeGpuDecoder? _decoder;
    private Task _decoderTask = Task.CompletedTask;
    private Task _teardown = Task.CompletedTask;
    private string? _source;
    private int _generation;
    private bool _ready, _busy;
    private int _nextSlot;
    private int _displayedSlot = -1;
    private PixelSize _size;
    private int _bitDepth;
    private long _presentedCount;
    private int _consecutiveBusy;

    public event Action<string>? Failed;
    public event Action<string>? Ready;
    public event Action<double, int, long>? FrameSubmitted;

    public bool IsReady => _ready;
    public int FrameBitDepth => _bitDepth;

    public NativeGpuVideoSurface()
    {
        IsVisible = false;
        IsHitTestVisible = false;
        _resize.Tick += async (_, _) =>
        {
            _resize.Stop();
            if (!_ready || _source is null) return;
            var name = _source;
            try
            {
                await StopAsync();
                await StartAsync(name);
            }
            catch (Exception ex) { Fail("Resize recovery: " + ex.Message); }
        };
    }

    private PixelSize TargetSize()
    {
        var scaling = this.GetVisualRoot()?.RenderScaling ?? 1;
        var original = PixelSize.FromSize(Bounds.Size, scaling);
        // Must be even for the D3D11 video processor and bounded to three
        // <=1920x1080 output textures regardless of monitor resolution.
        static int Even(int value, int maximum) =>
            Math.Max(2, Math.Min(maximum, value & ~1));
        return new PixelSize(Even(original.Width, 1920),
            Even(original.Height, 1080));
    }

    public async Task<bool> StartAsync(string path)
    {
        await _teardown;
        if (!GpuWorkloadAdmission.Shared.NativeGpuAllowed)
            return Unsupported("Native GPU work quarantined until editor restart.");
        if (_ready) return true;
        if (!OperatingSystem.IsWindows()) return Unsupported("D3D11VA requires Windows.");
        if (this.GetVisualRoot() is null)
            return Unsupported("The GPU preview has not been attached to a viewer.");
        if (!NativeGpuDecoder.IsInstalled)
            return Unsupported("Native FFmpeg shared bridge is not installed. " +
                "Run scripts/Build-GpuDecoder.ps1.");

        var generation = ++_generation;
        _source = path;
        _size = TargetSize();
        IsVisible = true; // composition visual must exist before GPU import
        NativeGpuDecoder? created = null;
        try
        {
            var self = ElementComposition.GetElementVisual(this) ??
                throw new NotSupportedException("Avalonia composition visual unavailable.");
            var compositor = self.Compositor;
            var interop = await compositor.TryGetCompositionGpuInterop();
            if (interop is null ||
                !interop.SupportedImageHandleTypes.Contains(
                    KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle))
                throw new NotSupportedException(
                    "Avalonia graphics backend does not support D3D11 shared textures.");
            if (generation != _generation || this.GetVisualRoot() is null)
                return false;

            var size = _size;
            created = await Task.Run(() =>
                NativeGpuDecoder.Open(path, size.Width, size.Height));
            if (generation != _generation || this.GetVisualRoot() is null)
                return false;

            _decoder = created;
            created = null;
            _surface = compositor.CreateDrawingSurface();
            _visual = compositor.CreateSurfaceVisual();
            _visual.Size = new Vector(Bounds.Width, Bounds.Height);
            _visual.Surface = _surface;
            _interop = interop;
            ElementComposition.SetElementChildVisual(this, _visual);
            _ready = true;
            _nextSlot = 0;
            _displayedSlot = -1;
            _presentedCount = 0;
            _consecutiveBusy = 0;
            _bitDepth = 0;
            Ready?.Invoke("Persistent FFmpeg 9 D3D11VA · " +
                size.Width + "x" + size.Height + " · 3 GPU textures");
            return true;
        }
        catch (Exception ex)
        {
            Fail("Persistent D3D11VA unavailable: " + ex.Message);
            return false;
        }
        finally
        {
            created?.Dispose();
        }
    }

    private bool Unsupported(string description)
    {
        RendererProfiler.Fallback();
        Failed?.Invoke(description);
        return false;
    }

    /// <summary>
    /// Called on UI thread when the existing audio-master preview reaches
    /// a frame presentation time. The native decode is non-blocking;
    /// stale or too-frequent requests are skipped rather than backlogged.
    /// </summary>
    public void RequestSourceTime(double sourceTime)
    {
        if (!_ready || _busy || _decoder is null ||
            !double.IsFinite(sourceTime) || sourceTime < 0)
            return;
        if (!GpuWorkloadAdmission.Shared.NativeGpuAllowed)
        {
            Fail("Native GPU work quarantined until editor restart.");
            return;
        }
        for (var offset = 0; offset < PoolSize; offset++)
        {
            var slot = (_nextSlot + offset) % PoolSize;
            var task = _pending[slot];
            if (task is { IsFaulted: true } || task is { IsCanceled: true } ||
                _imports[slot]?.IsLost == true)
            {
                Fail("GPU composition surface was lost or presentation cancelled.");
                return;
            }
            // The currently displayed image is never written until a newer
            // image is submitted. Prevents presentation tearing.
            if (slot == _displayedSlot ||
                task is not null && !task.IsCompletedSuccessfully)
                continue;
            _nextSlot = (slot + 1) % PoolSize;
            _busy = true;
            _decoderTask = DecodeAndPresentAsync(
                _decoder, _generation, sourceTime, slot);
            return;
        }
        // All three surfaces are still in use: use existing software
        // frame, do not expand the pool or block the audio clock.
    }

    private async Task DecodeAndPresentAsync(NativeGpuDecoder decoder,
        int generation, double sourceTime, int slot)
    {
        try
        {
            using var timing = RendererProfiler.Measure(
                "Persistent D3D11VA decode + GPU colour conversion wall");
            var tuple = await Task.Run(() =>
            {
                var status = decoder.Decode(sourceTime, slot, out var decoded);
                return (status, decoded);
            });
            if (generation != _generation || !_ready) return;
            if (tuple.status == NativeGpuDecoder.DecodeStatus.Busy)
            {
                if (++_consecutiveBusy >= 24)
                    throw new TimeoutException(
                        "Native hardware decoder has not produced a frame for 24 requests.");
                return;
            }
            if (tuple.status != NativeGpuDecoder.DecodeStatus.Success ||
                tuple.decoded is null) return;
            _consecutiveBusy = 0;
            if (_interop is null || _surface is null)
                throw new InvalidOperationException("GPU composition surface detached.");
            var decoded = tuple.decoded;
            if (_imports[slot] is null)
            {
                _imports[slot] = _interop.ImportImage(
                    new PlatformHandle(decoder.SharedHandle(slot),
                        KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle),
                    new PlatformGraphicsExternalImageProperties
                    {
                        Width = _size.Width,
                        Height = _size.Height,
                        Format = PlatformGraphicsExternalImageFormat.B8G8R8A8UNorm
                    });
            }
            // Native worker holds key 0 -> releases key 1. Avalonia waits
            // on key 1 and releases key 0 when the compositor is finished.
            // It is forbidden to overwrite this slot until the task is done.
            _pending[slot] = _surface.UpdateWithKeyedMutexAsync(
                _imports[slot]!, 1, 0);
            _displayedSlot = slot;
            _bitDepth = decoded.BitDepth;
            FrameSubmitted?.Invoke(decoded.SourceTime, decoded.BitDepth,
                ++_presentedCount);
        }
        catch (Exception ex)
        {
            if (generation == _generation)
                Fail("Native GPU video decode failed, restored FFmpeg preview: " +
                    ex.Message);
        }
        finally { _busy = false; }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty)
        {
            if (_visual is not null)
                _visual.Size = new Vector(Bounds.Width, Bounds.Height);
            if (_ready && TargetSize() != _size)
            {
                _resize.Stop();
                _resize.Start();
            }
        }
    }

    private void Fail(string reason)
    {
        RendererProfiler.Fallback();
        _ready = false;
        IsVisible = false;
        _resize.Stop();
        Failed?.Invoke(reason);
        _ = StopAsync();
    }

    public async Task<bool> ResetAsync()
    {
        var source = _source;
        await StopAsync();
        return source is not null && await StartAsync(source);
    }

    public void SimulateDeviceLoss()
    {
        if (_ready) Fail("Simulated D3D11VA device removal.");
    }

    public Task StopAsync()
    {
        ++_generation;
        _ready = false;
        _resize.Stop();
        IsVisible = false;
        var previous = _teardown;
        _teardown = ReleaseAsync(previous);
        return _teardown;
    }

    private async Task ReleaseAsync(Task previous)
    {
        await previous;
        try
        {
            // Decoder must remain alive until its last background decode
            // completes. Do not dispose a native codec on the UI callback.
            await _decoderTask;
        }
        catch (Exception ex)
        {
            DiagnosticsLog.LogIgnored("GPU decoder worker stop", ex);
        }

        if (_visual is not null)
        {
            try { ElementComposition.SetElementChildVisual(this, null); }
            catch (Exception ex)
            {
                DiagnosticsLog.LogIgnored("GPU compositor visual detach", ex);
            }
            _visual = null;
        }
        for (var i = 0; i < PoolSize; i++)
        {
            if (_pending[i] is { } pending)
            {
                try { await pending; }
                catch (Exception ex)
                {
                    DiagnosticsLog.LogIgnored("GPU shared texture presentation", ex);
                }
                _pending[i] = null;
            }
            if (_imports[i] is { } imported)
            {
                try { await imported.DisposeAsync(); }
                catch (Exception ex)
                {
                    DiagnosticsLog.LogIgnored("GPU texture import cleanup", ex);
                }
                _imports[i] = null;
            }
        }
        _surface?.Dispose();
        _surface = null;
        _interop = null;
        _decoder?.Dispose();
        _decoder = null;
        _displayedSlot = -1;
        _busy = false;
    }

    protected override void OnDetachedFromLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        _ = StopAsync();
        base.OnDetachedFromLogicalTree(e);
    }
}
