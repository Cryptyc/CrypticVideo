using Avalonia.Threading;
using CrypticVideo.Inspector;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Background preparation of stabilised footage. The inspector's
/// <see cref="StabilizationPanel"/> starts and cancels it; the job lives
/// here because it outlives inspector rebuilds and is cancelled when the
/// project changes or the editor closes.
/// </summary>
public partial class MainWindow
{
    private CancellationTokenSource? _stabilizationCancellation;
    private string? _stabilizationJobClipId;

    string? IClipEditHost.StabilizingClipId =>
        _stabilizationCancellation is null ? null : _stabilizationJobClipId;

    Task IClipEditHost.PrepareStabilizationAsync() => PrepareSelectedStabilizationAsync();

    void IClipEditHost.CancelStabilization() => _stabilizationCancellation?.Cancel();

    private async Task PrepareSelectedStabilizationAsync()
    {
        if (_stabilizationCancellation is not null) return;
        var clip = SelectedClip();
        var asset = clip is null ? null : _project.Media.FirstOrDefault(m =>
            m.Id == clip.MediaId);
        if (clip is null || asset is null || clip.IsAudio || asset.IsStillImage ||
            !clip.Stabilization.Enabled || _project.LockedTracks[clip.TrackIndex])
            return;
        var snapshot = clip.Stabilization;
        var clipId = clip.Id;
        var project = _project;
        var cancellation = new CancellationTokenSource();
        _stabilizationCancellation = cancellation;
        _stabilizationJobClipId = clipId;
        PausePlayback();
        UpdateInspector();
        var progress = new Progress<StabilizationProgress>(status =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_closing || cancellation.IsCancellationRequested ||
                    !ReferenceEquals(project, _project) || !ReferenceEquals(cancellation,
                        _stabilizationCancellation)) return;
                _inspector?.Stabilization.ShowProgress(status.Fraction);
                SetStatus($"Stabilising {clip.Name}: {status.Fraction:P0} — {status.Detail}");
            });
        });
        try
        {
            await VideoStabilizationService.PrepareAsync(
                asset.FilePath, snapshot, asset.DurationSeconds, progress,
                cancellation.Token);
            // The output is useful for other clips with the same source and
            // recipe, even if this clip was subsequently removed/trimmed.
            if (_closing || cancellation.IsCancellationRequested ||
                !ReferenceEquals(project, _project) ||
                !ReferenceEquals(cancellation, _stabilizationCancellation)) return;
            // The project revision does not change when a disposable
            // intermediate becomes ready. Stop the current seek burst or
            // QueueStillPreview would keep returning old source frames.
            _seekCancellation?.Cancel();
            _seekBurstActive = false;
            _stillCache.Clear();
            _scrubSnapshots.Clear();
            RequestRenderCacheSchedule();
            if (_playingRequested) PlayCurrentSegment();
            else QueueStillPreview();
            SetStatus($"Stabilised {clip.Name}. Preview and export use the " +
                "original-resolution smoothed footage.");
        }
        catch (OperationCanceledException)
        {
            if (!_closing && ReferenceEquals(project, _project) &&
                ReferenceEquals(cancellation, _stabilizationCancellation)) SetStatus("Video stabilisation cancelled.");
        }
        catch (Exception ex)
        {
            if (!_closing && ReferenceEquals(project, _project) &&
                ReferenceEquals(cancellation, _stabilizationCancellation)) SetStatus("Video stabilisation failed: " + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_stabilizationCancellation, cancellation))
            {
                _stabilizationCancellation = null;
                _stabilizationJobClipId = null;
            }
            cancellation.Dispose();
            if (!_closing) UpdateInspector();
        }
    }
}
