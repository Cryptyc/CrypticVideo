using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using CrypticVideo.Controls;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Phase 4 opt-in native HLSL compositing of an explicit supported subset of
/// the existing typed graph. FFmpeg continues to produce full-fidelity
/// underlying preview frames and audio, ready for immediate fallback.
/// </summary>
public partial class MainWindow
{
    private NativeGpuCompositingSurface? _gpuCompositeSurface;
    private Button? _gpuCompositeButton;
    private TextBlock? _gpuCompositeNotice;
    private GpuCompositePlan? _gpuCompositePlan;
    private EditorProject? _gpuCompositeProject;
    private string? _gpuCompositeSequenceId;
    private long _gpuCompositeRevision = -1;
    private int _gpuCompositeProxyRevision = -1;
    private bool _activeGpuFirstPlayback;
    private bool _gpuPreparedMonitorHighQuality;
    private string? _gpuPreparedCachePath;
    private bool _gpuCompositeChanging;
    private Button? _gpuAdvancedPrepareButton;
    private CancellationTokenSource? _gpuAdvancedPreparationCancel;

    private void InitializeGpuCompositing(Grid viewerSurface,
        StackPanel previewSettings)
    {
        var control = new NativeGpuCompositingSurface();
        _gpuCompositeSurface = control;
        control.ScopesRequested = () => !_closing && _colourWorkspaceVisible &&
            _videoScopes is not null && ProfessionalGpuDisplayActive();
        control.ScopesInvalidated += () =>
        {
            _nativeScopeSampleAvailable=false;
            if (ProfessionalGpuDisplayActive()) _videoScopes?.Reset();
            RefreshProfessionalScopesStatus();
        };
        control.ScopesReady += sample =>
        {
            if (_closing || !_colourWorkspaceVisible || !ProfessionalGpuDisplayActive() ||
                _professionalSignal != ViewerSignalMode.Clean) return;
            RefreshProfessionalScopesStatus();
            _videoScopes?.Update(sample);
            _nativeScopeSampleAvailable = true;
            RefreshProfessionalScopesStatus();
        };
        control.ConfigureMonitoring(_professionalSignal,
            _professionalZebraThreshold);

        control.Ready += device =>
        {
            if (_closing) return;
            _nativeScopeSampleAvailable = false;
            _videoScopes?.Reset();
            if (_gpuCompositeNotice is { } notice)
            {
                notice.IsVisible = true;
                notice.Text = _gpuCompositePlan?.PreparedByFfmpeg == true
                    ? "HYBRID • FFmpeg prepared advanced timeline, GPU decoded / displayed"
                    : "NATIVE HLSL COMPOSITE • " + device;
            }
            SetStatus(_gpuCompositePlan?.PreparedByFfmpeg == true
                ? "Prepared advanced preview active: FFmpeg rendered nested/HDR/" +
                  "graphics/effects to SDR first; D3D11VA and HLSL display the " +
                  "cached frame stream. This is hybrid, not full native HDR."
                : "Native HLSL effects active: adjustment layers, animated polygon " +
                  "masks, advanced colour/effect shaders and transitions. " +
                  "Unsupported operations retain FFmpeg fallback.");
            RendererProfiler.SetBackend(_gpuCompositePlan?.PreparedByFfmpeg == true
                ? "FFmpeg prepared advanced hybrid GPU display"
                : "Native D3D11 HLSL advanced compositor");
            UpdateGpuCompositeButton();
            RefreshProfessionalViewerTools();
        };
        control.Failed += error =>
        {
            var wasGpuFirst = _activeGpuFirstPlayback;
            if (_nativeCachePlayback is not null) _ = StopGpuCompositingAsync();
            _activeGpuFirstPlayback = false;
            _gpuPreparedMonitorHighQuality = false;
            _gpuCompositePlan = null;
            _gpuLiveSnapshot = null;
            _gpuCompositeRevision = -1;
            _gpuCompositeProxyRevision = -1;
            _gpuCompositeProject = null;
            _gpuCompositeSequenceId = null;
            if (_gpuCompositeNotice is not null)
                _gpuCompositeNotice.IsVisible = false;
            UpdateGpuCompositeButton();
            RefreshProfessionalViewerTools();
            if (!_closing)
            {
                SetStatus(error + " Falling back to the complete FFmpeg compositor.");
                DiagnosticsLog.Write("Native GPU compositing: " + error);
                // Phase 6 has no background software video worker. A native
                // device failure must explicitly restart full video+audio
                // playback, rather than leaving the viewer black/silent.
                if (wasGpuFirst && _playingRequested)
                    PlayCurrentSegment();
                else if (!_playingRequested)
                    QueueStillPreview();
            }
        };
        control.FrameSubmitted += (_, layers, frames, currentPlan) =>
        {
            if (currentPlan) ObserveLiveGpuFrame();
            if (_gpuCompositeNotice is { } label)
                label.Text = _gpuCompositePlan?.PreparedByFfmpeg == true
                    ? $"PREPARED FFMPEG → GPU • {frames} frames • 3 shared textures"
                    : $"NATIVE HLSL GPU FX • {layers} stages • {frames} frames";
        };

        // Insert ABOVE software and decode-test visuals but BELOW the
        // transform, mask and colour-key editing overlays.
        var overlayIndex = _viewerComparison is null
            ? -1
            : viewerSurface.Children.IndexOf(_viewerComparison);
        viewerSurface.Children.Insert(Math.Max(0, overlayIndex), control);
        _gpuCompositeNotice = new TextBlock
        {
            IsVisible = false,
            IsHitTestVisible = false,
            Text = "HLSL GPU COMPOSITE",
            Foreground = Brush.Parse("#B6F1E8"),
            Background = Brush.Parse("#B20B2332"),
            FontSize = 10, FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            Margin = new Thickness(12, 48)
        };
        viewerSurface.Children.Add(_gpuCompositeNotice);

        _gpuCompositeButton = new Button
        {
            Classes = { "ghost" },
            FontSize = 11,
            MinWidth = 120
        };
        _gpuCompositeButton.Click += ToggleGpuCompositing_Click;
        ToolTip.SetTip(_gpuCompositeButton,
            "Phase 6 GPU-first: eligible SDR timelines use persistent D3D11VA " +
            "decoders and HLSL compositing directly on the mixed-audio clock, " +
            "without a duplicate FFmpeg video decoder or CPU frame pipe. " +
            "Supports up to four native video sources and 12 ordered stages. " +
            "Unsupported effects, HDR and nested timelines fall back to " +
            "FFmpeg (or use explicit Advanced: Prepare GPU hybrid preview).");
        previewSettings.Children.Add(_gpuCompositeButton);
        _gpuAdvancedPrepareButton = new Button
        {
            Classes = { "ghost" },
            FontSize = 11,
            Content = "Advanced: Prepare GPU"
        };
        _gpuAdvancedPrepareButton.Click += PrepareAdvancedGpu_Click;
        ToolTip.SetTip(_gpuAdvancedPrepareButton,
            "Explicit hybrid preview: render the COMPLETE timeline with " +
            "the production FFmpeg effects, nested-sequence and HDR/colour " +
            "pipeline to a high-quality SDR H.264 cache (up to five minutes), " +
            "then decode/present that finished preview through D3D11VA/HLSL. " +
            "This has preparation cost and does NOT make HDR or nested effects " +
            "natively GPU-executed. Click again to cancel preparation.");
        previewSettings.Children.Add(_gpuAdvancedPrepareButton);
        UpdateGpuCompositeButton();
    }

