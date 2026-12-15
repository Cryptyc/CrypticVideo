using Avalonia.Interactivity;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private EditorSettings _editorSettings = new();

    private async void Options_Click(object? sender, RoutedEventArgs e)
    {
        var dialog = new OptionsWindow(_editorSettings);
        var updated = await dialog.ShowDialog<EditorSettings?>(this);
        if (updated is null || updated == _editorSettings) return;
        try
        {
            EditorPreferences.Save(updated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus($"Could not save options: {ex.Message}");
            return;
        }

        var thumbnailsChanged = updated.Thumbnails != _editorSettings.Thumbnails;
        var cacheModeChanged = updated.BackgroundRenderEnabled != _editorSettings.BackgroundRenderEnabled;
        _editorSettings = updated;
        Timeline.ThumbnailMode = updated.Thumbnails;
        CancelRenderCachePlanning();
        _renderCache.Configure(updated.BackgroundRenderEnabled,
            updated.RenderCacheMegabytes);
        if (cacheModeChanged)
        {
            if (_renderCache.Enabled) RestoreSavedPrerenderRegions();
            InvalidateRenderCacheStills();
        }
        UpdateRenderCacheButton();
        RequestRenderCacheSchedule();
        if (cacheModeChanged && _playingRequested)
        {
            _activePlaybackGeneration = -1;
            StopCompositeTransport();
            PlayCurrentSegment();
        }
        else if (cacheModeChanged) QueueStillPreview();
        if (thumbnailsChanged)
        {
            // Discard queued filmstrip decodes immediately. Otherwise they
            // may occupy both FFmpeg workers after thumbnails are switched
            // off or switched to the one-frame mode.
            _timelineMediaCache.Clear();
            Timeline.InvalidateVisual();
        }

        SetStatus($"Options saved. Timeline thumbnails: {updated.Thumbnails}; " +
            $"default exports: {(updated.ExportEncoding == ExportEncodingPreference.SoftwareOnly
                ? "software" : "hardware preferred")}.");
    }
}
