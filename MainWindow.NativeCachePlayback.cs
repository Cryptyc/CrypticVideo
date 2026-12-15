using Avalonia.Interactivity;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private NativeCachePlayback? _nativeCachePlayback;
    private CancellationTokenSource? _nativeCachePlaybackCancel;

    private async void PlayNativeCache_Click(object? sender, RoutedEventArgs e)
    {
        try { await ToggleNativeCacheAsync(); }
        catch (Exception ex) { if (!_closing) SetStatus("GPU cache playback unavailable: " + ex.Message); }
    }

    private async Task ToggleNativeCacheAsync()
    {
        if (_nativeCachePlaybackCancel is { } running) { running.Cancel(); return; }
        if (_closing || RendererTransitionBusy || _gpuCompositeSurface is null) return;
        if (_nativeCachePlayback is not null)
        {
            _gpuCompositeChanging = true;
            UpdateRendererTransitionButtons();
            try
            {
                StopViewerTransportForGpuHandover();
                await StopGpuCompositingAsync();
                RestoreViewerAfterGpuHandover();
                SetStatus("GPU cached playback disabled; live software preview restored.");
            }
            finally
            {
                _gpuCompositeChanging = false;
                UpdateRendererTransitionButtons();
            }
            return;
        }
        if (!NativeGpuPrerender.PlaybackEnabled || _viewerBypassEffects || IsCurrentFidelityRejected())
        {
            SetStatus("Enable experimental GPU pre-render playback, disable FX bypass and resolve fidelity failures first.");
            return;
        }

        var project = _project;
        var id = project.ActiveSequenceId;
        var revision = _revision;
        var proxyRevision = _proxies.Revision;
        var snapshot = CapturePreviewSequence();
        var originalMedia = project.Media.ToArray();
        var playhead = project.PlayheadSeconds;
        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        _nativeCachePlaybackCancel = cancel;
        _gpuCompositeChanging = true;
        UpdateRendererTransitionButtons();
        NativeCachePlayback? prepared = null;
        bool installed = false, handover = false;
        try
        {
            bool Current() => !_closing && ReferenceEquals(project, _project) &&
                id == project.ActiveSequenceId && revision == _revision &&
                proxyRevision == _proxies.Revision && !_viewerBypassEffects &&
                !IsCurrentFidelityRejected();
            void Validate(NativeCachePlayback value)
            {
                cancel.Token.ThrowIfCancellationRequested();
                if (!Current() || !value.IsCurrent)
                    throw new OperationCanceledException("Project or cache changed.");
            }
            PausePlayback();
            prepared = await Task.Run(() => NativeCachePlayback.PrepareAsync(
                _renderCache, snapshot, cancel.Token, originalMedia, playhead), cancel.Token);
            Validate(prepared);
            handover = true;
            StopViewerTransportForGpuHandover();
            if (_d3dInteropPreview?.IsReady == true)
            {
                await _d3dInteropPreview.StopAsync();
                if (_d3dInteropNotice is not null) _d3dInteropNotice.IsVisible = false;
                UpdateD3D11InteropButton();
                Validate(prepared);
            }
            if (_nativeGpuSurface?.IsReady == true)
            {
                await StopNativeGpuVideoAsync();
                Validate(prepared);
            }
            await StopGpuCompositingAsync();
            Validate(prepared);
            _nativeCachePlayback = prepared;
            installed = true;
            _gpuCompositePlan = prepared.Plan;
            _gpuCompositeSurface.RollingPlan = prepared.PlanAt;
            _gpuCompositeSurface.UpcomingRollingPlan = prepared.UpcomingBoundary;
            _gpuCompositeSurface.RollingSoftwareFallback = prepared.UsesSoftwareFallback;
            _gpuCompositeProject = project;
            _gpuCompositeSequenceId = id;
            _gpuCompositeRevision = revision;
            _gpuCompositeProxyRevision = proxyRevision;
            _gpuCompositeSurface.ConfigureQuality(PreviewResolutionMode.Performance,
                project.SequenceSettings, paused: true);
            if (!await _gpuCompositeSurface.StartAsync(prepared.Plan))
                throw new NotSupportedException("Native cache GPU surface unavailable.");
            Validate(prepared);
            if (!TryPresentGpuStill()) QueueStillPreview();
            SetStatus(prepared.UsesSoftwareFallback ?
                "Rolling cache ready — native regions overlay continuous software fallback and original audio." :
                "Rolling GPU pre-render playback ready — cached H264 and live GPU regions share the original audio clock.");
        }
        catch (Exception ex)
        {
            if (installed) await StopGpuCompositingAsync();
            if (handover) RestoreViewerAfterGpuHandover();
            if (!_closing) SetStatus("GPU cache playback unavailable: " + ex.Message);
        }
        finally
        {
            if (!installed) prepared?.Dispose();
            _nativeCachePlaybackCancel = null;
            _gpuCompositeChanging = false;
            UpdateRendererTransitionButtons();
        }
    }
}