    private void UpdateGpuCompositeButton()
    {
        if (_gpuCompositeButton is not { } button) return;
        button.Content = _gpuCompositeSurface?.IsReady == true
            ? "GPU FX: On" : "GPU FX: Off";
        button.IsEnabled = !RendererTransitionBusy;
        RefreshProfessionalViewerTools();
    }

    private async void ToggleGpuCompositing_Click(object? sender, RoutedEventArgs e)
    {
        if (RendererTransitionBusy || _gpuCompositeSurface is null) return;
        _gpuCompositeChanging = true;
        UpdateRendererTransitionButtons();
        try
        {
            if (_gpuCompositeSurface.IsReady)
            {
                await StopGpuCompositingAsync();
                SetStatus("Native HLSL compositing disabled; FFmpeg preview restored.");
            }
            else
            {
                if (IsCurrentFidelityRejected())
                    throw new NotSupportedException(
                        "GPU FX is blocked by a failed fidelity audit for this " +
                        "edit revision. Correct the mismatch, then rerun parity validation.");
                var snapshot = CapturePreviewSequence();
                var project = _project;
                var sequenceId = _project.ActiveSequenceId;
                var revision = _revision;
                var proxyRevision = _proxies.Revision;
                var plan = GpuCompositePlan.Build(snapshot, _project.Media.ToArray());
                _gpuCompositePlan = plan;
                // These surfaces are independent and opt-in; only one may
                // be visible at a time above the normal software viewer.
                if (_d3dInteropPreview?.IsReady == true)
                {
                    await _d3dInteropPreview.StopAsync();
                    if (_d3dInteropNotice is not null)
                        _d3dInteropNotice.IsVisible = false;
                    UpdateD3D11InteropButton();
                }
                if (_nativeGpuSurface?.IsReady == true)
                    await StopNativeGpuVideoAsync();

                // Edits may invalidate ownership while another renderer
                // is draining. Never start its obsolete captured plan.
                if (_closing || !ReferenceEquals(project, _project) ||
                    sequenceId != _project.ActiveSequenceId || revision != _revision ||
                    proxyRevision != _proxies.Revision || !ReferenceEquals(_gpuCompositePlan, plan))
                    throw new OperationCanceledException("GPU compositor startup was superseded.");
                _gpuCompositeSurface.ConfigureQuality(_previewResolutionMode,
                    _project.SequenceSettings, paused: !_playingRequested);
                if (await _gpuCompositeSurface.StartAsync(plan))
                {
                    if (_closing || !ReferenceEquals(project, _project) ||
                        sequenceId != _project.ActiveSequenceId ||
                        revision != _revision ||
                        proxyRevision != _proxies.Revision)
                    {
                        await StopGpuCompositingAsync();
                        throw new OperationCanceledException(
                            "The project or proxy set changed while the GPU compositor started.");
                    }
                    _gpuCompositeProject = project;
                    _gpuCompositeSequenceId = sequenceId;
                    _gpuCompositeRevision = revision;
                    _gpuCompositeProxyRevision = proxyRevision;
                    _gpuLiveSnapshot = snapshot;
                    _gpuCompositeSurface.RequestStillTime(_project.PlayheadSeconds);
                }
            }
        }
        catch (Exception ex)
        {
            SetStatus("GPU compositing unsupported for this timeline: " +
                ex.Message + " Existing FFmpeg preview is unchanged.");
            await StopGpuCompositingAsync();
        }
        finally
        {
            _gpuCompositeChanging = false;
            UpdateRendererTransitionButtons();
            // Enabling a supported plan replaces the old FFmpeg video
            // producer. Turning it off restores the complete software path.
            if (_playingRequested) PlayCurrentSegment();
            else QueueStillPreview();
        }
    }

