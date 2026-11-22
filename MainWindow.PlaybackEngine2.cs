using Avalonia.Interactivity;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>Interactive preview-only quality policy. Capture, FFV1 disk
/// segments and deliverables remain at their original configured quality.</summary>
public partial class MainWindow
{
    private void UpdatePreviewQualityButton()
    {
        if (_previewQualityButton is null) return;
        _previewQualityButton.Content = _previewResolutionMode switch
        {
            PreviewResolutionMode.Full => "Preview: Full",
            PreviewResolutionMode.Balanced => "Preview: Balanced",
            PreviewResolutionMode.Performance => "Preview: Fast",
            _ => "Preview: Auto"
        };
    }

    private void TogglePreviewQuality_Click(object? sender, RoutedEventArgs e)
    {
        var resume = _playingRequested;
        PausePlayback();
        _seekCancellation?.Cancel();
        _stillCache.Clear();
        _previewResolutionMode = _previewResolutionMode switch
        {
            PreviewResolutionMode.Adaptive => PreviewResolutionMode.Balanced,
            PreviewResolutionMode.Balanced => PreviewResolutionMode.Full,
            PreviewResolutionMode.Full => PreviewResolutionMode.Performance,
            _ => PreviewResolutionMode.Adaptive
        };
        _compositePlayer.ResolutionMode = _previewResolutionMode;
        UpdatePreviewQualityButton();
        try { PreviewEngine2Settings.Save(_previewResolutionMode); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus("Preview mode could not be saved: " + ex.Message);
        }
        if (resume)
        {
            _playingRequested = true;
            SetPlayButtons();
            PlayCurrentSegment();
        }
        else QueueStillPreview();
        SetStatus(_previewResolutionMode switch
        {
            PreviewResolutionMode.Full =>
                "Full preview: native GPU up to UHD 4K, paused originals at sequence quality; realtime software remains 960×540.",
            PreviewResolutionMode.Balanced =>
                "Balanced: GPU and paused original frames up to 1080p; realtime software remains 960×540.",
            PreviewResolutionMode.Performance =>
                "Fast: native GPU output up to 540p and software composition at 640×360.",
            _ =>
                "Auto preview: adaptive realtime output and high-quality original-media frames when paused."
        });
    }
}
