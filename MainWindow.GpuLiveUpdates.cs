using System.Diagnostics;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Retain the existing native decoder, D3D output pool, WaveOut device and
/// audio-master presentation clock for edits that only change HLSL shader
/// parameters. The backend plan is rebuilt from a fresh immutable snapshot;
/// the renderer sees one complete plan per frame, never mutable clip objects.
/// </summary>
public partial class MainWindow
{
    private RenderSequence? _gpuLiveSnapshot;

    private bool TryApplyGpuLiveEdit()
    {
        var planStart = Stopwatch.GetTimestamp();
        var surface = _gpuCompositeSurface;
        var previous = _gpuCompositePlan;
        var previousSnapshot = _gpuLiveSnapshot;
        if (_closing || _gpuCompositeChanging ||
            surface?.IsReady != true || previous is null ||
            previousSnapshot is null || previous.PreparedByFfmpeg ||
            !ReferenceEquals(_gpuCompositeProject, _project) ||
            _gpuCompositeSequenceId != _project.ActiveSequenceId ||
            _gpuCompositeProxyRevision != _proxies.Revision ||
            _nativeGpuSurface?.IsReady == true)
            return false;

        // Only the GPU-first audio-clock path supports uninterrupted live
        // updates. A software playback generation has its own video graph
        // replacement and is left to that established pipeline.
        if (_playingRequested &&
            (!_activeGpuFirstPlayback || _activePlaybackGeneration < 0 ||
             _activePlaybackSequence is null))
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
                if (Vst3AudioPreparation.HasEffects(playing) ||
                    Vst3AudioPreparation.HasEffects(fresh))
                    return false;

                _activePlaybackAudioIdentity ??= PlaybackAudioIdentity.Of(playing);
                soundIdentity = PlaybackAudioIdentity.Of(fresh);
                if (!string.Equals(_activePlaybackAudioIdentity,
                    soundIdentity, StringComparison.Ordinal))
                    return false;
            }

            var next = GpuCompositePlan.Build(fresh, _project.Media.ToArray());
            if (!GpuLivePlanCompatibility.CanSwap(previous, next) ||
                !surface.TrySwapPlan(next))
                return false;

            _effectRefreshCancellation?.Cancel();
            _gpuCompositePlan = next;
            _gpuCompositeRevision = _revision;
            _gpuLiveSnapshot = fresh;
            _stillCache.Clear();
            if (_playingRequested)
            {
                // Updating this revision alongside the atomic surface swap
                // lets the CURRENT audio-master generation continue to
                // deliver frame deadlines. Old texture epochs are discarded
                // by the surface before Avalonia ever sees them.
                _activePlaybackRevision = _revision;
                _activePlaybackSequence = fresh;
                _activePlaybackAudioIdentity = soundIdentity;
                _playbackVideoStale = false;
                _playbackEditKeptAudio = true;
                _playbackEditStamp = Stopwatch.GetTimestamp();
                RendererProfiler.SetBackend(
                    "GPU-first native D3D11VA/HLSL (persistent live graph)");
            }
            else
                surface.RequestStillTime(_project.PlayheadSeconds);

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
        if (_gpuCompositeSurface?.IsReady != true) return;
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