    /// <summary>
    /// Explicit full-fidelity hybrid option. No user edit/project settings
    /// are changed. FFmpeg preparation is transactional, cancellable and
    /// content-addressed; the persistent D3D11 renderer only decodes the
    /// prepared SDR result after the old snapshot has been verified.
    /// </summary>
    private async void PrepareAdvancedGpu_Click(object? sender, RoutedEventArgs e)
    {
        if (_gpuAdvancedPreparationCancel is { } running)
        {
            running.Cancel();
            return;
        }
        if (RendererTransitionBusy || _gpuCompositeSurface is null) return;
        var highQualityMonitor = ReferenceEquals(sender, _professionalHdrButton);
        if (IsCurrentFidelityRejected())
        {
            SetStatus("Native GPU preview is blocked by a failed fidelity " +
                "audit for this edit revision. The FFmpeg preview remains active.");
            return;
        }
        _gpuCompositeChanging = true;
        var installedByThisRequest = false;
        var handoverStarted = false;
        var cancel = new CancellationTokenSource();
        _gpuAdvancedPreparationCancel = cancel;
        if (_gpuAdvancedPrepareButton is not null)
            _gpuAdvancedPrepareButton.Content = "Cancel GPU Preparation";
        UpdateRendererTransitionButtons();
        try
        {
            var snapshot = CapturePreviewSequence();
            var project = _project;
            var id = _project.ActiveSequenceId;
            var revision = _revision;
            var proxyRevision = _proxies.Revision;
            var progress = new Progress<RenderProgress>(p =>
            {
                if (!cancel.IsCancellationRequested && !_closing)
                    SetStatus("Preparing advanced GPU hybrid preview: " +
                        p.Detail + " (" + (p.Fraction * 100).ToString("0") + "%)");
            });
            var prepared = await GpuAdvancedPreparationService.PrepareAsync(
                snapshot, progress, cancel.Token,
                highQualityMonitor: highQualityMonitor,
                protectedPath: _gpuPreparedCachePath);
            void ValidateHandover()
            {
                cancel.Token.ThrowIfCancellationRequested();
                if (_closing || !ReferenceEquals(project, _project) ||
                    id != _project.ActiveSequenceId || revision != _revision ||
                    proxyRevision != _proxies.Revision || IsCurrentFidelityRejected())
                    throw new OperationCanceledException(
                        "Project, proxies or fidelity changed during GPU preparation.");
            }
            ValidateHandover();
            var plan = GpuCompositePlan.Build(prepared.Sequence,
                prepared.Media, preparedByFfmpeg: true);
            // Native GPU output is being replaced. Stop the old
            // audio-master generation BEFORE invalidating its textures;
            // otherwise its frame callbacks race with the new device.
            handoverStarted = true;
            StopViewerTransportForGpuHandover();
            // Never overlap the previous Phase 1 pattern/Phase 3 decoder.
            if (_d3dInteropPreview?.IsReady == true)
            {
                await _d3dInteropPreview.StopAsync();
                if (_d3dInteropNotice is not null)
                    _d3dInteropNotice.IsVisible = false;
                UpdateD3D11InteropButton();
                ValidateHandover();
            }
            if (_nativeGpuSurface?.IsReady == true)
            {
                await StopNativeGpuVideoAsync();
                ValidateHandover();
            }
            if (_gpuCompositeSurface.IsReady)
            {
                await StopGpuCompositingAsync();
                ValidateHandover();
            }
            ValidateHandover();
            StopViewerTransportForGpuHandover();

            _gpuPreparedMonitorHighQuality = highQualityMonitor;
            _gpuPreparedCachePath = prepared.CachedPath;
            _gpuCompositePlan = plan;
            installedByThisRequest = true;
            _gpuCompositeProject = project;
            _gpuCompositeSequenceId = id;
            _gpuCompositeRevision = revision;
            _gpuCompositeProxyRevision = proxyRevision;
            _gpuLiveSnapshot = null; // Pre-rendered hybrid input cannot live-update.
            // The dedicated HDR monitor cache is actually prepared at
            // 1920x1080; ordinary advanced preview remains 960x540.
            // Never upscale a 540p cache and claim professional resolution.
            _gpuCompositeSurface.ConfigureQuality(highQualityMonitor
                ? PreviewResolutionMode.Balanced : PreviewResolutionMode.Performance,
                _project.SequenceSettings, paused: false);
            if (await _gpuCompositeSurface.StartAsync(plan))
            {
                ValidateHandover();
                StopViewerTransportForGpuHandover();
                if (_playingRequested) PlayCurrentSegment();
                else if (!TryPresentGpuStill()) QueueStillPreview();
                SetStatus((highQualityMonitor
                    ? "HDR GPU monitor · 1920×1080 SDR reference prepared ("
                    : "Advanced GPU preview prepared (") +
                    (prepared.CacheHit ? "cache reused" : "FFmpeg new render") +
                    "). D3D11VA/HLSL SDR reference; GPU output " +
                    _gpuCompositeSurface.OutputSize.Width + "×" +
                    _gpuCompositeSurface.OutputSize.Height +
                    (ProfessionalViewerPolicy.IsHdr(snapshot)
                        ? ". HDR converted in FFmpeg." : ". SDR source."));
            }
            else
            {
                await StopGpuCompositingAsync();
                installedByThisRequest = false;
                RestoreViewerAfterGpuHandover();
                SetStatus("GPU monitoring unavailable; continuing with " +
                    "the colour-managed FFmpeg viewer.");
            }
        }
        catch (OperationCanceledException)
        {
            if (installedByThisRequest)
                await StopGpuCompositingAsync();
            if (handoverStarted) RestoreViewerAfterGpuHandover();
            if (!_closing) SetStatus(
                "Advanced GPU preparation cancelled; colour-managed FFmpeg preview is available.");
        }
        catch (Exception ex)
        {
            if (installedByThisRequest)
                await StopGpuCompositingAsync();
            if (handoverStarted) RestoreViewerAfterGpuHandover();
            if (!_closing) SetStatus(
                "Advanced GPU preparation unavailable: " + ex.Message +
                ". Colour-managed FFmpeg preview remains available.");
        }
        finally
        {
            if (ReferenceEquals(_gpuAdvancedPreparationCancel, cancel))
                _gpuAdvancedPreparationCancel = null;
            cancel.Dispose();
            if (_gpuAdvancedPrepareButton is not null)
                _gpuAdvancedPrepareButton.Content = "Advanced: Prepare GPU";
            _gpuCompositeChanging = false;
            UpdateRendererTransitionButtons();
        }
    }

