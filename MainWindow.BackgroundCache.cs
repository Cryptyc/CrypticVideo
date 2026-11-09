using Avalonia.Threading;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private void InitializeRenderCache()
    {
        _renderCache.Configure(_editorSettings.BackgroundRenderEnabled,
            _editorSettings.RenderCacheMegabytes);
        _compositePlayer.RenderCache = _renderCache;
        _renderCache.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            if (_closing) return;
            Timeline.PreviewCacheRanges = _renderCache.Ranges;
            Timeline.InvalidateVisual();
            UpdateRenderCacheButton();
        });
        _renderCacheDebounce.Tick += (_, _) =>
        {
            _renderCacheDebounce.Stop();
            if (_closing || !_renderCache.Enabled || _project.Clips.Count == 0)
                return;
            try
            {
                // Capture source paths, current effects and proxies on the UI
                // thread. Background jobs never dereference mutable editor models.
                _renderCache.Schedule(CapturePreviewSequence(),
                    _project.PlayheadSeconds);
            }
            catch (Exception)
            {
                // A temporarily invalid edit or missing source is diagnosed
                // by the foreground preview, not by low-priority caching.
            }
        };
    }

    private void RequestRenderCacheSchedule()
    {
        if (_closing || !_renderCache.Enabled) return;
        _renderCacheDebounce.Stop();
        _renderCacheDebounce.Start();
    }

    private void OnRenderCachePlaybackFrame(double seconds)
    {
        var frame = (int)Math.Round(seconds * _project.FrameRate);
        var tile = frame / BackgroundPreviewCache.SegmentFrames;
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
        _renderCache.Configure(_editorSettings.BackgroundRenderEnabled,
            _editorSettings.RenderCacheMegabytes);
        try { EditorPreferences.Save(_editorSettings); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus($"Unable to save render cache preference: {ex.Message}");
        }
        Timeline.PreviewCacheRanges = _renderCache.Ranges;
        Timeline.InvalidateVisual();
        UpdateRenderCacheButton();
        RequestRenderCacheSchedule();
        if (!_playingRequested) QueueStillPreview();
        SetStatus(_renderCache.Enabled
            ? "Background rendering enabled; completed previews are reused during play and scrub."
            : "Background rendering off; playback uses live FFmpeg composition.");
    }

    private async void ClearRenderCache_Click(object? sender,
        Avalonia.Interactivity.RoutedEventArgs e)
    {
        PausePlayback();
        _seekCancellation?.Cancel();
        _renderCacheDebounce.Stop();
        try
        {
            await _renderCache.ClearAsync();
            _stillCache.Clear();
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
