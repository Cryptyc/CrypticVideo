using Avalonia;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Timeline zoom with a fixed anchor: the time under the pointer (wheel) or
/// the playhead (toolbar/keyboard) keeps its position in the viewport.
/// </summary>
public partial class MainWindow
{
    private double TimelineContentSeconds() => Math.Max(
        _project.Clips.Select(c => c.Start + c.Duration).DefaultIfEmpty(0).Max(),
        _project.Markers.Select(m => m.Time).DefaultIfEmpty(0).Max());

    /// <summary>Apply a zoom level and scroll so <paramref name="anchorSeconds"/>
    /// stays <paramref name="anchorOffset"/> pixels from the viewport's left edge.</summary>
    private void ApplyTimelineZoom(double pixelsPerSecond, double anchorSeconds, double anchorOffset)
    {
        _project.ZoomPixelsPerSecond = TimelineZoom.Clamp(pixelsPerSecond, TimelineContentSeconds());
        Timeline.Refresh();
        // The scroll extent must reflect the new width before the offset is set.
        TimelineScroll.UpdateLayout();
        var x = Math.Max(0, Timeline.XForTime(anchorSeconds) - anchorOffset);
        TimelineScroll.Offset = new Vector(x, TimelineScroll.Offset.Y);
        UpdateTimelineViewport();
        MarkDirty();
    }

    /// <summary>Anchor on the playhead when visible, otherwise on the viewport centre.</summary>
    private (double Seconds, double Offset) PlayheadZoomAnchor()
    {
        var left = TimelineScroll.Offset.X;
        var width = Math.Max(1, TimelineScroll.Viewport.Width);
        var playheadOffset = Timeline.XForTime(_project.PlayheadSeconds) - left;
        if (playheadOffset >= 0 && playheadOffset <= width)
            return (_project.PlayheadSeconds, playheadOffset);
        var centre = left + width / 2;
        var seconds = Math.Max(0, (centre - Timeline.XForTime(0)) / _project.ZoomPixelsPerSecond);
        return (seconds, width / 2);
    }

    private void StepTimelineZoom(int direction)
    {
        var (anchor, offset) = PlayheadZoomAnchor();
        ApplyTimelineZoom(TimelineZoom.Step(_project.ZoomPixelsPerSecond, direction,
            TimelineContentSeconds()), anchor, offset);
        SetStatus($"Timeline zoom: {ZoomDescription()}.");
    }

    private void ZoomToFrames()
    {
        var (anchor, offset) = PlayheadZoomAnchor();
        ApplyTimelineZoom(TimelineZoom.FrameLevel(_project.FrameRate, TimelineContentSeconds()),
            anchor, offset);
        SetStatus($"Timeline zoomed to individual frames ({ZoomDescription()}).");
    }

    private string ZoomDescription()
    {
        var perFrame = _project.ZoomPixelsPerSecond / Math.Max(1, _project.FrameRate);
        return perFrame >= 1
            ? $"{perFrame:0.#} px per frame"
            : $"{_project.ZoomPixelsPerSecond:0} px per second";
    }
}