    private void StopViewerTransportForGpuHandover()
    {
        ++_gpuQualityStartSerial;
        _seekCancellation?.Cancel();
        _seekBurstActive = false;
        _activePlaybackGeneration = -1;
        _activePlaybackRevision = -1;
        _activeGpuFirstPlayback = false;
        StopCompositeTransport();
        ClearHighFidelityStill(releaseMemory: true);
    }

    private void RestoreViewerAfterGpuHandover()
    {
        if (_closing) return;
        if (_playingRequested) PlayCurrentSegment();
        else QueueStillPreview();
        RefreshProfessionalViewerTools();
    }

    private async Task StopGpuCompositingAsync()
    {
        var cachePlayback = _nativeCachePlayback;
        _nativeCachePlayback = null;
        _gpuPreparedMonitorHighQuality = false;
        _gpuLiveSnapshot = null;
        _gpuCompositePlan = null;
        _gpuCompositeProject = null;
        _gpuCompositeSequenceId = null;
        _gpuCompositeRevision = -1;
        _gpuCompositeProxyRevision = -1;
        if (_gpuCompositeNotice is not null)
            _gpuCompositeNotice.IsVisible = false;
        var surface = _gpuCompositeSurface;
        Task retirement = surface?.ResourceRetirement ?? Task.CompletedTask;
        try
        {
            if (surface is not null)
            {
                surface.RollingPlan = null;
                surface.UpcomingRollingPlan = null;
                surface.RollingSoftwareFallback = false;
                var withdrawal = surface.StopAsync();
                // Capture this session's fence before yielding to a
                // subsequent project or renderer transition.
                retirement = surface.ResourceRetirement;
                await withdrawal;
            }
        }
        catch (Exception ex)
        {
            // A synchronous shutdown failure is not a close acknowledgement.
            retirement = Task.WhenAll(retirement, Task.FromException(ex));
            throw;
        }
        finally
        {
            if (cachePlayback is not null)
            {
                if (retirement.IsCompletedSuccessfully) cachePlayback.Dispose();
                else _ = GpuRetirementOwnership.ReleaseAfterAsync(retirement, cachePlayback);
            }
        }
        _gpuPreparedCachePath = null;
        UpdateGpuCompositeButton();
    }

