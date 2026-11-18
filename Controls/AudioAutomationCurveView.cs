using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using CrypticVideo.Models;

namespace CrypticVideo.Controls;

/// <summary>
/// Timeline-time audio automation editor (not per-clip keyframes). Draws
/// ordered gain/pan knots; drag to move an existing point in time and value.
/// The workspace owns the undo transaction, locking and validation.
/// </summary>
internal sealed class AudioAutomationCurveView : Control
{
    private static readonly IBrush Grid = Brush.Parse("#405473");
    private static readonly IBrush Accent = Brush.Parse("#93C7F6");
    private static readonly IBrush Dot = Brush.Parse("#F3F7FF");
    private static readonly IBrush Base = Brush.Parse("#637894");
    private IReadOnlyList<AudioAutomationPoint> _points =
        Array.Empty<AudioAutomationPoint>();
    private double _duration = 10, _min = -60, _max = 12, _base;
    private int _drag = -1;
    private double _frame = 1.0 / 30;

    public event Action<int, double, double>? PointMoved;
    public AudioAutomationCurveView() { Height = 165; MinWidth = 185; }

    public void SetCurve(IReadOnlyList<AudioAutomationPoint>? points,
        double duration, double minimum, double maximum, double defaultValue,
        double framesPerSecond)
    {
        _points = points?.ToArray() ?? Array.Empty<AudioAutomationPoint>();
        _duration = Math.Max(1, duration);
        _min = minimum;
        _max = maximum;
        _base = defaultValue;
        _frame = 1.0 / Math.Max(1, framesPerSecond);
        InvalidateVisual();
    }

    private Rect Plot => new Rect(14, 9, Math.Max(1, Bounds.Width - 28),
        Math.Max(1, Bounds.Height - 20));
    private Point PointAt(double time, double value)
    {
        var r = Plot;
        return new Point(r.Left + Math.Clamp(time / _duration, 0, 1) * r.Width,
            r.Bottom - Math.Clamp((value - _min) / (_max - _min), 0, 1) * r.Height);
    }
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var r = Plot;
        context.DrawRectangle(Brush.Parse("#121D2D"), new Pen(Grid, 1), r);
        for (var i = 1; i <= 3; i++)
        {
            var y = r.Top + i * r.Height / 4;
            context.DrawLine(new Pen(Grid, .7),
                new Point(r.Left, y), new Point(r.Right, y));
        }

        var pen = new Pen(Accent, 2);
        if (_points.Count == 0)
        {
            var p = PointAt(0, _base);
            context.DrawLine(new Pen(Base, 1.3),
                new Point(r.Left, p.Y), new Point(r.Right, p.Y));
            return;
        }
        var previous = PointAt(0, _points[0].Value);
        foreach (var item in _points)
        {
            var point = PointAt(item.Time, item.Value);
            context.DrawLine(pen, previous, point);
            context.DrawEllipse(Dot, new Pen(Accent, 1.5), point, 4.5, 4.5);
            previous = point;
        }
        var finish = PointAt(_duration, _points[^1].Value);
        context.DrawLine(pen, previous, finish);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsEnabled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        var p = e.GetPosition(this);
        var nearest = -1;
        var distance = 12.0;
        for (var i = 0; i < _points.Count; i++)
        {
            var at = PointAt(_points[i].Time, _points[i].Value);
            var dx = at.X - p.X;
            var dy = at.Y - p.Y;
            var d = Math.Sqrt(dx * dx + dy * dy);
            if (d >= distance) continue;
            nearest = i;
            distance = d;
        }
        if (nearest < 0) return;
        _drag = nearest;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_drag < 0 || e.Pointer.Captured != this) return;
        var r = Plot;
        var at = e.GetPosition(this);
        var time = Math.Clamp((at.X - r.Left) / r.Width, 0, 1) * _duration;
        time = Math.Round(time / _frame) * _frame;
        if (_drag > 0)
            time = Math.Max(time, _points[_drag - 1].Time + _frame);
        if (_drag + 1 < _points.Count)
            time = Math.Min(time, _points[_drag + 1].Time - _frame);
        var value = Math.Clamp(_max - (at.Y - r.Top) / r.Height *
            (_max - _min), _min, _max);
        var original = _points[_drag];
        if (Math.Abs(original.Time - time) < 1e-5 &&
            Math.Abs(original.Value - value) < 1e-5) return;
        var updated = _points.ToArray();
        updated[_drag] = new AudioAutomationPoint(time, value);
        _points = updated;
        InvalidateVisual();
        PointMoved?.Invoke(_drag, time, value);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _drag = -1;
        if (e.Pointer.Captured == this) e.Pointer.Capture(null);
    }
}
