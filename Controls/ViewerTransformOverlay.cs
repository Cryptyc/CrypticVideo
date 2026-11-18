using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using CrypticVideo.Models;

namespace CrypticVideo.Controls;

/// <summary>Values edited by the viewer handles. They use the same stored
/// pixel space and keyframe properties as Clip Effects, not screen pixels.</summary>
internal sealed record ViewerTransformValues(
    double Rotation, double Zoom, double PositionX, double PositionY);

internal enum ViewerTransformAction { Move, Scale, Rotate }

/// <summary>
/// Non-destructive selection outline above the preview bitmap. Handles are
/// available only in explicit Transform mode; existing mask and eyedropper
/// tools retain their own hit testing. Drawing does not alter the rendered
/// frame, so it never appears in exports.
/// </summary>
internal sealed class ViewerTransformOverlay : Control
{
    private enum Drag { None, Move, Scale, Rotate }
    private Drag _drag;
    private Point _origin;
    private ViewerTransformValues _initial = new(0, 1, 0, 0);
    private double _initialPointerDistance, _initialPointerAngle;
    private double _sourceAspect = ViewerCanvas.FrameAspect;
    private double _canvasAspect = ViewerCanvas.FrameAspect;
    private double _positionWidth = 960, _positionHeight = 540;
    private CanvasFit _fit;
    private ViewerTransformValues _values = new(0, 1, 0, 0);
    private string? _clipId;
    private bool _editable, _guides, _snapping = true;

    public bool Guides { get => _guides; set { _guides = value; InvalidateVisual(); } }
    public bool Snapping { get => _snapping; set { _snapping = value; InvalidateVisual(); } }
    public bool IsDragging => _drag != Drag.None;
    public event Action? EditStarted;
    public event Action<ViewerTransformAction, ViewerTransformValues>? Edited;
    public event Action? EditFinished;

    public void Show(string? clipId, ViewerTransformValues values,
        double sourceAspect, double canvasAspect, CanvasFit fit,
        double positionWidth, double positionHeight, bool editable)
    {
        if (_drag != Drag.None && clipId != _clipId) EndDrag();
        _clipId = clipId;
        _values = values;
        _sourceAspect = double.IsFinite(sourceAspect) && sourceAspect > 0
            ? sourceAspect : ViewerCanvas.FrameAspect;
        _canvasAspect = double.IsFinite(canvasAspect) && canvasAspect > 0
            ? canvasAspect : ViewerCanvas.FrameAspect;
        _positionWidth = Math.Max(1, positionWidth);
        _positionHeight = Math.Max(1, positionHeight);
        _fit = fit;
        _editable = editable && clipId is not null;
        IsHitTestVisible = _editable;
        InvalidateVisual();
    }

    private Rect ImageArea() => ViewerCanvas.Area(Bounds.Size, _canvasAspect);

    private (Point Center, double Width, double Height) Geometry()
    {
        var frame = ImageArea();
        var width = _fit == CanvasFit.Stretch ? frame.Width :
            _fit == CanvasFit.Fill
                ? Math.Max(frame.Width, frame.Height * _sourceAspect)
                : Math.Min(frame.Width, frame.Height * _sourceAspect);
        var height = _fit == CanvasFit.Stretch ? frame.Height : width / _sourceAspect;
        var center = new Point(frame.Center.X + _values.PositionX /
                _positionWidth * frame.Width,
            frame.Center.Y + _values.PositionY / _positionHeight * frame.Height);
        return (center, width * _values.Zoom, height * _values.Zoom);
    }

    private static Point Transform(Point center, double x, double y, double radians)
    {
        var cosine = Math.Cos(radians);
        var sine = Math.Sin(radians);
        return new Point(center.X + x * cosine - y * sine,
            center.Y + x * sine + y * cosine);
    }

    private Point[] Corners()
    {
        var (center, width, height) = Geometry();
        var angle = _values.Rotation * Math.PI / 180;
        return new[]
        {
            Transform(center, -width / 2, -height / 2, angle),
            Transform(center, width / 2, -height / 2, angle),
            Transform(center, width / 2, height / 2, angle),
            Transform(center, -width / 2, height / 2, angle)
        };
    }