    /// <summary>Native GPU eligibility is tied to a specific immutable
    /// project, sequence, effect graph AND proxy set. A stale native plan
    /// must never continue presenting after any of them changes.</summary>
    private bool HasEligibleGpuFirstPlan() =>
        GpuFirstFrameSchedule.IsEligible(
            _gpuCompositeSurface?.IsReady == true, _gpuCompositePlan is not null,
            ReferenceEquals(_gpuCompositeProject, _project),
            _gpuCompositeSequenceId == _project.ActiveSequenceId,
            _gpuCompositeRevision, _revision,
            _gpuCompositeProxyRevision, _proxies.Revision) &&
        !IsCurrentFidelityRejected() &&
        (_nativeCachePlayback is null || !_viewerBypassEffects && _nativeCachePlayback.IsCurrent) &&
        _nativeGpuSurface?.IsReady != true;

    /// <summary>Called once per audio-master frame deadline by the shared
    /// playback scheduler. No CPU BGRA frame is decoded or copied.</summary>
    private async Task<bool> PresentGpuFirstFrameAsync(int generation, double timelineTime,long deadline)
    {
        if (_closing || !_playingRequested || !_activeGpuFirstPlayback ||
            generation != _activePlaybackGeneration ||
            _activePlaybackRevision != _revision)
            return false;
        var hdr=HasEligibleHdrFirstPlan();
        if (!hdr && !HasEligibleGpuFirstPlan())
        {
            if (_embeddedHdr is { } invalid) { invalid.Invalidate(); return false; }
            _activeGpuFirstPlayback = false;
            _ = StopGpuCompositingAsync();
            // The proxy/project/revision can change without a native
            // decoder failure event. Restore full FFmpeg video and audio.
            PlayCurrentSegment();
            return false;
        }
        var admission = hdr ? _embeddedHdr!.RequestTimeAsync(timelineTime,generation,deadline,()=>_compositePlayer.Generation==generation) :
            Task.FromResult(System.Diagnostics.Stopwatch.GetTimestamp()<deadline &&
                _gpuCompositeSurface!.RequestTime(timelineTime));
        _project.PlayheadSeconds = timelineTime;
        ObserveVoiceoverPlaybackFrame(timelineTime);
        Timeline.ShowPlayhead();
        var frame = GpuFirstFrameSchedule.FrameAt(timelineTime,
            _project.SequenceSettings.FrameRate);
        if (_lastPlaybackUiFrame < 0 ||
            Math.Abs(frame - _lastPlaybackUiFrame) >= 3)
        {
            _lastPlaybackUiFrame = frame;
            UpdateTimecode();
        }
        return await admission;
    }

