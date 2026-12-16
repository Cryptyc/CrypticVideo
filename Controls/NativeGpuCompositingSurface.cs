using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrypticVideo.Services;
using CrypticVideo.Models;

namespace CrypticVideo.Controls;

/// <summary>
/// Phase 4 multi-layer GPU compositor: persistent D3D11VA sources, HLSL
/// compositing passes, and Avalonia keyed-mutex GPU texture presentation.
/// The CPU FFmpeg preview remains underneath for instant safe fallback.
/// </summary>
internal sealed class NativeGpuCompositingSurface : Control
{
    private const int PoolSize = NativeGpuCompositor.MaximumSurfaces;
    private readonly Task?[] _pending = new Task?[PoolSize];
    private readonly ICompositionImportedGpuImage?[] _imported =
        new ICompositionImportedGpuImage?[PoolSize];
    private readonly DispatcherTimer _resize = new()
        { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer _idleTrim = new()
        { Interval = TimeSpan.FromSeconds(2) };
    private bool _trimmedSinceFrame;
    private bool _idleTrimming;
    private CompositionDrawingSurface? _surface;
    private CompositionDrawingSurface? _stillStaging;
    private Task _transferRetirement = Task.CompletedTask;
    private long _transferRetirementStarted;
    private long _preparedAt;
    internal Func<Task>? BeforeReservationCloseForTest { get; set; }
    internal Task ReservationRetirement => Volatile.Read(ref _transferRetirement);
    internal object? PresentedSurfaceForTest => _surface;
    internal GpuCompositePlan? PresentedRollingPlan { get; private set; }
    internal Func<Task>? BeforeStartupOpenForTest { get; set; }
    private CompositionSurfaceVisual? _visual;
    private ICompositionGpuInterop? _interop;
    private NativeGpuCompositor? _compositor;
    private GpuCompositePlan? _plan;
    internal Func<double, GpuCompositePlan?>? RollingPlan { get; set; }
    internal Func<double, (GpuCompositePlan Plan, double Boundary)?>? UpcomingRollingPlan { get; set; }
    internal bool RollingSoftwareFallback { get; set; }
    private GpuCompositePlan? _rollingTarget;
    private GpuCompositePlan? _warmedPlan;
    private Task _warmTask = Task.CompletedTask;
    private CancellationTokenSource? _warmCancellation;
    private long _warmRetryAt;
    private long _warmStarted;
    private long _lifecycle;
    private readonly DispatcherTimer _watchdog = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly long[] _pendingStarted = new long[PoolSize];
    private NativeGpuCompositor.DecoderReservation? _preparedLookahead;
    private GpuWorkloadAdmission.PreviewPreparation? _preparedAdmission;
    private CancellationTokenRegistration _preparedWithdrawal;
    private string[] _boundPaths = Array.Empty<string>();
    private bool _boundResidencyKnown;
    // Opt-in Windows smoke harness only; no hooks are installed by the editor.
    internal Func<CancellationToken, Task>? BeforeLookaheadOpenForTest { get; set; }
    internal Func<Task>? PresentationFenceForTest { get; set; }
    internal Func<Task>? BeforeNativeRenderForTest { get; set; }
    internal Func<Task>? BeforeResizeRestartForTest { get; set; }
    internal Func<Task>? BeforeRetirementForTest { get; set; }
    internal bool HasPreparedLookahead => _preparedLookahead is not null;
    internal bool HasPendingStill => _latestStillTime.HasValue || _lastStillTime.HasValue;

    internal void HideRollingFallback()
    {
        // Software owns this seek. A queued retry or quality resize must
        // never resurrect a previous native still.
        if (_pausedQuality)
        {
            CancelPendingStillTime();
            _resize.Stop();
        }
        if (_rollingTarget is not null)
        {
            _rollingTarget = null;
            ++_planEpoch;
            InvalidateScopes();
            _lastSubmittedAudioFrame = -1;
        }
        PresentedRollingPlan = null;
        IsVisible = false;
    }

    private void PrepareUpcoming(double time, GpuCompositePlan? current)
    {
        if (_warmTask.IsFaulted)
        {
            Fail("Native decoder reservation cleanup failed.");
            return;
        }
        if (!_warmTask.IsCompleted || !ReservationRetirement.IsCompletedSuccessfully) return;
        var upcoming = UpcomingRollingPlan?.Invoke(time);
        var next = upcoming?.Plan;
        if (_preparedLookahead is not null)
        {
            if (!GpuMemoryPressured && _preparedAdmission?.Token.IsCancellationRequested == false &&
                (ReferenceEquals(current, _warmedPlan) || ReferenceEquals(next, _warmedPlan))) return;
            RetirePreparedLookahead();
            return;
        }
        if (GpuMemoryPressured || Stopwatch.GetTimestamp() < _warmRetryAt ||
            next is null || ReferenceEquals(next, _warmedPlan)) return;
        // Preserve multiplicity: two stages using the same path require two
        // independent decoder leases. Warm every video stage not already bound.
        // Requested topology is not residency. Only a completed native
        // frame provides evidence; idle trim and in-flight rebind invalidate it.
        var existing = _boundResidencyKnown && !_rendering
            ? _boundPaths.ToList() : new List<string>();
        var paths = new List<string>();
        var stages = new List<int>();
        for (int stage = 0; stage < next.SourcePaths.Count; stage++)
        {
            var path = next.SourcePaths[stage];
            if (string.IsNullOrEmpty(path) || path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) continue;
            var index = existing.FindIndex(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            if (index >= 0) existing.RemoveAt(index);
            else { paths.Add(path); stages.Add(stage); }
        }
        if (paths.Count == 0 || upcoming is not { } boundary) return;
        var (times, layers) = next.Evaluate(boundary.Boundary);
        var boundaryTimes = stages.Select(i => times[i]).ToArray();
        var boundaryLayers = stages.Select(i => layers[i]).ToArray();
        _warmCancellation?.Dispose();
        var cancel = _warmCancellation = new CancellationTokenSource();
        var generation = _generation;
        var size = _size;
        _warmStarted = Stopwatch.GetTimestamp();
        _warmTask = PrepareUpcomingAsync(next, paths.ToArray(), boundaryTimes, boundaryLayers, size, generation, cancel.Token);
    }

    private async Task PrepareUpcomingAsync(GpuCompositePlan next, string[] paths,
        double[] times, GpuLayerConstants[] layers, PixelSize size, int generation, CancellationToken token)
    {
        var admission = GpuWorkloadAdmission.Shared.TryBeginPreviewPreparation();
        if (admission is null)
        {
            _warmRetryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 4;
            return;
        }
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token, admission.Token);
        // Surface shutdown can happen while native OpenPaths is still
        // blocked. Shorten the scheduler deadline even if the dispatcher
        // watchdog has already stopped.
        using var withdrawal = token.Register(admission.RequestWithdrawal);
        NativeGpuCompositor.DecoderReservation? warm = null;
        try
        {
            // Keep the completed private decoder session reserved until the
            // active compositor transfers its matching decoder leases.
            if (BeforeLookaheadOpenForTest is { } beforeOpen)
                await beforeOpen(attempt.Token);
            warm = await Task.Run(async () =>
            {
                attempt.Token.ThrowIfCancellationRequested();
                using var leases = new IntermediateDependencies(paths, attempt.Token);
                var session = NativeGpuCompositor.DecoderReservation.Open(size.Width, size.Height);
                try
                {
                    for (int i = 0; i < paths.Length; i++)
                    {
                        attempt.Token.ThrowIfCancellationRequested();
                        // Bracket requests have no single exact PTS to prewarm.
                        // Reserve the decoder only; the compositor certifies the pair.
                        session.Prepare(paths[i], layers[i].Additional.W>=4?-1:times[i],
                            layers[i].Additional.W is 1 or 2 or 3);
                    }
                    attempt.Token.ThrowIfCancellationRequested();
                    return session;
                }
                catch
                {
                    await admission.RetireAsync(() => Task.Run(session.DisposeUnpooled));
                    throw;
                }
            }, attempt.Token);
            if (generation == _generation && !attempt.IsCancellationRequested)
            {
                _preparedAt = Stopwatch.GetTimestamp();
                _preparedLookahead = warm;
                _preparedAdmission = admission;
                _warmedPlan = next;
                // Dispatch withdrawal even when paused with no new deadlines.
                _preparedWithdrawal = admission.Token.Register(() =>
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (generation == _generation &&
                            ReferenceEquals(_preparedAdmission, admission))
                            RetirePreparedLookahead();
                    }));
                warm = null;
            }
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested && !admission.IsQuarantined) { }
        catch (Exception ex)
        {
            // Do not treat a failed native close as a normal open failure.
            if (admission.IsQuarantined) throw;
            if (generation == _generation)
                _warmRetryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2;
            DiagnosticsLog.LogIgnored("Rolling decoder lookahead", ex);
        }
        finally
        {
            if (warm is not null)
                await admission.RetireAsync(() => Task.Run(warm.DisposeUnpooled));
            if (!ReferenceEquals(_preparedAdmission, admission) && !admission.IsQuarantined)
                admission.Dispose();
        }
    }

    private void QueueTransferredRetirement(NativeGpuCompositor.DecoderReservation? prepared,
        GpuWorkloadAdmission.PreviewPreparation? admission)
    {
        if (prepared is null && admission is null) return;
        // Called by the serialized native worker immediately after transfer.
        // The independent warm device is no longer read by the active renderer.
        // Keep admission until close succeeds; a failed close fails closed.
        var beforeClose = BeforeReservationCloseForTest;
        Volatile.Write(ref _transferRetirementStarted, Stopwatch.GetTimestamp());
        var cleanup = RetireReservationAsync(prepared, admission, beforeClose);
        Volatile.Write(ref _transferRetirement, cleanup);
    }

    private static Task RetireReservationAsync(NativeGpuCompositor.DecoderReservation? prepared,
        GpuWorkloadAdmission.PreviewPreparation? admission, Func<Task>? beforeClose = null)
    {
        if (admission is null)
        {
            if (prepared is not null)
                throw new InvalidOperationException("Native reservation has no admission owner.");
            return Task.CompletedTask;
        }
        return admission.RetireAsync(() => Task.Run(async () =>
        {
            if (beforeClose is not null) await beforeClose();
            prepared?.DisposeUnpooled();
        }));
    }

    private void RetirePreparedLookahead()
    {
        var stale = _preparedLookahead;
        var admission = _preparedAdmission;
        _preparedLookahead = null;
        _preparedAdmission = null;
        _warmedPlan = null;
        _preparedWithdrawal.Dispose();
        var previous = _warmTask;
        _warmStarted = Stopwatch.GetTimestamp();
        _warmTask = RetireAsync();
        async Task RetireAsync()
        {
            // Join preparation before retiring, but never discard a fault.
            // A published reservation is normally backed by a completed task.
            await previous;
            await RetireReservationAsync(stale, admission, BeforeReservationCloseForTest);
        }
    }
    private Task _worker = Task.CompletedTask;
    private Task _teardown = Task.CompletedTask;
    private Task _retirement = Task.CompletedTask;
    private Task _startupRetirement = Task.CompletedTask;
    internal Task ResourceRetirement => Task.WhenAll(_retirement, _startupRetirement);
    private static readonly TimeSpan RecoveryLimit = TimeSpan.FromSeconds(3);

    // A driver call cannot safely be aborted in-process. Withdraw the
    // visible session promptly, keep its resources owned by its drain task,
    // and reject native restart until that task actually releases them.
    internal static async Task<bool> WaitForGpuDrainAsync(Task drain, TimeSpan limit)
    {
        try { await drain.WaitAsync(limit); return true; }
        catch (TimeoutException) { return false; }
    }

    private static async Task CompleteLateOpenAsync(Task<NativeGpuCompositor> opening,
        TaskCompletionSource finished)
    {
        try
        {
            var late = await opening;
            await Task.Run(late.DisposeUnpooled);
        }
        catch (Exception ex)
        {
            DiagnosticsLog.LogIgnored("Late GPU startup retirement", ex);
            if (opening.IsCompletedSuccessfully) { finished.TrySetException(ex); return; }
        }
        finished.TrySetResult();
    }
    private PixelSize _size;
    private ViewerSignalMode _signalMode = ViewerSignalMode.Clean;
    private float _zebraThreshold = .90f;
    internal Func<bool>? ScopesRequested { get; set; }
    internal event Action<ColorScopeSample>? ScopesReady;
    internal event Action? ScopesInvalidated;
    private void InvalidateScopes()
    {
        _scopeTicket=null; _scopePoll.Stop(); _lastScopeRequestAt=0;
        ScopesInvalidated?.Invoke();
    }
    private long _lastScopeRequestAt;
    private long _lastScopePlanEpoch = -1;
    private long _lastScopeStillEpoch = -1;
    private sealed record ScopeTicket(int Generation,long Plan,long Still,long Monitor,long Started);
    private ScopeTicket? _scopeTicket;
    private readonly DispatcherTimer _scopePoll = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private long _monitorEpoch;
    private long _lastSubmittedMonitorEpoch = -1;
    /// <summary>Viewer-only D3D11 shader monitoring, NEVER stored in the
    /// project, rendered cache or export. Values describe the BGRA8
    /// display-referred output, including tone-mapped HDR preparation.</summary>
    internal void ConfigureMonitoring(ViewerSignalMode mode, double zebraThreshold)
    {
        var nextMode = Enum.IsDefined(mode) ? mode : ViewerSignalMode.Clean;
        var nextThreshold = ProfessionalViewerPolicy.ClampZebraThreshold(zebraThreshold);
        if (_signalMode == nextMode && _zebraThreshold == nextThreshold) return;
        _signalMode = nextMode;
        _zebraThreshold = nextThreshold;
        ++_monitorEpoch;
        InvalidateScopes();
        _lastSubmittedAudioFrame = -1;
    }

    private PreviewResolutionMode _qualityMode = PreviewResolutionMode.Adaptive;
    private SequenceSettings _monitorSettings = SequenceSettings.Default;
    private bool _pausedQuality;
    private int _slowWindows;
    private int _transportSlowWindows;
    private readonly GpuPreviewWorkloadBudget _gpuWorkload = new();
    private double _lastNativeWallMs;
    internal double EstimatedNativeRenderWallMs => _lastNativeWallMs;
    private long _lastMemorySampleAt;
    internal bool GpuMemoryPressured => _ready && _gpuWorkload.MemoryPressured &&
        _lastMemorySampleAt != 0 &&
        Stopwatch.GetElapsedTime(_lastMemorySampleAt) < TimeSpan.FromSeconds(3);
    internal int WorkloadSlowWindows => _gpuWorkload.SlowWindows;
    // Largest output height this device has actually opened after a larger
    // size failed (0 = no known limit). Keeps a 4K attempt that runs out of
    // texture memory from turning GPU FX off on every pause.
    private int _heightCap;
    // Last paused still time, kept after it was presented so a deferred
    // quality upgrade can re-render the same frame at the new size.
    private double? _lastStillTime;
    private int _generation;
    // Parameter epochs are independent of decoder/surface generations.
    // They tell FrameSubmitted listeners whether a frame shows the plan
    // installed by the latest live graph swap.
    private long _planEpoch;
    private int _nextSlot;
    private int _lastPresentedSlot = -1;
    private int _busyCount;
    // Latest rational audio-clock frame is updated even when the native
    // worker is busy. Once that worker completes, frames more than two
    // audio deadlines behind are discarded without touching Avalonia.
    private int _latestAudioFrame = -1;
    private int _lastSubmittedAudioFrame = -1;
    // Actual last native image queued for Avalonia, NOT the latest audio
    // deadline and not a frame which was discarded before presentation.
    private int _lastPresentedAudioFrame = -1;
    private long _lastSubmittedPlanEpoch = -1;
    private bool _ready;
    private bool _rendering;
    private long _renderStarted;
    private long _lastAdmittedAt;
    private long _lastGpuPresentationAt;
    private long _stillLatencyStart;
    private long _stillLatencyEpoch;
    private long _frames;
    // Coalesce rapid paused scrubs to ONE pending native frame. Live
    // playback deadlines never enter this queue; they drop when busy.
    private double? _latestStillTime;
    // Each new paused target supersedes a pending native render. GPU output
    // from an older target is discarded via the existing keyed-mutex ABI,
    // never briefly flashed over the latest scrub position.
    private long _stillRequestEpoch;
    private readonly DispatcherTimer _stillRetry = new()
        { Interval = TimeSpan.FromMilliseconds(25) };

    public event Action<string>? Ready;
    public event Action<string>? Failed;
    /// <summary>(timeline time, active layers, frame count, rendered with
    /// the current plan). The flag is false for a frame whose render began
    /// before the latest <see cref="TrySwapPlan"/>.</summary>
    public event Action<double, int, long, bool>? FrameSubmitted;
    public bool IsReady => _ready;
    public PixelSize OutputSize => _size;
    /// <summary>True when the configured quality needs a different output
    /// size, i.e. ApplyQualityNowAsync would rebuild the native session.</summary>
    public bool NeedsResize => _ready && TargetSize() != _size;

    /// <summary>Install new immutable shader parameters without touching the
    /// native decoder, output textures, queued audio or playback scheduler.
    /// Call on the UI thread; render requests snapshot one plan per frame.</summary>
    public bool TrySwapPlan(GpuCompositePlan next)
    {
        if (!_ready || _plan is null || _compositor is null ||
            !GpuLivePlanCompatibility.CanSwap(_plan, next, _compositor.SupportsStillRebinding))
            return false;
        _plan = next;
        ++_planEpoch;
        InvalidateScopes();
        // A live parameter swap changes the complexity of the shader graph.
        // Recalibrate against the next native frames without restarting
        // decoders, the GPU texture pool, or the master audio clock.
        _gpuWorkload.ResetTiming();
        _lastNativeWallMs = 0;
        _transportSlowWindows = 0;
        _slowWindows = GpuMemoryPressured ? _gpuWorkload.SlowWindows : 0;
        _lastSubmittedAudioFrame = -1;
        _lastPresentedAudioFrame = -1;
        // A paused old request must not retry after the current edit.
        CancelPendingStillTime();
        return true;
    }

    // Reconfiguration happens only on an explicit quality/seek/viewport
    // change. Telemetry is remembered but never tears down a GPU compositor
    // in the middle of an audio-clock playback generation.
    public void ObservePlaybackPressure(int slowIntervals)
    {
        _transportSlowWindows = Math.Clamp(slowIntervals, 0, 4);
        _slowWindows = GpuPreviewWorkloadBudget.EffectiveSlowWindows(
            _transportSlowWindows, _gpuWorkload.SlowWindows);
    }

    public void ConfigureQuality(PreviewResolutionMode mode,
        SequenceSettings settings, bool paused)
    {
        _qualityMode = mode;
        _monitorSettings = settings;
        _pausedQuality = paused;
        // Live audio-clock playback must never tear down its D3D11
        // textures for a size change. ApplyQualityNowAsync runs before
        // playback starts; paused output may resize after the debounce.
        if (_ready && paused && TargetSize() != _size)
        {
            _resize.Stop();
            _resize.Start();
        }
    }

    public NativeGpuCompositingSurface()
    {
        IsVisible = false;
        IsHitTestVisible = false;
        _watchdog.Tick += (_, _) =>
        {
            if (!_ready) return;
            if (GpuWorkloadAdmission.Shared.NativeQuarantineReason is { } reason)
            {
                Fail("Native GPU reservation quarantined: " + reason);
                return;
            }
            if (_rendering && _renderStarted != 0 &&
                Stopwatch.GetElapsedTime(_renderStarted) >= TimeSpan.FromSeconds(5))
            {
                Fail("Native GPU operation watchdog expired; software preview restored.");
                return;
            }
            if (_warmTask.IsFaulted)
            {
                Fail("Native decoder reservation cleanup failed.");
                return;
            }
            if (!_warmTask.IsCompleted && _warmStarted != 0 &&
                Stopwatch.GetElapsedTime(_warmStarted) >= TimeSpan.FromSeconds(5))
            {
                Fail("Native decoder preparation watchdog expired; software preview restored.");
                return;
            }
            var transfer = ReservationRetirement;
            if (transfer.IsFaulted ||
                (!transfer.IsCompleted && Stopwatch.GetElapsedTime(
                    Volatile.Read(ref _transferRetirementStarted)) >= TimeSpan.FromSeconds(5)))
            {
                Fail("Native decoder reservation retirement stalled or failed.");
                return;
            }
            // A paused boundary must not reserve a decoder indefinitely.
            // Do not wait for another video deadline to release it.
            if (_preparedLookahead is not null && _preparedAt != 0 &&
                Stopwatch.GetElapsedTime(_preparedAt) >= TimeSpan.FromSeconds(3))
                RetirePreparedLookahead();
            for (int slot = 0; slot < PoolSize; slot++)
            {
                if (_pending[slot] is { } pending &&
                    (pending.IsFaulted || pending.IsCanceled ||
                     (!pending.IsCompleted && _pendingStarted[slot] != 0 &&
                      Stopwatch.GetElapsedTime(_pendingStarted[slot]) >= RecoveryLimit)))
                {
                    Fail("Native GPU presentation watchdog expired or failed.");
                    return;
                }
            }
        };
        _scopePoll.Tick += (_, _) =>
        {
            if (_scopeTicket is not { } ticket || !ScopeTicketCurrent(ticket))
            { if (_scopeTicket is not null) InvalidateScopes(); else _scopePoll.Stop(); return; }
            if (!_pausedQuality || _rendering || _compositor is not { } renderer) return;
            _rendering=true;
            _renderStarted=Stopwatch.GetTimestamp();
            _worker=PollScopeAsync(renderer,ticket);
        };
        _idleTrim.Tick += (_, _) =>
        {
            if (!_ready || !_pausedQuality || _rendering || _trimmedSinceFrame ||
                _latestStillTime is not null || _compositor is not { } renderer ||
                _lastAdmittedAt == 0 ||
                Stopwatch.GetElapsedTime(_lastAdmittedAt) < TimeSpan.FromSeconds(10))
                return;
            _trimmedSinceFrame = true;
            _boundResidencyKnown = false;
            _idleTrimming = true;
            _rendering = true;
            _renderStarted = Stopwatch.GetTimestamp();
            _worker = TrimPausedAsync(renderer, _generation);
        };
        _stillRetry.Tick += (_, _) =>
        {
            if (!_ready || _latestStillTime is not { } latest)
            {
                _stillRetry.Stop();
                return;
            }
            if (RequestTimeCore(latest, audioDeadline: false))
            {
                _latestStillTime = null;
                _stillRetry.Stop();
            }
        };
        _resize.Tick += async (_, _) =>
        {
            _resize.Stop();
            var plan = _plan;
            if (!_ready || !_pausedQuality || plan is null ||
                TargetSize() == _size) return;
            // Re-render the paused frame at the new size; during playback
            // only a still that was still waiting is carried over.
            var pendingStill = _latestStillTime ??
                (_pausedQuality ? _lastStillTime : null);
            var stillEpoch = _stillRequestEpoch;
            var operation = ++_lifecycle;
            try
            {
                if (await RestartAtTargetSizeAsync(plan, operation) && pendingStill is { } time &&
                    operation == _lifecycle && stillEpoch == _stillRequestEpoch)
                    RequestStillTime(time);
            }
            catch (Exception ex)
            {
                if (operation == _lifecycle)
                    Fail("GPU compositor resize recovery failed: " + ex.Message);
            }
        };
    }

    private async Task TrimPausedAsync(NativeGpuCompositor renderer, int generation)
    {
        try
        {
            var count = await Task.Run(renderer.TrimPausedResources);
            RendererProfiler.Observe("Native paused texture evictions", count);
        }
        catch (Exception ex)
        {
            if (generation == _generation) Fail("GPU idle trim failed: " + ex.Message);
        }
        finally
        {
            if (generation == _generation)
            {
                _idleTrimming = false;
                _rendering = false;
                _renderStarted = 0;
            }
        }
    }

    private void UpdateVisualPlacement()
    {
        if (_visual is null) return;
        // Match Image.Stretch=Uniform beneath this overlay. The native
        // renderer has a 16:9 canvas; filling a freely resized dock would
        // otherwise stretch the picture and change apparent geometry.
        var width = Math.Min(Bounds.Width, Bounds.Height * 16d / 9d);
        var height = Math.Min(Bounds.Height, Bounds.Width * 9d / 16d);
        _visual.Size = new Vector(Math.Max(0, width), Math.Max(0, height));
        _visual.Offset = new Vector3D(
            Math.Max(0, (Bounds.Width - width) / 2),
            Math.Max(0, (Bounds.Height - height) / 2), 0);
    }

    private PixelSize TargetSize()
    {
        var scaling = this.GetVisualRoot()?.RenderScaling ?? 1;
        var physical = PixelSize.FromSize(Bounds.Size, scaling);
        var target = HighFidelityPreviewPolicy.NativeResolution(
            physical.Width, physical.Height,
            _monitorSettings.Width, _monitorSettings.Height,
            _qualityMode, _pausedQuality, _slowWindows);
        if (_heightCap > 0 && target.Height > _heightCap)
            return new PixelSize(_heightCap * 16 / 9, _heightCap);
        return new PixelSize(target.Width, target.Height);
    }

    /// <summary>
    /// Rebuild the native session at TargetSize. When a LARGER size than the
    /// working one fails to open (texture memory, video-processor limits),
    /// remember that limit and reopen at the previous size instead of
    /// reporting a failure that would switch GPU FX off.
    /// </summary>
    private async Task<bool> RestartAtTargetSizeAsync(GpuCompositePlan plan, long operation)
    {
        if (operation != _lifecycle) return false;
        var previous = _size;
        await StopCoreAsync();
        if (operation != _lifecycle) return false;
        if (BeforeResizeRestartForTest is { } beforeRestart) await beforeRestart();
        if (operation != _lifecycle) return false;
        var target = TargetSize();
        var larger = previous.Height > 0 && target.Height > previous.Height;
        if (await StartCoreAsync(plan, target, reportFailure: !larger, operation: operation))
            return operation == _lifecycle && _ready;
        if (!larger || operation != _lifecycle) return false;
        _heightCap = previous.Height;
        DiagnosticsLog.Write($"Native GPU output {target.Width}×{target.Height} " +
            $"could not be opened; limited to {previous.Width}×{previous.Height}.");
        await StopCoreAsync();
        return operation == _lifecycle &&
            await StartCoreAsync(plan, previous, reportFailure: true, operation: operation);
    }

    /// <summary>
    /// Quality is applied before starting an audio-clock playback generation.
    /// This avoids tearing down shared textures while audio is running.
    /// </summary>
    public async Task<bool> ApplyQualityNowAsync()
    {
        // A previous paused frame may have queued a 4K resize. Always
        // cancel that timer, even if the requested playback size matches
        // the existing surface, or it would tear down live GPU playback.
        var operation = ++_lifecycle;
        _resize.Stop();
        CancelPendingStillTime();
        // Idle trimming is maintenance, not a video frame. Join before
        // starting a new audio clock so it cannot steal its first deadline.
        if (_idleTrimming && !await WaitForGpuDrainAsync(_worker, RecoveryLimit))
        {
            if (operation == _lifecycle)
                Fail("GPU idle trim did not finish; software preview restored.");
            return false;
        }
        if (operation != _lifecycle || !_ready) return false;
        if (TargetSize() == _size) return true;
        var plan = _plan;
        return plan is not null && await RestartAtTargetSizeAsync(plan, operation);
    }

    public Task<bool> StartAsync(GpuCompositePlan plan) =>
        StartCoreAsync(plan, null, reportFailure: true, operation: ++_lifecycle);

    private async Task<bool> StartCoreAsync(GpuCompositePlan plan,
        PixelSize? forcedSize, bool reportFailure, long operation)
    {
        await _teardown;
        if (operation != _lifecycle) return false;
        if (_ready) return true;
        if (!ResourceRetirement.IsCompletedSuccessfully)
        {
            Unsupported("A previous GPU session has not retired. Software preview remains active.");
            return false;
        }
        if (!GpuWorkloadAdmission.Shared.TryInteractiveNative())
        {
            Unsupported(GpuWorkloadAdmission.Shared.NativeQuarantineReason is {} reason?
                "Native GPU work quarantined until editor restart: "+reason:
                "A GPU tracking session is retiring; software preview remains active.");
            return false;
        }
        if (!OperatingSystem.IsWindows() || !NativeGpuDecoder.IsInstalled)
        {
            Unsupported("Native GPU compositor requires the optional Windows " +
                "FFmpeg 9 shared-library bridge. Build with " +
                "-p:BuildNativeGpuDecoder=true.");
            return false;
        }
        if (this.GetVisualRoot() is null)
        {
            Unsupported("Native GPU compositor must be attached to a viewer.");
            return false;
        }

        var generation = ++_generation;
        // A wholly new source plan has no predictive cost history. A
        // quality-only restart keeps its own measured workload so adaptive
        // sizing has meaningful evidence at the next safe boundary.
        if (forcedSize is null)
        {
            _gpuWorkload.Reset();
            _lastMemorySampleAt = 0;
            _lastNativeWallMs = 0;
            // A completely new native plan must not inherit transport
            // pressure from a different graph/playback generation.
            _transportSlowWindows = 0;
            _slowWindows = 0;
        }
        _size = forcedSize ?? TargetSize();
        _plan = plan;
        ++_planEpoch;
        IsVisible = true;
        NativeGpuCompositor? created = null;
        TaskCompletionSource? openFinished = null;
        bool lateOpen = false;
        try
        {
            var self = ElementComposition.GetElementVisual(this) ??
                throw new NotSupportedException("Avalonia composition backend unavailable.");
            var engine = self.Compositor;
            async Task<ICompositionGpuInterop?> GetInteropAsync() =>
                await engine.TryGetCompositionGpuInterop();
            var interop = await GetInteropAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (interop is null ||
                !interop.SupportedImageHandleTypes.Contains(
                    KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle))
                throw new NotSupportedException(
                    "The selected Avalonia graphics backend cannot import D3D11 shared textures.");
            if (operation != _lifecycle || generation != _generation || this.GetVisualRoot() is null)
                return false;

            if (BeforeStartupOpenForTest is { } beforeOpen) await beforeOpen();
            if (operation != _lifecycle || generation != _generation || this.GetVisualRoot() is null)
                return false;
            var size = _size;
            var opening = Task.Run(() =>
                NativeGpuCompositor.Open(plan, size.Width, size.Height));
            // Publish the in-flight owner before waiting so StopAsync can
            // protect its source leases even if startup is superseded.
            openFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _startupRetirement = openFinished.Task;
            try
            {
                created = await opening.WaitAsync(TimeSpan.FromSeconds(5));
                if (operation != _lifecycle || generation != _generation)
                    return false; // finally retains startup ownership until disposal
            }
            catch (TimeoutException)
            {
                lateOpen = true;
                _ = CompleteLateOpenAsync(opening, openFinished);
                throw;
            }
            if (created is null) return false;
            if (operation != _lifecycle || generation != _generation || this.GetVisualRoot() is null)
                return false;

            if (RollingPlan is not null && !created.SupportsRollingRebinding)
                throw new NotSupportedException("Rebuild the native GPU DLL for rolling cache playback.");
            _compositor = created;
            _boundPaths = plan.SourcePaths.ToArray();
            _boundResidencyKnown = true;
            created = null;
            _rollingTarget = null;
            _warmedPlan = null;
            _warmRetryAt = 0;
            if (RollingPlan is not null) IsVisible = false;
            _surface = engine.CreateDrawingSurface();
            _stillStaging = engine.CreateDrawingSurface();
            _visual = engine.CreateSurfaceVisual();
            _visual.Surface = _surface;
            UpdateVisualPlacement();
            _interop = interop;
            ElementComposition.SetElementChildVisual(this, _visual);
            _ready = true;
            _trimmedSinceFrame = false;
            _idleTrim.Start();
            _watchdog.Start();
            _rendering = false;
            _renderStarted = 0;
            _lastAdmittedAt = Stopwatch.GetTimestamp();
            _lastGpuPresentationAt = 0;
            _nextSlot = 0;
            _lastPresentedSlot = -1;
            _busyCount = 0;
            _latestAudioFrame = -1;
            _lastSubmittedAudioFrame = -1;
            _lastPresentedAudioFrame = -1;
            _lastSubmittedPlanEpoch = -1;
            _frames = 0;
            Ready?.Invoke("HLSL native GPU composition · " + plan.Layers.Count +
                " source(s) · " + size.Width + "×" + size.Height +
                " · three output textures");
            return operation == _lifecycle && _ready;
        }
        catch (Exception ex)
        {
            if (operation != _lifecycle || generation != _generation) return false;
            if (reportFailure)
                Fail("Native GPU compositor unavailable: " + ex.Message);
            else
            {
                // The caller retries at a smaller size; don't announce a
                // failure that would make the window drop the GPU plan.
                DiagnosticsLog.LogIgnored("Native GPU compositor open at " +
                    _size.Width + "×" + _size.Height, ex);
                _ready = false;
                IsVisible = false;
            }
            return false;
        }
        finally
        {
            // Superseded startup must not return decoders to a reset pool.
            try
            {
                if (created is not null) await Task.Run(created.DisposeUnpooled);
                if (!lateOpen) openFinished?.TrySetResult();
            }
            catch (Exception ex)
            {
                openFinished?.TrySetException(ex);
                DiagnosticsLog.LogIgnored("GPU startup disposal failed; session quarantined", ex);
            }
        }
    }

    private void Unsupported(string message)
    {
        RendererProfiler.Fallback();
        Failed?.Invoke(message);
    }

    /// <summary>
    /// Called on UI presentation callbacks already locked to the audio
    /// device. Evaluates immutable keyframes now, then does GPU work on a
    /// background worker. No decode queue can grow beyond one pending frame.
    /// </summary>
    public bool RequestTime(double timelineTime) =>
        RequestTimeCore(timelineTime, audioDeadline: !_pausedQuality);

    private bool RequestTimeCore(double timelineTime, bool audioDeadline)
    {
        var plan = _plan;
        var compositor = _compositor;
        if (!_ready || plan is null || compositor is null ||
            !double.IsFinite(timelineTime) || timelineTime < 0)
            return false;
        if (!GpuWorkloadAdmission.Shared.TryInteractiveNative())
        {
            Fail("Native GPU is quarantined or another native session is retiring.");
            return false;
        }
        var rolling = RollingPlan;
        if (rolling is not null)
        {
            var selected = rolling(timelineTime);
            PrepareUpcoming(timelineTime, selected);
            if (!_ready) return false;
            if (selected is null)
            {
                HideRollingFallback();
                return false;
            }
            if (!ReferenceEquals(_rollingTarget, selected))
            {
                _rollingTarget = selected;
                ++_planEpoch;
                InvalidateScopes();
                _lastSubmittedAudioFrame = -1;
                _lastPresentedAudioFrame = -1;
                if (RollingSoftwareFallback) IsVisible = false;
            }
            plan = selected;
        }

        var frame = PreviewSchedulingPolicy.GpuFrame(timelineTime,
            _monitorSettings.FrameRate);
        if (audioDeadline)
            // Stamp the audio clock even when native rendering is busy.
            _latestAudioFrame = frame;

        // The native timeout MUST run before duplicate coalescing. A stuck
        // render for a repeatedly requested audio frame would otherwise
        // return true forever, bypassing the five-second device watchdog.
        if (_rendering)
        {
            if (_renderStarted != 0 &&
                PreviewSchedulingPolicy.StalledGpuRender(true,
                    Stopwatch.GetElapsedTime(_renderStarted)))
                Fail("Native GPU compositor stopped responding for 5 seconds.");
            return false; // Not yet submitted to Avalonia.
        }
        if (audioDeadline && PreviewSchedulingPolicy.DuplicateGpuDeadline(
                frame, _lastSubmittedAudioFrame,
                _lastSubmittedPlanEpoch == _planEpoch &&
                _lastSubmittedMonitorEpoch == _monitorEpoch))
        {
            // A matching completed submission is reusable, but a failed
            // keyed-mutex import must not be hidden behind a duplicate hit.
            var pending = _lastPresentedSlot >= 0
                ? _pending[_lastPresentedSlot] : null;
            if (pending is { IsFaulted: true } ||
                pending is { IsCanceled: true } ||
                _lastPresentedSlot >= 0 &&
                _imported[_lastPresentedSlot]?.IsLost == true)
            {
                Fail("Avalonia lost a native GPU compositing texture.");
                return false;
            }
            if (pending is not null && _lastGpuPresentationAt != 0 &&
                PreviewSchedulingPolicy.StalledGpuImport(
                    !pending.IsCompleted,
                    Stopwatch.GetElapsedTime(_lastGpuPresentationAt)))
            {
                Fail("Native GPU texture import stalled for 3 seconds.");
                return false;
            }
            RendererProfiler.Observe("Native GPU duplicate deadline coalesced", 1);
            return true; // Already queued for the viewer.
        }
        for (var count = 0; count < PoolSize; count++)
        {
            var slot = (_nextSlot + count) % PoolSize;
            var pending = _pending[slot];
            if (pending is { IsFaulted: true } ||
                pending is { IsCanceled: true } ||
                _imported[slot]?.IsLost == true)
            {
                Fail("Avalonia lost a native GPU compositing texture.");
                return false;
            }
            if (slot == _lastPresentedSlot ||
                pending is not null && !pending.IsCompletedSuccessfully)
                continue;

            var (times, parameters) = plan.Evaluate(timelineTime);
            ProfessionalViewerPolicy.ApplyGpuMonitor(parameters, times,
                _signalMode, _zebraThreshold);
            _nextSlot = (slot + 1) % PoolSize;
            _rendering = true;
            _renderStarted = Stopwatch.GetTimestamp();
            _lastAdmittedAt = _renderStarted;
            _trimmedSinceFrame = false;
            if (audioDeadline)
            {
                _lastSubmittedAudioFrame = frame;
                _lastSubmittedPlanEpoch = _planEpoch;
                _lastSubmittedMonitorEpoch = _monitorEpoch;
            }
            NativeGpuCompositor.DecoderReservation? prepared = null;
            GpuWorkloadAdmission.PreviewPreparation? preparedAdmission = null;
            if (rolling is not null && ReferenceEquals(plan, _warmedPlan) &&
                _preparedAdmission?.Token.IsCancellationRequested == false)
            {
                prepared = _preparedLookahead;
                preparedAdmission = _preparedAdmission;
                _preparedLookahead = null;
                _preparedAdmission = null;
                _preparedWithdrawal.Dispose();
                _warmedPlan = null;
            }
            _boundResidencyKnown = false;
            _worker = RenderAndPresentAsync(compositor, _generation,
                _planEpoch, timelineTime, slot, times, parameters, plan.SourcePaths,
                _stillRequestEpoch, audioDeadline, frame, rolling is not null, prepared, preparedAdmission);
            return true;
        }
        // All output slots are busy. Drop this native frame, not the
        // audio clock or the bounded GPU texture pool. A hung Avalonia
        // keyed-mutex import cannot hold playback forever.
        if (_lastAdmittedAt != 0 &&
            Stopwatch.GetElapsedTime(_lastAdmittedAt) > TimeSpan.FromSeconds(3))
            Fail("Native GPU texture pool did not accept a frame for 3 seconds.");
        return false;
    }

    /// <summary>Paused seek and frame stepping remain entirely GPU-resident,
    /// even while a prior native frame is in flight. Only the latest target
    /// is retained, and the three-texture pool stays fixed size.</summary>
    public bool RequestStillTime(double timelineTime, long requestStarted = 0)
    {
        if (!_ready || !double.IsFinite(timelineTime) || timelineTime < 0)
            return false;
        ++_stillRequestEpoch;
        _stillLatencyEpoch = _stillRequestEpoch;
        _stillLatencyStart = requestStarted != 0 ? requestStarted : Stopwatch.GetTimestamp();
        InvalidateScopes();
        _latestStillTime = timelineTime;
        _lastStillTime = timelineTime;
        // Present at the CURRENT size immediately, so pausing or seeking
        // never blanks the viewer or reopens every decoder. A larger paused
        // tier is applied once the cursor settles (the resize timer restarts
        // on every request), then this frame is re-rendered at that size.
        if (TargetSize() != _size)
        {
            _resize.Stop();
            _resize.Start();
        }
        if (!_rendering && RequestTimeCore(timelineTime, audioDeadline: false))
        {
            _latestStillTime = null;
            _stillRetry.Stop();
        }
        else if (_ready)
            _stillRetry.Start();
        return _ready;
    }

    /// <summary>Disallow an old paused scrub from being rendered after
    /// a new real-time audio-clock playback generation starts.</summary>
    public void CancelPendingStillTime()
    {
        ++_stillRequestEpoch;
        _stillLatencyStart = 0;
        _latestAudioFrame = -1;
        _lastSubmittedAudioFrame = -1;
        _lastPresentedAudioFrame = -1;
        _latestStillTime = null;
        _lastStillTime = null;
        _stillRetry.Stop();
    }

    private bool ScopeTicketCurrent(ScopeTicket ticket) => _ready &&
        ticket.Generation==_generation && ticket.Plan==_planEpoch &&
        ticket.Still==_stillRequestEpoch && ticket.Monitor==_monitorEpoch &&
        ScopesRequested?.Invoke()==true && _signalMode==ViewerSignalMode.Clean &&
        Stopwatch.GetElapsedTime(ticket.Started)<TimeSpan.FromMilliseconds(500);

    private async Task PollScopeAsync(NativeGpuCompositor renderer,ScopeTicket ticket)
    {
        try
        {
            var sample=await Task.Run(renderer.ReadScopes);
            if (ScopeTicketCurrent(ticket) && sample is not null)
            { _scopeTicket=null; _scopePoll.Stop(); ScopesReady?.Invoke(sample); }
        }
        catch (Exception ex) { DiagnosticsLog.LogIgnored("GPU scope poll",ex); _scopeTicket=null; }
        finally { if(ticket.Generation==_generation) { _rendering=false; _renderStarted=0; } }
    }

    private async Task RenderAndPresentAsync(NativeGpuCompositor renderer,
        int generation, long planEpoch, double timelineTime, int slot,
        double[] times, GpuLayerConstants[] parameters, IReadOnlyList<string> sourcePaths,
        long stillEpoch, bool audioDeadline, int scheduledFrame, bool rolling, NativeGpuCompositor.DecoderReservation? prepared,
        GpuWorkloadAdmission.PreviewPreparation? preparedAdmission)
    {
        try
        {
            using var timer = RendererProfiler.Measure(
                "Native HLSL composition + D3D11VA conversion wall");
            var nativeStartedAt = Stopwatch.GetTimestamp();
            GpuWorkloadAdmission.Shared.ObserveInteractive(GpuMemoryPressured,
                preempt: audioDeadline);
            var scopeMonitorEpoch = _monitorEpoch;
            var requestScopes = ScopesRequested?.Invoke() == true &&
                _signalMode == ViewerSignalMode.Clean && !GpuMemoryPressured &&
                (_lastScopeRequestAt == 0 ||
                 (!audioDeadline && (_lastScopeStillEpoch != stillEpoch ||
                    _lastScopePlanEpoch != planEpoch)) ||
                 Stopwatch.GetElapsedTime(_lastScopeRequestAt) >= TimeSpan.FromMilliseconds(100));
            if (requestScopes)
            {
                _lastScopeRequestAt = Stopwatch.GetTimestamp();
                _lastScopeStillEpoch = stillEpoch;
                _lastScopePlanEpoch = planEpoch;
            }
            var previousTicket=_scopeTicket;
            var pollPrevious=previousTicket is not null && ScopeTicketCurrent(previousTicket);
            if (BeforeNativeRenderForTest is { } beforeRender) await beforeRender();
            if (generation != _generation || !_ready) return;
            var result = await Task.Run(() =>
            {
                var previousSample=pollPrevious?renderer.ReadScopes():null;
                renderer.SetScrubCache(!audioDeadline);
                try { renderer.ApplySourcePaths(sourcePaths, rolling,
                    reservation: preparedAdmission?.Token.IsCancellationRequested == true ? null : prepared); }
                finally
                {
                    QueueTransferredRetirement(prepared, preparedAdmission);
                    prepared = null;
                    preparedAdmission = null;
                }
                renderer.RequestScopes(requestScopes);
                var status = renderer.Render(times, parameters, slot,
                    out var activeLayers);
                var scopes = requestScopes && status == NativeGpuCompositor.FrameStatus.Presented
                    ? renderer.ReadScopes() : null;
                return (status, activeLayers, metrics: renderer.ReadMetrics(),
                    inputWait: renderer.ReadInputWaitMs(), scopes,previousSample);
            });
            if (generation != _generation || !_ready) return;
            _boundPaths = sourcePaths.ToArray();
            _boundResidencyKnown = result.status == NativeGpuCompositor.FrameStatus.Presented;
            // Only active video stages have proven residency; inactive
            // sources can be reclaimed by the native compositor.
            _boundPaths = sourcePaths.Where((_, i) => times[i] >= 0).ToArray();
            var currentPlan = planEpoch == _planEpoch;
            if (previousTicket is not null && ScopeTicketCurrent(previousTicket) && result.previousSample is { } oldSample)
            { _scopeTicket=null; ScopesReady?.Invoke(oldSample); }
            if(requestScopes) _scopeTicket=null;
            if ((GpuMemoryPressured || ScopesRequested?.Invoke()!=true) &&
                (_scopeTicket is not null || _lastScopeRequestAt!=0)) InvalidateScopes();
            // Compatible live effects can swap while the previous frame
            // is in flight. An old-plan completion may still be displayed,
            // but it must NOT train the new shader graph's cost estimator.
            // A memory sample describes the device, not the shader
            // parameters. Observe paused renders too; never inherit stale
            // pressure across long idle gaps or a dead compositor.
            if (_lastMemorySampleAt != 0 &&
                Stopwatch.GetElapsedTime(_lastMemorySampleAt) >= TimeSpan.FromSeconds(3))
            {
                _gpuWorkload.ResetMemory();
                _lastMemorySampleAt = 0;
            }
            var memory = result.metrics.MemoryRatio;
            _gpuWorkload.ObserveMemory(memory);
            if (memory.HasValue) _lastMemorySampleAt = Stopwatch.GetTimestamp();
            if (audioDeadline && currentPlan)
            {
                var wallMs = Stopwatch.GetElapsedTime(nativeStartedAt)
                    .TotalMilliseconds;
                _lastNativeWallMs = wallMs;
                var metrics = result.metrics;
                GpuWorkloadAdmission.Shared.ObserveInteractive(GpuMemoryPressured);
                if (result.status == NativeGpuCompositor.FrameStatus.Busy)
                    _gpuWorkload.ObserveBusy();
                else
                    _gpuWorkload.ObserveFrame(wallMs,
                        metrics.HasGpuTiming ? metrics.GpuMs : null,
                        _monitorSettings.FrameRate.Value);
                PreviewHostCounters.Request();
                var cause = PreviewBottleneckPolicy.Classify(wallMs,
                    1000d / _monitorSettings.FrameRate.Value,
                    metrics.HasGpuTiming ? metrics.GpuMs : null,
                    result.inputWait, GpuMemoryPressured, PreviewHostCounters.Current,
                    result.status == NativeGpuCompositor.FrameStatus.Busy,
                    nativeFrame: true);
                PreviewHostCounters.Publish(cause);
                if (cause is PreviewBottleneck.Cpu or PreviewBottleneck.Storage)
                    GpuWorkloadAdmission.Shared.ObserveInteractive(false);
                if (result.inputWait is { } inputWait)
                    RendererProfiler.Observe("Native demux and seek wall ms", inputWait);
                if (metrics.HasGpuTiming)
                    RendererProfiler.Observe("Native D3D11 timestamp execution ms", metrics.GpuMs);
                if (double.IsFinite(metrics.DecodeMs) && metrics.DecodeMs >= 0)
                    RendererProfiler.Observe("Native decoder preparation wall ms", metrics.DecodeMs);
                if (metrics.MemoryRatio is { } ratio)
                    RendererProfiler.Observe("Native DXGI local budget used percent", ratio * 100);
                RendererProfiler.Observe("Native GPU timing available", metrics.HasGpuTiming ? 1 : 0);
                RendererProfiler.Observe("Native GPU composition wall ms",
                    wallMs);
                RendererProfiler.Observe("Native GPU frame-budget overrun",
                    Math.Max(0, wallMs -
                        1000d / _monitorSettings.FrameRate.Value));
            }
            _slowWindows = GpuPreviewWorkloadBudget.EffectiveSlowWindows(
                _transportSlowWindows, _gpuWorkload.SlowWindows);
            // A frame from a superseded plan epoch is still presented. Only
            // one render is ever in flight, so it can never appear after a
            // frame of the newer plan, and it comes from one complete,
            // compatible plan. Discarding it instead starves the viewer
            // whenever slider edits arrive faster than a native render.
            if (result.status == NativeGpuCompositor.FrameStatus.Busy)
            {
                // Busy is not a successfully submitted frame. A future
                // deadline may safely retry the same rational frame.
                if(requestScopes) _lastScopeRequestAt=0;
                if (audioDeadline && _lastSubmittedAudioFrame == scheduledFrame)
                    _lastSubmittedAudioFrame = -1;
                if (++_busyCount >= 24)
                    throw new TimeoutException(
                        "Native GPU compositor produced no frame in 24 requests.");
                // Admission only queues work; Busy did not display a still.
                // Retry only the current epoch, not a newer scrub/transport.
                if (!audioDeadline && _pausedQuality && currentPlan &&
                    stillEpoch == _stillRequestEpoch &&
                    _latestStillTime is null)
                {
                    _latestStillTime = timelineTime;
                    _stillRetry.Start();
                }
                return;
            }
            _busyCount = 0;
            var staleGeneration =
                ScrubDecoderSession.IsSupersededNativeFrame(
                    stillEpoch, _stillRequestEpoch);
            // There is only ONE active native render. An audio deadline
            // advancing does not create a newer completed texture. Dropping
            // the only available output turns a slow 10-fps GPU into a
            // ~3-fps viewer. Reject only if a newer image has actually
            // already been submitted to Avalonia (e.g. future pipeline
            // scheduling changes), otherwise present the best available.
            var staleDeadline = audioDeadline &&
                PreviewSchedulingPolicy.DiscardLateGpuFrame(scheduledFrame,
                    _latestAudioFrame, _lastPresentedAudioFrame);
            if (staleGeneration || staleDeadline || (rolling && !currentPlan))
            {
                // A later pause/seek invalidates all old transport output;
                // an ordinary live frame also yields to an audio deadline
                // when another image was recently presented.
                await Task.Run(() => renderer.DiscardFrame(slot));
                RendererProfiler.Observe(staleGeneration
                    ? "Native stale scrub frame discarded"
                    : "Native GPU obsolete audio deadline discarded", 1);
                if (audioDeadline && _lastSubmittedAudioFrame == scheduledFrame)
                    _lastSubmittedAudioFrame = -1;
                return;
            }
            if (_surface is null || _interop is null)
                throw new InvalidOperationException(
                    "D3D11 drawing surface detached during compositing.");

            if (_imported[slot] is null)
            {
                _imported[slot] = _interop.ImportImage(
                    new PlatformHandle(renderer.SharedHandle(slot),
                        KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle),
                    new PlatformGraphicsExternalImageProperties
                    {
                        Width = _size.Width,
                        Height = _size.Height,
                        Format = PlatformGraphicsExternalImageFormat.B8G8R8A8UNorm
                    });
            }
            // Native acquires 0 and releases 1 only after every shader pass
            // completes. Avalonia then acquires 1 and releases 0 on present.
            // Paused requests never write into the displayed drawing surface.
            // An obsolete submission can finish on staging, but only the
            // current epoch may swap it into the visual.
            var stagedStill = !audioDeadline;
            if (stagedStill)
            {
                // The previous active surface may have pending realtime
                // writes when playback is paused. Drain them before recycling
                // it as staging; never overlap two drawing surface writers.
                await Task.WhenAll(_pending.Where(p => p is not null).Select(p => p!))
                    .WaitAsync(RecoveryLimit);
                if (generation != _generation || !_ready ||
                    planEpoch != _planEpoch || stillEpoch != _stillRequestEpoch)
                {
                    await Task.Run(() => renderer.DiscardFrame(slot));
                    return;
                }
            }
            var target = stagedStill ? _stillStaging : _surface;
            if (target is null) throw new InvalidOperationException("Missing GPU staging surface.");
            _pendingStarted[slot] = Stopwatch.GetTimestamp();
            _pending[slot] = target.UpdateWithKeyedMutexAsync(
                _imported[slot]!, 1, 0);
            if (rolling && PresentationFenceForTest is { } testFence)
                _pending[slot] = Task.WhenAll(_pending[slot]!, testFence());
            if (rolling || stagedStill)
            {
                await _pending[slot]!.WaitAsync(RecoveryLimit);
                if (generation != _generation || !_ready ||
                    planEpoch != _planEpoch || stillEpoch != _stillRequestEpoch)
                    return;
                if (stagedStill)
                {
                    if (_visual is null) throw new InvalidOperationException("Missing GPU visual.");
                    _visual.Surface = target;
                    (_surface, _stillStaging) = (_stillStaging, _surface);
                }
                IsVisible = true;
            }
            _lastPresentedSlot = slot;
            _lastGpuPresentationAt = Stopwatch.GetTimestamp();
            if (!audioDeadline && currentPlan && _stillLatencyStart != 0 &&
                stillEpoch == _stillLatencyEpoch && stillEpoch == _stillRequestEpoch)
            {
                RendererProfiler.Observe("Timeline scrub native texture submission ms",
                    Stopwatch.GetElapsedTime(_stillLatencyStart).TotalMilliseconds);
                _stillLatencyStart = 0;
            }
            if (audioDeadline)
                _lastPresentedAudioFrame = scheduledFrame;
            PresentedRollingPlan = rolling ? _rollingTarget : null;
            FrameSubmitted?.Invoke(timelineTime, result.activeLayers,
                ++_frames, currentPlan);
            if (currentPlan && stillEpoch==_stillRequestEpoch && scopeMonitorEpoch == _monitorEpoch &&
                ScopesRequested?.Invoke() == true && requestScopes)
            {
                if(result.scopes is { } sample) ScopesReady?.Invoke(sample);
                else
                {
                    _scopeTicket=new ScopeTicket(generation,planEpoch,stillEpoch,scopeMonitorEpoch,Stopwatch.GetTimestamp());
                    _scopePoll.Start();
                }
            }
        }
        catch (Exception ex)
        {
            if (generation == _generation)
                Fail("D3D11 GPU compositing failed; FFmpeg preview restored: " +
                    ex.Message);
        }
        finally
        {
            QueueTransferredRetirement(prepared, preparedAdmission);
            // A resize may already have installed a new compositor. The
            // old worker must not clear its successor's in-flight state.
            if (generation == _generation)
            {
                _rendering = false;
                _renderStarted = 0;
            }
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != BoundsProperty) return;
        UpdateVisualPlacement();
        if (_ready && _pausedQuality && TargetSize() != _size)
        {
            _resize.Stop();
            _resize.Start();
        }
    }

    private void Fail(string reason)
    {
        RendererProfiler.Fallback();
        _ready = false;
        IsVisible = false;
        _resize.Stop();
        _stillRetry.Stop();
        _latestStillTime = null;
        _ = StopAsync(discardDecoders: true);
        Failed?.Invoke(reason);
    }

    public void SimulateDeviceLoss()
    {
        if (_ready) Fail("Simulated HLSL GPU compositor device removal.");
    }

    public async Task<bool> ResetAsync()
    {
        var operation = ++_lifecycle;
        var plan = _plan;
        await StopCoreAsync(discardDecoders: true);
        return operation == _lifecycle && plan is not null &&
            await StartCoreAsync(plan, null, reportFailure: true, operation: operation);
    }

    public Task StopAsync(bool discardDecoders = false)
    {
        ++_lifecycle;
        return StopCoreAsync(discardDecoders);
    }

    private Task StopCoreAsync(bool discardDecoders = false)
    {
        ++_generation;
        _watchdog.Stop();
        ++_planEpoch;
        _idleTrim.Stop();
        _scopePoll.Stop(); _scopeTicket=null;
        _ready = false;
        _lastMemorySampleAt = 0;
        _gpuWorkload.ResetMemory();
        _resize.Stop();
        _stillRetry.Stop();
        _latestStillTime = null;
        _lastStillTime = null;
        _rollingTarget = null;
        PresentedRollingPlan = null;
        _warmedPlan = null;
        _warmCancellation?.Cancel();
        _boundResidencyKnown = false;
        _boundPaths = Array.Empty<string>();
        if (_preparedLookahead is not null) RetirePreparedLookahead();
        var warm = _warmTask;
        var cancellation = _warmCancellation;
        _warmCancellation = null;
        IsVisible = false;
        var previous = _retirement;
        _retirement = ReleaseAsync(previous, discardDecoders, warm, cancellation);
        var drain = ResourceRetirement;
        GpuWorkloadAdmission.Shared.TrackActiveRetirement(drain);
        _teardown = WithdrawAsync(drain);
        return _teardown;
    }

    private static async Task WithdrawAsync(Task drain)
    {
        try
        {
            if (!await WaitForGpuDrainAsync(drain, RecoveryLimit))
                DiagnosticsLog.Write("GPU session quarantined pending native retirement; software preview remains available.");
        }
        catch (Exception ex)
        {
            DiagnosticsLog.LogIgnored("GPU retirement failed; native restart is disabled", ex);
        }
    }

    private async Task ReleaseAsync(Task previous, bool discardDecoders,
        Task warm, CancellationTokenSource? cancellation)
    {
        await previous;
        if (BeforeRetirementForTest is { } beforeRetirement) await beforeRetirement();
        try { await warm; }
        catch (Exception ex)
        {
            DiagnosticsLog.LogIgnored("GPU lookahead teardown", ex);
            throw; // A faulted disposal cannot certify ownership retirement.
        }
        finally { cancellation?.Dispose(); }
        var reserved = _preparedLookahead;
        _preparedLookahead = null;
        if (reserved is not null)
            throw new InvalidOperationException("Unretired reservation survived preparation drain.");
        try { await _worker; }
        catch (Exception ex)
        {
            DiagnosticsLog.LogIgnored("GPU compositor worker teardown", ex);
            throw;
        }
        // The worker can queue transferred reservation cleanup after
        // shutdown begins; join it only after the worker has relinquished it.
        await ReservationRetirement;
        if (_visual is not null)
        {
            try { ElementComposition.SetElementChildVisual(this, null); }
            catch (Exception ex)
            {
                DiagnosticsLog.LogIgnored("GPU composite visual detach", ex);
                throw;
            }
            _visual = null;
        }
        for (var slot = 0; slot < PoolSize; slot++)
        {
            if (_pending[slot] is { } pending)
            {
                try { await pending; }
                catch (Exception ex)
                {
                    DiagnosticsLog.LogIgnored("GPU compositor present cleanup", ex);
                }
                _pending[slot] = null;
            }
            _pendingStarted[slot] = 0;
            if (_imported[slot] is { } image)
            {
                try { await image.DisposeAsync(); }
                catch (Exception ex)
                {
                    DiagnosticsLog.LogIgnored("GPU compositor texture release", ex);
                    throw; // ownership not proven; retain remaining resources
                }
                _imported[slot] = null;
            }
        }
        _surface?.Dispose();
        _surface = null;
        _stillStaging?.Dispose();
        _stillStaging = null;
        _interop = null;
        var compositor = _compositor;
        // Keep the owner rooted until its close acknowledges completion.
        if (compositor is not null)
            await Task.Run(() => compositor.Dispose(discardDecoders));
        else if (discardDecoders)
            await Task.Run(NativeGpuCompositor.ClearDecoderPool);
        _compositor = null;
        _lastPresentedSlot = -1;
        _lastGpuPresentationAt = 0;
        _latestAudioFrame = -1;
        _lastSubmittedAudioFrame = -1;
        _lastPresentedAudioFrame = -1;
        _lastSubmittedPlanEpoch = -1;
        _idleTrimming = false;
        _rendering = false;
    }

    protected override void OnDetachedFromLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        _ = StopAsync();
        base.OnDetachedFromLogicalTree(e);
    }
}