    private Point RotationHandle(Point[] corners)
    {
        var top = new Point((corners[0].X + corners[1].X) / 2,
            (corners[0].Y + corners[1].Y) / 2);
        var a = _values.Rotation * Math.PI / 180;
        return new Point(top.X + Math.Sin(a) * 30, top.Y - Math.Cos(a) * 30);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var frame = ImageArea();
        if (frame.Width < 2 || frame.Height < 2) return;
        if (_guides)
        {
            var guide = new Pen(Brush.Parse("#9AC2E5CF"), 1);
            for (var i = 1; i < 3; i++)
            {
                var x = frame.X + frame.Width * i / 3;
                var y = frame.Y + frame.Height * i / 3;
                context.DrawLine(guide, new Point(x, frame.Y),
                    new Point(x, frame.Bottom));
                context.DrawLine(guide, new Point(frame.X, y),
                    new Point(frame.Right, y));
            }
            context.DrawRectangle(null, guide, new Rect(frame.X + 5,
                frame.Y + 5, Math.Max(1, frame.Width - 10),
                Math.Max(1, frame.Height - 10)));
        }
        if (!_editable) return;
        var corners = Corners();
        var outline = new Pen(Brush.Parse("#FF9CC7FF"), 2);
        var white = Brush.Parse("#FFEAF5FF");
        for (var i = 0; i < 4; i++)
        {
            context.DrawLine(outline, corners[i], corners[(i + 1) % 4]);
            context.DrawRectangle(white, outline,
                new Rect(corners[i].X - 5, corners[i].Y - 5, 10, 10));
        }
        var (center, _, _) = Geometry();
        context.DrawLine(outline, new Point(center.X - 9, center.Y),
            new Point(center.X + 9, center.Y));
        context.DrawLine(outline, new Point(center.X, center.Y - 9),
            new Point(center.X, center.Y + 9));
        var rotate = RotationHandle(corners);
        context.DrawLine(outline,
            new Point((corners[0].X + corners[1].X) / 2,
                (corners[0].Y + corners[1].Y) / 2), rotate);
        context.DrawEllipse(white, outline, rotate, 6, 6);
    }

    private bool ContainsClip(Point position)
    {
        var (center, width, height) = Geometry();
        var radians = -_values.Rotation * Math.PI / 180;
        var dx = position.X - center.X;
        var dy = position.Y - center.Y;
        var x = dx * Math.Cos(radians) - dy * Math.Sin(radians);
        var y = dx * Math.Sin(radians) + dy * Math.Cos(radians);
        return Math.Abs(x) <= width / 2 + 8 &&
            Math.Abs(y) <= height / 2 + 8;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!_editable || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        var point = e.GetPosition(this);
        var rotate = RotationHandle(Corners());
        if (Distance(point, rotate) <= 14)
            _drag = Drag.Rotate;
        else if (Corners().Any(corner => Distance(point, corner) <= 13))
            _drag = Drag.Scale;
        else if (ContainsClip(point))
            _drag = Drag.Move;
        else return;
        _origin = point;
        _initial = _values;
        var center = Geometry().Center;
        _initialPointerDistance = Math.Max(1, Distance(point, center));
        _initialPointerAngle = Math.Atan2(point.Y - center.Y,
            point.X - center.X);
        e.Pointer.Capture(this);
        EditStarted?.Invoke();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_drag == Drag.None) return;
        var pos = e.GetPosition(this);
        var frame = ImageArea();
        if (frame.Width < 1 || frame.Height < 1) return;
        var (center, _, _) = Geometry();
        var next = _initial;
        ViewerTransformAction kind;
        switch (_drag)
        {
            case Drag.Move:
                kind = ViewerTransformAction.Move;
                var dx = (pos.X - _origin.X) / frame.Width * _positionWidth;
                var dy = (pos.Y - _origin.Y) / frame.Height * _positionHeight;
                var x = _initial.PositionX + dx;
                var y = _initial.PositionY + dy;
                if (_snapping && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
                {
                    if (Math.Abs(x / _positionWidth * frame.Width) < 9) x = 0;
                    if (Math.Abs(y / _positionHeight * frame.Height) < 9) y = 0;
                }
                next = next with
                {
                    PositionX = Math.Clamp(x, -960, 960),
                    PositionY = Math.Clamp(y, -540, 540)
                };
                break;
            case Drag.Scale:
                kind = ViewerTransformAction.Scale;
                next = next with
                {
                    Zoom = Math.Clamp(_initial.Zoom *
                        Distance(pos, center) / _initialPointerDistance, .25, 4)
                };
                break;
            default:
                kind = ViewerTransformAction.Rotate;
                var a = Math.Atan2(pos.Y - center.Y, pos.X - center.X);
                var delta = (a - _initialPointerAngle) * 180 / Math.PI;
                if (delta > 180) delta -= 360;
                if (delta < -180) delta += 360;
                var degrees = _initial.Rotation + delta;
                if (_snapping && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
                {
                    var stepped = Math.Round(degrees / 15) * 15;
                    if (Math.Abs(degrees - stepped) < 3) degrees = stepped;
                }
                next = next with { Rotation = Math.Clamp(degrees, -180, 180) };
                break;
        }
        _values = next;
        InvalidateVisual();
        Edited?.Invoke(kind, next);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag == Drag.None) return;
        e.Pointer.Capture(null);
        EndDrag();
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndDrag();
    }

    private void EndDrag()
    {
        if (_drag == Drag.None) return;
        _drag = Drag.None;
        EditFinished?.Invoke();
    }

    private static double Distance(Point a, Point b) =>
        Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));
}