    /// <summary>Paused native preview also seeks on GPU without invoking the
    /// software still decoder. An occupied/lost pool falls back to FFmpeg.</summary>
    private bool TryPresentGpuStill() => TryPresentGpuStill(0);

    private bool TryPresentGpuStill(long requestStarted)
    {
        if (_closing || _playingRequested || _project.Clips.Count == 0)
            return false;
        var time = SequenceTimecode.SnapSeconds(_project.PlayheadSeconds,
            _project.SequenceSettings.FrameRate);
        // The HDR surface coalesces paused requests from the settled playhead.
        if (HasEligibleHdrFirstPlan())
        {
            if(!_embeddedHdr!.Covers(time))
            {
                _embeddedHdr.HideForSoftware(time);
                return false;
            }
            _seekCancellation?.Cancel();
            _seekBurstActive=false;
            _viewerDisplayedFrameValid=false;
            SetViewerPreviewFeedback("Native HDR10 still");
            return true;
        }
        // A software still requested during native resize/startup must
        // supersede the previously captured native retry target as well.
        if (_nativeCachePlayback is { } rolling &&
            (rolling.PlanAt(time) is null || _gpuCompositeSurface?.IsReady != true))
        {
            _gpuCompositeSurface?.HideRollingFallback();
            return false;
        }
        if (!HasEligibleGpuFirstPlan()) return false;
        _gpuCompositeSurface!.ConfigureQuality(
            (_nativeCachePlayback is not null || _gpuCompositePlan?.PreparedByFfmpeg == true)
                ? _gpuPreparedMonitorHighQuality
                    ? PreviewResolutionMode.Balanced
                    : PreviewResolutionMode.Performance
                : _previewResolutionMode,
            _project.SequenceSettings, paused: true);
        if (_nativeCachePlayback is { } cache && cache.PlanAt(time) is null)
        {
            _gpuCompositeSurface.HideRollingFallback();
            return false;
        }
        if (!_gpuCompositeSurface.RequestStillTime(time, requestStarted))
            return false;
        // In rolling mode retain the last software image underneath the
        // native surface until its generation-matched texture is presented.
        // A queued GPU request alone is not proof that a frame is visible.
        if (_nativeCachePlayback is null)
        {
            ClearHighFidelityStill(releaseMemory: true);
            if (_viewerImage is not null) _viewerImage.IsVisible = false;
        }
        _seekCancellation?.Cancel();
        _seekBurstActive = false;
        _viewerDisplayedFrameValid = false;
        SetViewerPreviewFeedback("GPU-first still • native D3D11VA/HLSL");
        UpdateViewerToolButtons();
        return true;
    }

