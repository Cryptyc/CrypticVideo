using System.Diagnostics;
using Avalonia.Threading;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private readonly object _cachePlanningGate = new();
    private CancellationTokenSource? _cachePlanningCancel;
    private long _cachePlanGeneration;
    private long _observedManualContentRevision;
    private readonly DispatcherTimer _manualCachePoll = new()
        { Interval = TimeSpan.FromSeconds(2) };
    private long _lastCacheGestureTicks;
    private int _rapidCacheSeekCount;
    private readonly PreviewRenderPressure _cachePlaybackPressure = new();
    private double _cacheLastSeekSeconds = double.NaN;
    private readonly PreviewNavigationPredictor _cacheNavigation = new();
    private EditorProject? _cacheNavigationProject;
    private string? _cacheNavigationSequenceId;
    private SequenceFrameRate? _cacheNavigationFrameRate;
    private int _cacheLastPresented = 0;
    private int _cacheLastDropped = 0;

    private void EnsureCachePredictionSequence()
    {
        var rate = _project.SequenceSettings.FrameRate;
        if (ReferenceEquals(_cacheNavigationProject, _project) &&
            string.Equals(_cacheNavigationSequenceId,
                _project.ActiveSequenceId, StringComparison.Ordinal) &&
            Equals(_cacheNavigationFrameRate, rate)) return;
        _cacheNavigationProject = _project;
        _cacheNavigationSequenceId = _project.ActiveSequenceId;
        _cacheNavigationFrameRate = rate;
        _cacheNavigation.Reset();
        _lastCachePlaybackTile = -1;
        _cacheLastSeekSeconds = double.NaN;
        _rapidCacheSeekCount = 0;
        _lastCacheGestureTicks = 0;
    }

    /// <summary>Foreground responsiveness outranks cache generation.
    /// Cursor direction is sampled on the UI thread before the preview
    /// debounce, not inferred from a possibly obsolete background plan.</summary>
    private void NoteCacheSeek(double seconds)
    {
        EnsureCachePredictionSequence();
        _cacheNavigation.ObserveFrame(PreviewFrameConsistency.FrameAt(
            seconds, _project.SequenceSettings.FrameRate),
            Stopwatch.GetTimestamp());
        var moved = double.IsFinite(_cacheLastSeekSeconds) &&
            Math.Abs(seconds - _cacheLastSeekSeconds) >
                0.4 / Math.Max(1, _project.FrameRate);
        if (moved)
        {
            var now = Stopwatch.GetTimestamp();
            _rapidCacheSeekCount = _lastCacheGestureTicks != 0 &&
                Stopwatch.GetElapsedTime(_lastCacheGestureTicks, now) <
                    TimeSpan.FromMilliseconds(250)
                ? Math.Min(_rapidCacheSeekCount + 1, 4) : 1;
            _lastCacheGestureTicks = now;
        }
        else _rapidCacheSeekCount = 0;
        _cacheLastSeekSeconds = seconds;
        GpuWorkloadAdmission.Shared.ObserveInteractive(
            _gpuCompositeSurface?.GpuMemoryPressured == true,
            preempt: _rapidCacheSeekCount >= 3);
        // Invalidate a planner already hashing the previous viewport.
        // Otherwise it could finish later and unsuspend the FFV1 worker
        // during the newest drag gesture.
        CancelRenderCachePlanning();
        _renderCache.SetForegroundDemand(interactiveSeek: true,
            gpuFirstPlayback: HasEligibleGpuFirstPlan(),
            foregroundTile: PreviewFrameConsistency.FrameAt(seconds,
                _project.SequenceSettings.FrameRate) /
                    BackgroundPreviewCache.SegmentFrames,
            sustainedScrub: _rapidCacheSeekCount >= 3);
    }

    private void ResetCachePlaybackPressure()
    {
        _cachePlaybackPressure.Reset();
        _cacheLastPresented = 0;
        _cacheLastDropped = 0;
        _renderCache.SetPlaybackPressure(false);
    }

    /// <summary>Rebase interval-based load feedback when the live GPU
    /// effect graph changes. Keep cumulative presented/dropped baselines:
    /// the audio-clock generation continues, so zeroing them would
    /// re-count its entire past as one new bad interval.</summary>
    private void ResetCachePressureForLiveGraphEdit()
    {
        _cachePlaybackPressure.Reset();
        _renderCache.SetPlaybackPressure(false);
        _gpuCompositeSurface?.ObservePlaybackPressure(0);
    }

    private void UpdateCachePlaybackPressure(PreviewPlaybackTelemetry sample)
    {
        var presented = Math.Max(0, sample.Presented - _cacheLastPresented);
        var dropped = Math.Max(0, sample.Dropped - _cacheLastDropped);
        _cacheLastPresented = sample.Presented;
        _cacheLastDropped = sample.Dropped;
        // FfmpegTimelinePreviewPlayer.Continuous resets its maximum lateness
        // after EACH telemetry tick; this is already interval data. Taking
        // a new all-time maximum masked consecutive 115/120 ms slow ticks.
        var throttle = _cachePlaybackPressure.Observe(
            presented, dropped, sample.MaximumLatenessMs);
        if (_playingRequested)
        {
            PreviewHostCounters.Request();
            if (!_activeGpuFirstPlayback)
                PreviewHostCounters.Publish(PreviewBottleneckPolicy.Classify(
                    throttle ? double.NaN : 0,
                    1000d / _project.SequenceSettings.FrameRate.Value,
                    null, null, false, PreviewHostCounters.Current,
                    transportSlow: throttle));
        }
        var gpuMemory = _gpuCompositeSurface?.GpuMemoryPressured == true;
        throttle |= gpuMemory;
        if (throttle && _playingRequested)
            GpuWorkloadAdmission.Shared.ObserveInteractive(gpuMemory);
        _renderCache.SetPlaybackPressure(throttle);
        // This hysteretic signal is derived from the CURRENT playback
        // intervals. The player's cumulative slow-window history may
        // represent an earlier effect graph, so never reintroduce stale
        // load immediately after a live GPU plan swap.
        _gpuCompositeSurface?.ObservePlaybackPressure(
            _cachePlaybackPressure.SlowWindows);
        RendererProfiler.Observe("Cache throttle due to preview pressure",
            throttle ? 1 : 0);
    }

    private void CancelRenderCachePlanning()
    {
        lock (_cachePlanningGate)
        {
            ++_cachePlanGeneration;
            _cachePlanningCancel?.Cancel();
            _cachePlanningCancel = null;
        }
    }

    private void InvalidateRenderCacheStills()
    {
        _reverseScrubWarmCancellation?.Cancel();
        _scrubDecoderSession?.Complete();
        _seekCancellation?.Cancel();
        _seekBurstActive = false;
        _stillCache.Clear();
        ClearHighFidelityStill();
    }

    private void InitializeRenderCache()
    {
        _renderCache.Configure(_editorSettings.BackgroundRenderEnabled,
            _editorSettings.RenderCacheMegabytes);
        _compositePlayer.RenderCache = _renderCache;
        _manualCachePoll.Tick += (_, _) =>
        {
            if (_closing || !_renderCache.Enabled || _renderCache.ManualRange is null) return;
            var pressured = AdaptivePreviewPolicy.HighMemoryPressure();
            _renderCache.SetManualMemoryPressure(pressured);
            if (_playingRequested || pressured) return;
            // Continue incremental batches without pointer motion; never
            // cancel an already-running planner just to poll its progress.
            lock (_cachePlanningGate)
                if (_cachePlanningCancel is not null || _renderCacheDebounce.IsEnabled) return;
            if (_renderCache.ManualNeedsPlanning) RequestRenderCacheSchedule();
        };
        _manualCachePoll.Start();
        _renderCache.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            if (_closing) return;
            var contentRevision = _renderCache.ManualContentRevision;
            if (contentRevision != _observedManualContentRevision)
            {
                _observedManualContentRevision = contentRevision;
                InvalidateRenderCacheStills();
                if (!_playingRequested) QueueStillPreview();
                else
                {
                    _activePlaybackGeneration = -1;
                    _compositePlayer.Stop();
                    PlayCurrentSegment();
                }
            }
            Timeline.PreviewCacheRanges = _renderCache.Ranges;
            Timeline.InvalidateVisual();
            UpdateRenderCacheButton();
        });
        _renderCacheDebounce.Tick += (_, _) =>
        {
            _renderCacheDebounce.Stop();
            if (_closing || !_renderCache.Enabled) return;
            if (_project.Clips.Count == 0)
            {
                CancelRenderCachePlanning();
                _renderCache.ResetProject();
                _renderCache.SetForegroundDemand(false, false);
                return;
            }
            var manualGeneration = _renderCache.ManualGeneration;
            try
            {
                // Capture source paths, current effects and proxies on the UI
                // thread. Compute graph fingerprints off-thread so a complex
                // project never blocks pointer drags or the playhead.
                var snapshot = CapturePreviewSequence();
                var canonical = _renderCache.ManualRange is not null && _viewerBypassEffects
                    ? CapturePreviewSequence(canonical: true) : snapshot;
                var playhead = _project.PlayheadSeconds;
                EnsureCachePredictionSequence();
                var tiles = Math.Max(1, (int)Math.Ceiling(
                    snapshot.DurationSeconds * snapshot.FramesPerSecond /
                        BackgroundPreviewCache.SegmentFrames));
                var hints = _cacheNavigation.Hints(
                    _playingRequested,
                    AdaptivePreviewPolicy.HighMemoryPressure(), tiles,
                    framesPerSecond: snapshot.FramesPerSecond,
                    tileRenderSeconds: _renderCache.EstimatedTileRenderSeconds);
                CancellationTokenSource cancellation;
                long generation;
                // The completion of an older snapshot must not resume the
                // worker or change GPU-first status after a newer seek.
                var gpuFirstPlayback = _playingRequested &&
                    _activeGpuFirstPlayback;
                lock (_cachePlanningGate)
                {
                    _cachePlanningCancel?.Cancel();
                    generation = ++_cachePlanGeneration;
                    cancellation = new CancellationTokenSource();
                    _cachePlanningCancel = cancellation;
                }
                _ = Task.Run(() =>
                {
                    try
                    {
                        _renderCache.Schedule(snapshot, playhead,
                            cancellation.Token, hints, manualGeneration, canonical);
                        lock (_cachePlanningGate)
                        {
                            if (PreviewSchedulingPolicy.CurrentCachePlan(
                                    generation, _cachePlanGeneration,
                                    cancellation.IsCancellationRequested) &&
                                ReferenceEquals(_cachePlanningCancel,
                                    cancellation))
                                _renderCache.SetForegroundDemand(false,
                                    gpuFirstPlayback);
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        DiagnosticsLog.LogIgnored("Background cache scheduling", ex);
                        // Recover from a planning exception; avoid leaving
                        // cache rendering suspended until another gesture.
                        lock (_cachePlanningGate)
                        {
                            if (PreviewSchedulingPolicy.CurrentCachePlan(
                                    generation, _cachePlanGeneration,
                                    cancellation.IsCancellationRequested) &&
                                ReferenceEquals(_cachePlanningCancel,
                                    cancellation))
                            {
                                _renderCache.ReportManualPlanningFailure(manualGeneration, ex.Message);
                                _renderCache.SetForegroundDemand(false, gpuFirstPlayback);
                            }
                        }
                    }
                    finally
                    {
                        lock (_cachePlanningGate)
                        {
                            if (ReferenceEquals(_cachePlanningCancel, cancellation))
                                _cachePlanningCancel = null;
                        }
                        cancellation.Dispose();
                    }
                });
            }
            catch (Exception ex)
            {
                // A temporarily invalid edit or missing source is diagnosed
                // by the foreground preview, not by low-priority caching.
                DiagnosticsLog.LogIgnored("Background cache planning", ex);
                _renderCache.ReportManualPlanningFailure(manualGeneration, ex.Message);
                _renderCache.SetForegroundDemand(false,
                    _playingRequested && _activeGpuFirstPlayback);
            }
        };
    }

    private void RequestRenderCacheSchedule()
    {
        if (_closing || !_renderCache.Enabled) return;
        // A new debounce request supersedes the old *planner now*, not
        // 320 ms later when its replacement finally starts hashing.
        CancelRenderCachePlanning();
        _renderCacheDebounce.Stop();
        _renderCacheDebounce.Start();
    }

    private void OnRenderCachePlaybackFrame(double seconds)
    {
        var frame = PreviewFrameConsistency.FrameAt(
            seconds, _project.SequenceSettings.FrameRate);
        var tile = frame / BackgroundPreviewCache.SegmentFrames;
        EnsureCachePredictionSequence();
        _cacheNavigation.ObserveFrame(frame, Stopwatch.GetTimestamp(),
            playback: true);
        if (tile == _lastCachePlaybackTile) return;
        _lastCachePlaybackTile = tile;
        RequestRenderCacheSchedule();
    }

    private void UpdateRenderCacheButton()
    {
        if (_renderCacheButton is null) return;
        if (!_renderCache.Enabled)
        {
            _renderCacheButton.Content = "Cache: Off";
            return;
        }
        var manual = _renderCache.ManualStatus;
        if (manual.Total > 0)
        {
            _renderCacheButton.Content = $"Pre-render: {manual.Ready}/{manual.Total}" +
                (manual.Failed > 0 ? $" ({manual.Failed} failed)" : "");
            return;
        }
        var ranges = _renderCache.Ranges;
        var ready = ranges.Count(r => r.State == PreviewCacheState.Ready);
        _renderCacheButton.Content = ranges.Count == 0
            ? "Cache: On" : $"Cache: {ready}/{ranges.Count}";
    }

    private void ToggleRenderCache_Click(object? sender,
        Avalonia.Interactivity.RoutedEventArgs e)
    {
        _editorSettings = _editorSettings with
            { BackgroundRenderEnabled = !_renderCache.Enabled };
        CancelRenderCachePlanning();
        _renderCache.Configure(_editorSettings.BackgroundRenderEnabled,
            _editorSettings.RenderCacheMegabytes);
        if (_renderCache.Enabled) RestoreSavedPrerenderRegions();
        InvalidateRenderCacheStills();
        try { EditorPreferences.Save(_editorSettings); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus($"Unable to save render cache preference: {ex.Message}");
        }
        Timeline.PreviewCacheRanges = _renderCache.Ranges;
        Timeline.InvalidateVisual();
        UpdateRenderCacheButton();
        RequestRenderCacheSchedule();
        if (_playingRequested)
        {
            _activePlaybackGeneration = -1;
            _compositePlayer.Stop();
            PlayCurrentSegment();
        }
        else QueueStillPreview();
        SetStatus(_renderCache.Enabled
            ? "Background rendering enabled; completed previews are reused during play and scrub."
            : "Background rendering off; playback uses live FFmpeg composition.");
    }

    private async void ClearRenderCache_Click(object? sender,
        Avalonia.Interactivity.RoutedEventArgs e)
    {
        PausePlayback();
        InvalidateRenderCacheStills();
        _renderCacheDebounce.Stop();
        CancelRenderCachePlanning();
        try
        {
            await _renderCache.ClearAsync();
            if (_closing) return;
            RestoreSavedPrerenderRegions();
            InvalidateRenderCacheStills();
            RequestRenderCacheSchedule();
            QueueStillPreview();
            SetStatus("Rendered preview cache cleared; nearby sections can be regenerated.");
        }
        catch (Exception ex)
        {
            SetStatus($"Cannot clear rendered previews: {ex.Message}");
        }
    }
}
