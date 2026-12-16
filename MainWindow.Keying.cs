using CrypticVideo.Controls;
using CrypticVideo.Inspector;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// The viewer eyedropper for chroma keys. The inspector's
/// <see cref="KeyingPanel"/> arms it; the editor owns it because the picker
/// overlay sits on the preview surface and sampling reads the source frame.
/// </summary>
public partial class MainWindow
{
    private KeyColorPickerOverlay? _keyColorPicker;
    private string? _keyPickClipId, _keyPickSequenceId;

    bool IClipEditHost.IsPickingKeyColor => _keyColorPicker?.Active == true;
    void IClipEditHost.ToggleKeyColorPicker() => ToggleKeyColorPicker();
    void IClipEditHost.CancelKeyColorPicker() => CancelKeyColorPicker();

    private void ToggleKeyColorPicker()
    {
        if (_keyColorPicker is null) return;
        if (_keyColorPicker.Active)
        {
            CancelKeyColorPicker();
            return;
        }
        var clip = SelectedClip();
        if (clip is null || clip.IsAudio ||
            _project.LockedTracks[clip.TrackIndex])
            return;
        PausePlayback();
        _keyPickClipId = clip.Id;
        _keyPickSequenceId = _project.ActiveSequenceId;
        _keyColorPicker.Active = true;
        if (_maskOverlay is not null) _maskOverlay.IsHitTestVisible = false;
        if (_viewerTransform is not null)
            _viewerTransform.IsHitTestVisible = false;
        if (_viewerMotionPath is not null)
        {
            _viewerMotionPath.FinishGesture();
            _viewerMotionPath.IsHitTestVisible = false;
            _viewerMotionPath.IsVisible = false;
        }
        _inspector?.Keying.ShowPicking(true);
        SetStatus("Click the green/blue backdrop in the viewer to sample its colour.");
    }

    private void CancelKeyColorPicker()
    {
        if (_keyColorPicker is not null) _keyColorPicker.Active = false;
        if (_maskOverlay is not null)
            _maskOverlay.IsHitTestVisible =
                _maskOverlay.Editable && !_viewerTransformEnabled && !_viewerMotionPathEnabled;
        UpdateViewerTransformOverlay();
        _inspector?.Keying.ShowPicking(false);
        _keyPickClipId = null;
        _keyPickSequenceId = null;
    }

    private async Task SampleKeyColorAsync(double x, double y)
    {
        var id = _keyPickClipId;
        var sequence = _keyPickSequenceId;
        var project = _project;
        var clip = project.Clips.FirstOrDefault(c => c.Id == id);
        var source = clip is null ? null :
            project.Media.FirstOrDefault(a => a.Id == clip.MediaId);
        CancelKeyColorPicker();
        if (clip is null || source is null || source.IsMissing ||
            sequence != project.ActiveSequenceId) return;
        try
        {
            // Sample the unkeyed source, not the composited preview, so the
            // eyedropper cannot accidentally pick a lower timeline layer.
            var raw = await TimelineMediaDecoder.ReadVideoFrameAsync(
                source.FilePath, clip.SourceIn +
                Math.Clamp(project.PlayheadSeconds - clip.Start, 0, clip.Duration),
                CancellationToken.None);
            if (_closing || !ReferenceEquals(project, _project) ||
                project.ActiveSequenceId != sequence ||
                !project.Clips.Contains(clip)) return;
            var px = Math.Clamp((int)(x * TimelineMediaDecoder.ThumbnailWidth),
                0, TimelineMediaDecoder.ThumbnailWidth - 1);
            var py = Math.Clamp((int)(y * TimelineMediaDecoder.ThumbnailHeight),
                0, TimelineMediaDecoder.ThumbnailHeight - 1);
            var offset = (py * TimelineMediaDecoder.ThumbnailWidth + px) * 4;
            var color = $"#{raw[offset + 2]:X2}{raw[offset + 1]:X2}{raw[offset]:X2}";
            if (SelectedClip()?.Id != clip.Id)
            {
                SetStatus("Key colour sample discarded because selection changed.");
                return;
            }
            _inspector?.Keying.ApplySampledColor(color);
            UpdateInspector();
            SetStatus("Sampled backdrop colour " + color +
                ". Adjust similarity and despill to refine the matte.");
        }
        catch (Exception ex)
        {
            if (!_closing) SetStatus("Cannot sample source colour: " + ex.Message);
        }
    }
}
