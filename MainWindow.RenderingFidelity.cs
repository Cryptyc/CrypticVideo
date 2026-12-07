using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// A failed, opt-in export/GPU pixel comparison disables native GPU FX for
/// *that exact project revision*. The ordinary FFmpeg monitor remains the
/// authoritative fallback. Edits invalidate the rejection naturally because
/// they increment _revision, allowing a fresh parity test of the new graph.
/// </summary>
public partial class MainWindow
{
    private CancellationTokenSource? _rendererFidelityCancel;
    private RenderingFidelityService.Report? _lastFidelityReport;
    private EditorProject? _fidelityRejectedProject;
    private string? _fidelityRejectedSequenceId;
    private long _fidelityRejectedRevision = -1;
    private int _fidelityRejectedProxyRevision = -1;

    private bool IsCurrentFidelityRejected() =>
        ReferenceEquals(_fidelityRejectedProject, _project) &&
        _fidelityRejectedSequenceId == _project.ActiveSequenceId &&
        _fidelityRejectedRevision == _revision &&
        _fidelityRejectedProxyRevision == _proxies.Revision;

    private async Task ApplyFidelityFallbackAsync(
        RenderingFidelityService.Report report)
    {
        // Only measured HLSL-vs-full-export pixel differences can reject
        // this revision. Software-only failures, device-init failures and
        // incomplete captures remain warnings, not GPU blacklists.
        if (report.NativeCompared && report.NativePassed)
        {
            if (IsCurrentFidelityRejected())
            {
                _fidelityRejectedProject = null;
                _fidelityRejectedSequenceId = null;
                _fidelityRejectedRevision = -1;
                _fidelityRejectedProxyRevision = -1;
            }
            return;
        }
        if (!RenderingFidelityService.MustFallback(report))
            return;

        _fidelityRejectedProject = _project;
        _fidelityRejectedSequenceId = _project.ActiveSequenceId;
        _fidelityRejectedRevision = _revision;
        _fidelityRejectedProxyRevision = _proxies.Revision;
        var wasNative = _activeGpuFirstPlayback;
        _activeGpuFirstPlayback = false;
        if (_gpuCompositeSurface?.IsReady == true)
            await StopGpuCompositingAsync();
        if (_playingRequested && wasNative)
            PlayCurrentSegment();
        else if (!_playingRequested)
            QueueStillPreview();
        SetStatus("GPU FX disabled for the current edit revision: " +
            "native output differed from the full-export BGRA reference. " +
            "FFmpeg preview restored. Revalidate after correcting the mismatch.");
    }
}
