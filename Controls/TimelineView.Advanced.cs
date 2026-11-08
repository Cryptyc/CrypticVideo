using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Controls;

/// <summary>Advanced timeline controls and gestures, kept separate from the
/// established select/move/trim editing behaviour.</summary>
public partial class TimelineView
{
    private readonly IBrush _markerBrush = Brush.Parse("#F6CE6C");
    private readonly IBrush _lockActive = Brush.Parse("#C15D60");
    private AdvancedTimelineEdit? _advancedEdit;
    private string? _dragMarkerId;
    private double _dragMarkerStart;
    private double _advancedAnchor;

    private void DrawTrackLock(DrawingContext context, int track, double y)
    {
        if (Project is null) return;
        var locked = Project.LockedTracks[track];
        context.FillRectangle(locked ? _lockActive : _border,
            new Rect(83, y + 34, 34, 22));
        Label(context, locked ? "X" : "L", 94, y + 36, 12,
            locked ? Brushes.White : _text);
    }

    private void DrawMarkers(DrawingContext context, double viewLeft, double viewRight)
    {
        if (Project is null) return;
        foreach (var marker in Project.Markers)
        {
            var x = XAt(marker.Time);
            if (x < viewLeft || x > viewRight) continue;
            context.DrawLine(new Pen(_markerBrush, .7),
                new Point(x, RulerHeight), new Point(x, Bounds.Height));
            context.FillRectangle(_markerBrush, new Rect(x - 4, 1, 8, 12));
            Label(context, marker.Name.Length > 17 ?
                marker.Name[..17] + "…" : marker.Name,
                x + 7, 7, 10, _markerBrush);
        }
    }

    private bool TryHandleLockPress(PointerPressedEventArgs e, Point point)
    {
        if (Project is null || point.X < 83 || point.X > 117 ||
            point.Y < RulerHeight ||
            point.Y >= RulerHeight + TrackCount * TrackHeight)
            return false;
        var track = (int)((point.Y - RulerHeight) / TrackHeight);
        var rowY = (point.Y - RulerHeight) % TrackHeight;
        if (rowY < 34 || rowY >= 56) return false;
        TrackLockChanged?.Invoke(track, !Project.LockedTracks[track]);
        InvalidateVisual();
        e.Handled = true;
        return true;
    }

    private bool TryHandleMarkerPress(PointerPressedEventArgs e, Point point)
    {
        if (Project is null || point.X < HeaderWidth ||
            point.Y < 0 || point.Y >= RulerHeight) return false;
        var marker = Project.Markers
            .OrderBy(m => Math.Abs(XAt(m.Time) - point.X))
            .FirstOrDefault(m => Math.Abs(XAt(m.Time) - point.X) <= 6);
        if (marker is null) return false;
        if (e.ClickCount >= 2)
        {
            MarkerEditRequested?.Invoke(marker);
            e.Handled = true;
            return true;
        }
        _gesture = Gesture.Marker;
        _dragMarkerId = marker.Id;
        _dragMarkerStart = marker.Time;
        _editChanged = false;
        _gestureWasEditing = true;
        EditStarting?.Invoke();
        e.Pointer.Capture(this);
        e.Handled = true;
        return true;
    }

    /// <summary>Consumes the gesture when a non-select tool is active.</summary>
    private bool TryStartAdvancedGesture(PointerPressedEventArgs e,
        TimelineClip clip, Point point)
    {
        if (Project is null || Tool == TimelineTool.Select) return false;
        var left = XAt(clip.Start);
        var right = XAt(clip.Start + clip.Duration);
        var isLeft = Math.Abs(point.X - left) <= TrimHandlePixels;
        var isRight = Math.Abs(point.X - right) <= TrimHandlePixels;
        if (Tool is TimelineTool.Ripple or TimelineTool.Roll &&
            !isLeft && !isRight)
        {
            EditRejected?.Invoke("Grab a clip edge to ripple or roll trim.");
            return true;
        }
        var plan = AdvancedTimelineEdit.Create(Project, clip, Tool, isLeft);
        if (plan is null)
        {
            EditRejected?.Invoke("This edit needs unlocked, aligned clips and sufficient source handles.");
            return true;
        }
        _advancedEdit = plan;
        _advancedAnchor = Tool == TimelineTool.Slip || Tool == TimelineTool.Slide
            ? clip.Start : isLeft ? clip.Start : clip.Start + clip.Duration;
        _dragOrigin = point;
        _activeClip = clip;
        _gesture = Gesture.Advanced;
        _editChanged = false;
        _gestureWasEditing = true;
        EditStarting?.Invoke();
        e.Pointer.Capture(this);
        e.Handled = true;
        return true;
    }

    private bool TryHandleAdvancedMotion(PointerEventArgs e, Point point)
    {
        if (Project is null) return false;
        if (_gesture == Gesture.Marker)
        {
            var index = Project.Markers.FindIndex(m => m.Id == _dragMarkerId);
            if (index < 0) return true;
            var marker = Project.Markers[index];
            var time = TimelineEditing.Quantize(Project, TimeAt(point.X));
            if (SnappingEnabled && (e.KeyModifiers & KeyModifiers.Shift) == 0)
            {
                // Exclude the dragged marker's original position from snapping,
                // otherwise it can become magnetically stuck to itself.
                var distances = Project.Clips.SelectMany(c =>
                    new[] { c.Start, c.Start + c.Duration })
                    .Concat(Project.Markers.Where(m => m.Id != marker.Id)
                        .Select(m => m.Time)).Append(0)
                    .Where(t => Math.Abs(t - time) <= 9 / Pps);
                var best = distances.OrderBy(t => Math.Abs(t - time))
                    .Select(t => (double?)t).FirstOrDefault();
                if (best is not null) time = TimelineEditing.Quantize(Project, best.Value);
            }
            Project.Markers[index] = marker with { Time = time };
            _editChanged = Math.Abs(time - _dragMarkerStart) > 1e-6;
            InvalidateVisual();
            return true;
        }
        if (_gesture != Gesture.Advanced || _advancedEdit is null) return false;
        var delta = (point.X - _dragOrigin.X) / Pps;
        _snapGuideTime = null;
        if (Tool != TimelineTool.Slip && SnappingEnabled &&
            (e.KeyModifiers & KeyModifiers.Shift) == 0)
        {
            var proposed = _advancedAnchor + delta;
            var snapped = TimelineEditing.Snap(Project, proposed,
                _advancedEdit.AffectedClipIds, Pps);
            if (Math.Abs(snapped - proposed) > 1e-6)
                _snapGuideTime = snapped;
            delta = snapped - _advancedAnchor;
        }
        _advancedEdit.Apply(delta);
        _editChanged = _advancedEdit.HasChanges;
        InvalidateVisual();
        return true;
    }
}
