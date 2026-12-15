using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrypticVideo.Services;
using SharpDX;
using SharpDX.D3DCompiler;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using SharpDX.Mathematics.Interop;
using D3DDevice = SharpDX.Direct3D11.Device;
using D3DBuffer = SharpDX.Direct3D11.Buffer;
using DxgiResource = SharpDX.DXGI.Resource;

namespace CrypticVideo.Controls;

/// <summary>
/// Phase 1 proof of GPU-to-Avalonia presentation. This draws a diagnostic
/// pattern into an actual D3D11 render-target texture, exports its DXGI
/// shared handle and imports it through Avalonia's composition GPU interop.
/// No CPU readback, bitmap upload or changes to FFmpeg/timeline/export.
///
/// This control is deliberately opt-in and renders a TEST PATTERN, not media.
/// The regular software preview stays underneath the control and is used
/// immediately on unsupported hardware, lost devices or interop errors.
/// </summary>
internal sealed class D3D11InteropPreview : Control
{
    // A small ring allows GPU work to overlap the compositor without reusing
    // a surface while Avalonia is still reading it.
    private const int MaximumFrames = 3;
    private readonly List<SharedFrame> _frames = new();
    private readonly List<Task> _retiringFrames = new();
    private readonly DispatcherTimer _timer = new()
        { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly Stopwatch _clock = new();
    private CompositionDrawingSurface? _surface;
    private CompositionSurfaceVisual? _compositionVisual;
    private Compositor? _compositor;
    private ICompositionGpuInterop? _interop;
    private D3DDevice? _device;
    private DeviceContext? _context;
    private VertexShader? _vertexShader;
    private PixelShader? _pixelShader;
    private D3DBuffer? _parameters;
    private Task _teardown = Task.CompletedTask;
    private int _generation;
    private bool _ready;
    private bool _frameQueued;
    private long _framesRendered;
    private string _deviceName = "";

    public event Action<string>? Failed;
    public event Action<string>? Ready;
    public event Action<long>? FrameSubmitted;

    public bool IsReady => _ready;
    public string DeviceDescription => _deviceName;

    public D3D11InteropPreview()
    {
        IsVisible = false;
        IsHitTestVisible = false;
        _timer.Tick += (_, _) => QueueFrame();
    }

    private const string PatternShader = """
        cbuffer Diagnostics : register(b0)
        {
            float4 Params; // x = elapsed seconds, y/z = target dimensions
        };
        struct PixelInput
        {
            float4 Position : SV_POSITION;
            float2 Uv : TEXCOORD0;
        };
        PixelInput VSMain(uint vertex : SV_VertexID)
        {
            float2 p = vertex == 0 ? float2(-1.0, -1.0)
                : vertex == 1 ? float2(-1.0, 3.0) : float2(3.0, -1.0);
            PixelInput o;
            o.Position = float4(p, 0.0, 1.0);
            o.Uv = float2((p.x + 1.0) * 0.5, (1.0 - p.y) * 0.5);
            return o;
        }
        float4 PSMain(PixelInput i) : SV_TARGET
        {
            float2 uv = saturate(i.Uv);
            float3 background = lerp(
                float3(0.025, 0.045, 0.09),
                float3(0.045, 0.32, 0.54), uv.x);
            float3 ribbon = float3(0.17, 0.76, 0.93);
            float center = 0.48 + 0.16 * sin(Params.x * 1.3 + uv.x * 6.0);
            float band = 1.0 - smoothstep(0.015, 0.06, abs(uv.y - center));
            float pulse = 0.70 + 0.30 * sin(Params.x * 2.8);
            float vGrid = step(0.975, frac(uv.x * 12.0));
            float hGrid = step(0.975, frac(uv.y * 7.0));
            float3 color = background +
                ribbon * band * pulse +
                float3(0.07, 0.11, 0.15) * (vGrid + hGrid);
            // Opaque BGRA8 test image: alpha is not used for blending.
            return float4(saturate(color), 1.0);
        }
        """;

    /// <summary>Enable or retry the GPU interop test without changing playback.</summary>
    public async Task<bool> StartAsync()
    {
        if (!GpuWorkloadAdmission.Shared.NativeGpuAllowed)
        {
            Fail("Native GPU work quarantined until editor restart.");
            return false;
        }
        if (_ready) return true;
        await _teardown;
        if (!GpuWorkloadAdmission.Shared.NativeGpuAllowed) return false;
        var generation = ++_generation;
        IsVisible = true;
        if (!OperatingSystem.IsWindows())
        {
            Fail("D3D11 composition requires Windows.");
            return false;
        }

        // The control must actually belong to the current viewer compositor,
        // not to a detached/previous window.
        if (this.GetVisualRoot() is null)
        {
            Fail("The GPU preview is not attached to a visible viewer.");
            return false;
        }

        try
        {
            var rootVisual = ElementComposition.GetElementVisual(this)
                ?? throw new NotSupportedException("Avalonia composition visual unavailable.");
            var compositor = rootVisual.Compositor;
            var interop = await compositor.TryGetCompositionGpuInterop();
            if (generation != _generation || this.GetVisualRoot() is null)
                return false;
            if (interop is null || !interop.SupportedImageHandleTypes.Contains(
                    KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle))
                throw new NotSupportedException(
                    "The Avalonia graphics backend cannot import keyed-mutex D3D11 shared textures.");

            // A real hardware D3D11 device. Software WARP is not substituted:
            // the ordinary FFmpeg viewer already supplies software fallback.
            // Select a physical DXGI adapter, matching the supported pattern
            // used by Avalonia 11's own D3D11 GPU composition sample.
            GpuWorkloadAdmission.Shared.RequireNativeGpu();
            using var factory = new Factory1();
            using var adapter = factory.GetAdapter1(0);
            var device = new D3DDevice(adapter,
                DeviceCreationFlags.BgraSupport, new[]
                {
                    FeatureLevel.Level_11_0,
                    FeatureLevel.Level_10_1,
                    FeatureLevel.Level_10_0
                });
            _device = device;
            _context = device.ImmediateContext;
            _deviceName = "D3D11 feature level " + device.FeatureLevel;

            // SV_VertexID full-screen triangle: no vertex buffers, copies or
            // media decode are involved. Shader source is compiled locally.
            var vsBytecode = ShaderBytecode.Compile(PatternShader, "VSMain", "vs_4_0");
            var psBytecode = ShaderBytecode.Compile(PatternShader, "PSMain", "ps_4_0");
            _vertexShader = new VertexShader(device, vsBytecode);
            _pixelShader = new PixelShader(device, psBytecode);
            _parameters = new D3DBuffer(device, 16,
                ResourceUsage.Default, BindFlags.ConstantBuffer,
                CpuAccessFlags.None, ResourceOptionFlags.None, 0);

            _surface = compositor.CreateDrawingSurface();
            _compositionVisual = compositor.CreateSurfaceVisual();
            _compositionVisual.Surface = _surface;
            _compositionVisual.Size = new Vector(Bounds.Width, Bounds.Height);
            _compositor = compositor;
            _interop = interop;
            ElementComposition.SetElementChildVisual(this, _compositionVisual);

            _ready = true;
            _framesRendered = 0;
            _clock.Restart();
            _timer.Start();
            Ready?.Invoke(_deviceName);
            QueueFrame();
            return true;
        }
        catch (Exception ex)
        {
            // A missing driver, COM import error or shader compiler failure
            // must never escape an async UI handler and crash the editor.
            Fail("D3D11 interop unavailable: " + ex.Message);
            return false;
        }
    }

    private void QueueFrame()
    {
        if (!_ready || _frameQueued || _compositor is null) return;
        if (!GpuWorkloadAdmission.Shared.NativeGpuAllowed)
        {
            Fail("Native GPU work quarantined until editor restart.");
            return;
        }
        _frameQueued = true;
        _compositor.RequestCompositionUpdate(RenderFrame);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty)
            QueueFrame();
    }

