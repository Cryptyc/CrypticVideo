using System.Diagnostics;
using Avalonia.Threading;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Retain the existing native decoder, D3D output pool, WaveOut device and
/// audio-master presentation clock for edits that only change HLSL shader
/// parameters or compatible timing. The backend reconciles immutable snapshots;
/// the renderer sees one complete plan per frame, never mutable clip objects.
/// </summary>
public partial class MainWindow
{
    private RenderSequence? _gpuLiveSnapshot;
    // One coalesced live apply is pending for inspector drag callbacks.
    private bool _gpuLiveEditQueued;

    /// <summary>Cheap preconditions for a live plan swap; no snapshot.</summary>
    private bool GpuLiveEditPossible() =>
        !_closing && !_gpuCompositeChanging && !IsCurrentFidelityRejected() &&
        _gpuCompositeSurface?.IsReady == true && _nativeCachePlayback is null &&
        _gpuCompositePlan is { PreparedByFfmpeg: false } &&
        _gpuLiveSnapshot is not null &&
        ReferenceEquals(_gpuCompositeProject, _project) &&
        _gpuCompositeSequenceId == _project.ActiveSequenceId &&
        _gpuCompositeProxyRevision == _proxies.Revision &&
        _nativeGpuSurface?.IsReady != true &&
        // Only the GPU-first audio-clock path supports uninterrupted live
        // updates. A software playback generation has its own video graph
        // replacement and is left to that established pipeline.
        (!_playingRequested ||
         (_activeGpuFirstPlayback && _activePlaybackGeneration >= 0 &&
          _compositePlayer.IsPlaying && !_professionalTrimPlaybackEnd.HasValue &&
          _activePlaybackSequence is not null));

