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
            PreviewResolutionMode.Adaptive => PreviewResolutionMode.Full,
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
                "Full preview: composite at 960×540, original export unaffected.",
            PreviewResolutionMode.Performance =>
                "Fast preview: composite at 640×360 and upscale to the viewer.",
            _ =>
                "Adaptive preview: full on simple edits, lower render cost for busy or slow playback."
        });
    }
}