    private void RenderFrame()
    {
        _frameQueued = false;
        if (!_ready || _device is null || _context is null ||
            _surface is null || _interop is null) return;

        var root = this.GetVisualRoot();
        if (root is null) return;
        if (_compositionVisual is { } visual)
            visual.Size = new Vector(Bounds.Width, Bounds.Height);
        var size = PixelSize.FromSize(Bounds.Size, root.RenderScaling);
        if (size.Width < 2 || size.Height < 2) return;
        // This is an interop proof, not full-resolution video rendering.
        // Bound allocations even during repeated window resize/scale.
        size = new PixelSize(Math.Min(size.Width, 1920), Math.Min(size.Height, 1080));

        try
        {
            using var cpuTiming = RendererProfiler.Measure("D3D11 test GPU submission + interop");
            if (_device.DeviceRemovedReason.Failure)
                throw new InvalidOperationException(
                    "D3D11 device removed: " + _device.DeviceRemovedReason);

            // Completed images of other sizes can be released after the
            // compositor's last present. Never destroy an in-flight texture.
            _retiringFrames.RemoveAll(task => task.IsCompleted);
            if (_retiringFrames.Count >= MaximumFrames) return;
            for (var i = _frames.Count - 1; i >= 0; i--)
            {
                var old = _frames[i];
                if (old.PresentFailure is { } error)
                    throw new InvalidOperationException(
                        "Avalonia shared texture presentation failed.", error);
                if (old.ImportedLost)
                    throw new InvalidOperationException("Avalonia imported GPU image was lost.");
                if (old.Size != size && old.CanReuse)
                {
                    _frames.RemoveAt(i);
                    _retiringFrames.Add(RetireFrameAsync(old));
                }
            }
            // Populate two buffers before recycling one; this mirrors the
            // safe interop pattern in Avalonia's own GPU swapchain sample.
            var frame = _frames.Count < 2 ? null :
                _frames.FirstOrDefault(x => x.Size == size && x.CanReuse);
            if (frame is null)
            {
                if (_frames.Count >= MaximumFrames) return; // Avoid UI stalls.
                frame = new SharedFrame(_device, size, _interop, _surface);
                _frames.Add(frame);
            }

            frame.Begin();
            try
            {
                var ctx = _context;
                ctx.OutputMerger.SetRenderTargets(frame.RenderTarget);
                ctx.Rasterizer.SetViewport(0, 0, size.Width, size.Height);
                ctx.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
                ctx.VertexShader.Set(_vertexShader);
                ctx.PixelShader.Set(_pixelShader);
                ctx.PixelShader.SetConstantBuffer(0, _parameters);
                var shaderParameters = new RawVector4(
                    (float)_clock.Elapsed.TotalSeconds, size.Width, size.Height, 0f);
                ctx.UpdateSubresource(ref shaderParameters, _parameters);
                ctx.ClearRenderTargetView(frame.RenderTarget,
                    new RawColor4(0.01f, 0.02f, 0.05f, 1f));
                ctx.Draw(3, 0);
                ctx.Flush();
                frame.Present();
            }
            catch
            {
                frame.Abort();
                throw;
            }

            _framesRendered++;
            FrameSubmitted?.Invoke(_framesRendered);
        }
        catch (Exception ex)
        {
            // Includes COM device removal, backend import failures and
            // unexpected presentation faults. Keep software playback alive.
            Fail("GPU preview lost; software preview restored. " + ex.Message);
        }
    }