    private void ScheduleGpuCompositing(PreviewFrame frame)
    {
        if (_gpuCompositePlan is null ||
            _gpuCompositeSurface?.IsReady != true) return;
        if (!HasEligibleGpuFirstPlan())
        {
            // A proxy replacement is just as significant as an effect
            // revision; never overlay a stale hardware source on software.
            _ = StopGpuCompositingAsync();
            return;
        }
        _gpuCompositeSurface.RequestTime(frame.TimelineTime);
    }

    private async void ResetGpuCompositor_Click(object? sender, RoutedEventArgs e)
    {
        var surface = _gpuCompositeSurface;
        if (surface?.IsReady != true || RendererTransitionBusy)
        {
            SetStatus("Enable GPU FX on a supported timeline before resetting.");
            return;
        }
        _gpuCompositeChanging = true;
        UpdateRendererTransitionButtons();
        try
        {
            if (await surface.ResetAsync())
            {
                surface.RequestTime(_project.PlayheadSeconds);
                SetStatus("D3D11 HLSL compositor, source decoders and " +
                    "shared texture ring recreated successfully.");
            }
        }
        catch (Exception ex)
        {
            SetStatus("GPU compositor reset failed: " + ex.Message);
            await StopGpuCompositingAsync();
        }
        finally
        {
            _gpuCompositeChanging = false;
            UpdateRendererTransitionButtons();
        }
    }

    private void SimulateGpuCompositorLoss_Click(object? sender, RoutedEventArgs e)
    {
        if (_gpuCompositeSurface?.IsReady == true)
            _gpuCompositeSurface.SimulateDeviceLoss();
        else
            SetStatus("Enable GPU FX to exercise GPU compositing fallback.");
    }
}