    /// <summary>
    /// Slider drags report a value on every pointer move, often faster than
    /// the display refreshes. Capturing a snapshot, the audio identity and a
    /// new plan for each one is wasted UI-thread work: apply once after the
    /// queued input has been processed. A commit (MarkDirty) in between
    /// applies the latest state itself and cancels this pass.
    /// </summary>
    private void QueueGpuLiveEdit()
    {
        if (_gpuLiveEditQueued) return;
        _gpuLiveEditQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_gpuLiveEditQueued) return;
            _gpuLiveEditQueued = false;
            if (_closing) return;
            if (!TryApplyGpuLiveEdit()) RefreshEffectsWithoutGpuLiveEdit();
        }, DispatcherPriority.Background);
    }

    private bool TryApplyGpuLiveEdit()
    {
        if (_playingRequested && _exportReferenceMonitoring) return false;
        var planStart = Stopwatch.GetTimestamp();
        var surface = _gpuCompositeSurface;
        var previous = _gpuCompositePlan;
        var previousSnapshot = _gpuLiveSnapshot;
        if (!GpuLiveEditPossible() || surface is null || previous is null ||
            previousSnapshot is null)
            return false;

        try
        {
            var fresh = CapturePreviewSequence();
            if (fresh.Settings != previousSnapshot.Settings ||
                fresh.DurationSeconds != previousSnapshot.DurationSeconds)
                return false;

            string? soundIdentity = null;
            if (_playingRequested)
            {
                var playing = _activePlaybackSequence!;
                if (Vst3AudioPreparation.HasStatefulRestoration(fresh) || Vst3AudioPreparation.HasStatefulRestoration(playing)) return false;
            var hasPlugins = Vst3AudioPreparation.HasEffects(fresh);
                if (_surroundMonitoring && !hasPlugins) return false;
                if (hasPlugins && !CanStreamVst3Preview(fresh)) return false;
                _activePlaybackAudioIdentity ??= PlaybackSoundIdentity(playing);
                soundIdentity = PlaybackSoundIdentity(fresh);
                if (!string.Equals(_activePlaybackAudioIdentity, soundIdentity, StringComparison.Ordinal))
                {
                    if (!CanRetainPictureForAudioEdit(playing, fresh)) return false;
                    var updated = hasPlugins
                        ? _compositePlayer.TryUpdateVst3Audio(fresh, _activePlaybackGeneration)
                        : _compositePlayer.TryUpdateRealtimeAudio(fresh, _activePlaybackGeneration);
                    if (!updated && !_compositePlayer.TryQueueAudioGraphUpdate(fresh, _activePlaybackGeneration))
                        return false;
                }
            }

            var next = GpuCompositePlan.Build(fresh, _project.Media.ToArray(), previous: previous);
            if (!surface.TrySwapPlan(next))
                return false;

            _gpuLiveEditQueued = false;
            _effectRefreshCancellation?.Cancel();
            _gpuCompositePlan = next;
            _gpuCompositeRevision = _revision;
            _gpuLiveSnapshot = next.Graph.Snapshot;
            _stillCache.Clear();
            if (_playingRequested)
            {
                // A live parameter swap is a new cost model but NOT a
                // new audio generation. Rebase pressure without resetting
                // cumulative transport counters or restarting playback.
                ResetCachePressureForLiveGraphEdit();
                // Updating this revision alongside the atomic surface swap
                // lets the CURRENT audio-master generation continue to
                // deliver frame deadlines. The surface invalidates outstanding
                // still/transport requests when swapping the immutable plan.
                _activePlaybackRevision = _revision;
                _activePlaybackSequence = fresh;
                _activePlaybackVideoSequence = fresh;
                _activePlaybackAudioIdentity = soundIdentity;
                _playbackVideoStale = false;
                _playbackEditKeptAudio = true;
                _playbackEditStamp = Stopwatch.GetTimestamp();
                RendererProfiler.SetBackend(
                    "GPU-first native D3D11VA/HLSL (persistent live graph)");
            }
            else if (!TryPresentGpuStill())
            {
                // A successful plan swap is not a successful paused preview
                // request. Let the caller invalidate the native path and
                // schedule software output instead of keeping an old still.
                ScheduleCompositeRefresh();
                return false;
            }

            RendererProfiler.Observe("GPU live parameter plan swap",
                Stopwatch.GetElapsedTime(planStart).TotalMilliseconds);
            return true;
        }
        catch (Exception ex) when (!UiErrorGuard.IsFatal(ex))
        {
            DiagnosticsLog.LogIgnored("GPU live parameter update", ex);
            return false;
        }
    }

    /// <summary>Immediately invalidate unsupported native edits, without
    /// allowing old GPU audio to continue while the viewer is blank.</summary>
    private void InvalidateGpuPlanForEdit()
    {
        _embeddedHdr?.Invalidate();
        // A resize/startup owns a plan even while IsReady is false.
        // Invalidate its lifecycle token before any obsolete restart.
        if (_gpuCompositeSurface is null ||
            (_gpuCompositePlan is null && _nativeCachePlayback is null &&
             !_gpuCompositeSurface.IsReady && !_gpuCompositeChanging)) return;
        _nativeCachePlaybackCancel?.Cancel();
        var gpuFirst = _activeGpuFirstPlayback;
        _activeGpuFirstPlayback = false;
        _gpuLiveSnapshot = null;
        if (gpuFirst && _playingRequested)
        {
            _playbackEditKeptAudio = false;
            StopOutdatedPlayback();
        }
        _ = StopGpuCompositingAsync();
    }

    private void ObserveLiveGpuFrame()
    {
        if (!_activeGpuFirstPlayback || !_playingRequested ||
            _playbackEditStamp == 0) return;
        RendererProfiler.Observe("Edit → GPU frame (audio kept)",
            Stopwatch.GetElapsedTime(_playbackEditStamp).TotalMilliseconds);
        SetViewerPreviewFeedback("GPU FX • live edit applied • audio uninterrupted");
        _playbackEditStamp = 0;
    }
}