    private void Fail(string reason)
    {
        // Never throw from the compositor callback or disrupt the FFmpeg
        // playback/audio clock. The software bitmap remains the default.
        _ready = false;
        IsVisible = false;
        _timer.Stop();
        _generation++;
        RendererProfiler.Fallback();
        // Release first so a UI handler can safely offer retry.
        _teardown = ReleaseAsync();
        Failed?.Invoke(reason);
    }

    public async Task StopAsync()
    {
        _generation++;
        _ready = false;
        _timer.Stop();
        IsVisible = false;
        await _teardown;
        _teardown = ReleaseAsync();
        await _teardown;
    }

    public async Task<bool> ResetAsync()
    {
        await StopAsync();
        return await StartAsync();
    }

    /// <summary>Test the real fallback without forcing a driver TDR.</summary>
    public void SimulateDeviceLoss()
    {
        if (_ready)
            Fail("Simulated GPU device removal (Phase 1 failure test).");
    }

    protected override void OnDetachedFromLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        _ = StopAsync();
        base.OnDetachedFromLogicalTree(e);
    }

    private static async Task RetireFrameAsync(SharedFrame frame)
    {
        try { await frame.DisposeAsync(); }
        catch (Exception ex) { DiagnosticsLog.LogIgnored("D3D11 retired texture", ex); }
    }

    private async Task ReleaseAsync()
    {
        // Remove the visual on the UI thread, before releasing any imported
        // images. Await queued GPU presents asynchronously (no UI deadlock).
        if (_compositionVisual is not null)
        {
            try { ElementComposition.SetElementChildVisual(this, null); }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                DiagnosticsLog.LogIgnored("D3D11 viewer visual detach", ex);
            }
            _compositionVisual = null;
        }
        _frameQueued = false;
        _compositor = null;
        _interop = null;
        var frameCopies = _frames.ToArray();
        _frames.Clear();
        foreach (var frame in frameCopies)
            await RetireFrameAsync(frame);
        if (_retiringFrames.Count != 0)
        {
            await Task.WhenAll(_retiringFrames);
            _retiringFrames.Clear();
        }
        try { _surface?.Dispose(); }
        catch (Exception ex) { DiagnosticsLog.LogIgnored("D3D11 composition surface release", ex); }
        _surface = null;
        _parameters?.Dispose();
        _parameters = null;
        _pixelShader?.Dispose();
        _pixelShader = null;
        _vertexShader?.Dispose();
        _vertexShader = null;
        _context?.Dispose();
        _context = null;
        _device?.Dispose();
        _device = null;
        _deviceName = "";
    }

    private sealed class SharedFrame : IAsyncDisposable
    {
        private readonly Texture2D _texture;
        private readonly KeyedMutex _mutex;
        private readonly ICompositionGpuInterop _interop;
        private readonly CompositionDrawingSurface _surface;
        private readonly IntPtr _sharedHandle;
        private ICompositionImportedGpuImage? _imported;
        private Task? _pending;
        private bool _acquired;

        public PixelSize Size { get; }
        public RenderTargetView RenderTarget { get; }
        public bool CanReuse => !_acquired &&
            (_pending is null || _pending.IsCompletedSuccessfully);
        public Exception? PresentFailure => _pending switch
        {
            { IsFaulted: true } => _pending.Exception,
            { IsCanceled: true } => new TaskCanceledException(
                "Avalonia cancelled a pending D3D11 texture presentation."),
            _ => null
        };
        public bool ImportedLost => _imported?.IsLost == true;

        public SharedFrame(D3DDevice device, PixelSize size,
            ICompositionGpuInterop interop, CompositionDrawingSurface surface)
        {
            Size = size;
            _interop = interop;
            _surface = surface;
            var texture = new Texture2D(device, new Texture2DDescription
            {
                Width = size.Width,
                Height = size.Height,
                Format = Format.B8G8R8A8_UNorm,
                ArraySize = 1,
                MipLevels = 1,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                CpuAccessFlags = CpuAccessFlags.None,
                OptionFlags = ResourceOptionFlags.SharedKeyedmutex
            });
            KeyedMutex? mutex = null;
            RenderTargetView? target = null;
            try
            {
                mutex = texture.QueryInterface<KeyedMutex>();
                using (var dxgi = texture.QueryInterface<DxgiResource>())
                    _sharedHandle = dxgi.SharedHandle;
                target = new RenderTargetView(device, texture);
                _texture = texture;
                _mutex = mutex;
                RenderTarget = target;
            }
            catch
            {
                target?.Dispose();
                mutex?.Dispose();
                texture.Dispose();
                throw;
            }
        }

        public void Begin()
        {
            if (!CanReuse)
                throw new InvalidOperationException("GPU surface is still in use.");
            // Completion of the last present guarantees compositor release.
            // The bound is defensive against stalled drivers.
            _mutex.Acquire(0, 100);
            _acquired = true;
        }

        public void Present()
        {
            _mutex.Release(1);
            _acquired = false;
            _imported ??= _interop.ImportImage(
                new PlatformHandle(_sharedHandle,
                    KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle),
                new PlatformGraphicsExternalImageProperties
                {
                    Width = Size.Width,
                    Height = Size.Height,
                    Format = PlatformGraphicsExternalImageFormat.B8G8R8A8UNorm
                });
            _pending = _surface.UpdateWithKeyedMutexAsync(_imported, 1, 0);
        }

        public void Abort()
        {
            if (!_acquired) return;
            _mutex.Release(0);
            _acquired = false;
        }

        public async ValueTask DisposeAsync()
        {
            if (_pending is not null)
            {
                try { await _pending; }
                catch (Exception ex) { DiagnosticsLog.LogIgnored("D3D11 compositor present", ex); }
            }
            if (_imported is not null)
            {
                try { await _imported.DisposeAsync(); }
                catch (Exception ex) { DiagnosticsLog.LogIgnored("D3D11 import release", ex); }
                _imported = null;
            }
            RenderTarget.Dispose();
            _mutex.Dispose();
            _texture.Dispose();
        }
    }
}
