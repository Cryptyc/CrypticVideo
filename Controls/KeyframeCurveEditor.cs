using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using CrypticVideo.Models;

namespace CrypticVideo.Controls;

/// <summary>
/// Interactive per-property animation graph. Click the graph to seek, double
/// click to add a point, and drag points horizontally/vertically. Editing
/// gestures are one undoable operation through EditStarting/EditCompleted.
/// </summary>
internal sealed class KeyframeCurveEditor : Control
{
    private readonly IBrush _background = Brush.Parse("#121925");
    private readonly IBrush _grid = Brush.Parse("#415675");
    private readonly IBrush _curve = Brush.Parse("#70B9FA");
    private readonly IBrush _point = Brush.Parse("#FFD173");
    private readonly IBrush _playhead = Brush.Parse("#FC777C");
    private readonly IBrush _label = Brush.Parse("#B7C9DF");
    private ClipKeyframe? _dragging;
    private bool _changed;

    public TimelineClip? EditedClip { get; set; }
    public ClipKeyframeProperty Property { get; set; }
    public double FrameRate { get; set; } = 30;
    public double PlayheadTime { get; set; }
    public event Action? EditStarting;
    public event Action? Edited;
    public event Action? EditCompleted;
    public event Action<double>? SeekRequested;

    public KeyframeCurveEditor()
    {
        MinHeight = 184;
        Height = 184;
        ClipToBounds = true;
        Focusable = true;
    }

    private Rect Graph => new(44, 10, Math.Max(16, Bounds.Width - 55),
        Math.Max(16, Bounds.Height - 45));

    private double TimeAt(double x)
    {
        if (EditedClip is null) return 0;
        return Math.Clamp((x - Graph.X) / Graph.Width, 0, 1) * EditedClip.Duration;
    }

    private double ValueAt(double y)
    {
        var (min, max) = ClipKeyframeMath.Range(Property);
        var fraction = Math.Clamp((Graph.Bottom - y) / Graph.Height, 0, 1);
        return min + fraction * (max - min);
    }

    private Point ToPoint(double time, double value)
    {
        var (min, max) = ClipKeyframeMath.Range(Property);
        var fraction = Math.Clamp((value - min) / (max - min), 0, 1);
        return new Point(Graph.X + time / Math.Max(1e-6, EditedClip?.Duration ?? 1) * Graph.Width,
            Graph.Bottom - fraction * Graph.Height);
    }

    private static void Label(DrawingContext context, string value, double x, double y,
        IBrush brush)
    {
        context.DrawText(new FormattedText(value, CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, new Typeface("Inter"), 10, brush),
            new Point(x, y));
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var rect = Graph;
        context.DrawRectangle(_background, new Pen(_grid), rect, 4, 4);
        var (min, max) = ClipKeyframeMath.Range(Property);
        for (var index = 0; index <= 4; index++)
        {
            var y = rect.Bottom - index * rect.Height / 4;
            context.DrawLine(new Pen(_grid, .7),
                new Point(rect.X, y), new Point(rect.Right, y));
            Label(context, (min + index * (max - min) / 4).ToString("0.#",
                CultureInfo.CurrentCulture), 2, y - 6, _label);
        }

        var clip = EditedClip;
        if (clip is null || clip.Duration <= 0)
        {
            Label(context, "Select a clip to edit its animation", rect.X + 10,
                rect.Y + 12, _label);
            return;
        }
        for (var index = 0; index <= 4; index++)
        {
            var x = rect.X + index * rect.Width / 4;
            context.DrawLine(new Pen(_grid, .6),
                new Point(x, rect.Y), new Point(x, rect.Bottom));
            Label(context, (clip.Duration * index / 4).ToString("0.##",
                CultureInfo.CurrentCulture) + "s",
                Math.Min(x, rect.Right - 40), rect.Bottom + 4, _label);
        }

        // Sampling is solely for visualization; FFmpeg and C# evaluate the
        // exact keyframe interpolation, not these display segments.
        var count = Math.Clamp((int)rect.Width, 40, 360);
        var points = clip.Keyframes.Where(k => k.Property == Property)
            .OrderBy(k => k.Time).ToArray();
        var baseline = ClipKeyframeMath.BaseValue(clip.GetEffects(), Property);
        var previous = ToPoint(0, ClipKeyframeMath.EvaluateSorted(baseline, points, 0));
        var pen = new Pen(_curve, 2);
        for (var index = 1; index <= count; index++)
        {
            var time = clip.Duration * index / count;
            var next = ToPoint(time,
                ClipKeyframeMath.EvaluateSorted(baseline, points, time));
            context.DrawLine(pen, previous, next);
            previous = next;
        }

        foreach (var keyframe in points)
        {
            var point = ToPoint(keyframe.Time, keyframe.Value);
            context.DrawEllipse(_point, new Pen(_background, 1.2),
                point, 5.5, 5.5);
        }

        var localTime = PlayheadTime - clip.Start;
        if (localTime >= 0 && localTime <= clip.Duration)
        {
            var x = ToPoint(localTime, min).X;
            context.DrawLine(new Pen(_playhead, 1),
                new Point(x, rect.Y), new Point(x, rect.Bottom));
        }
        Label(context, "Click to seek  ·  Double-click to add  ·  Drag dots to edit",
            rect.X, Bounds.Height - 13, _label);
    }

    private ClipKeyframe? Hit(Point point)
    {
        if (EditedClip is null) return null;
        return EditedClip.Keyframes.Where(k => k.Property == Property)
            .OrderBy(k => Math.Pow(ToPoint(k.Time, k.Value).X - point.X, 2) +
                          Math.Pow(ToPoint(k.Time, k.Value).Y - point.Y, 2))
            .FirstOrDefault(k =>
            {
                var location = ToPoint(k.Time, k.Value);
                var dx = location.X - point.X;
                var dy = location.Y - point.Y;
                return dx * dx + dy * dy <= 100;
            });
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (EditedClip is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();
        var point = e.GetPosition(this);
        if (!Graph.Contains(point)) return;
        var hit = Hit(point);
        if (hit is not null)
        {
            SeekRequested?.Invoke(EditedClip.Start + hit.Time);
            _dragging = hit;
            _changed = false;
            EditStarting?.Invoke();
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        var time = Math.Round(TimeAt(point.X) * FrameRate) / FrameRate;
        if (e.ClickCount >= 2)
        {
            EditStarting?.Invoke();
            EditedClip.SetKeyframe(Property, time, ValueAt(point.Y));
            Edited?.Invoke();
            EditCompleted?.Invoke();
            InvalidateVisual();
        }
        SeekRequested?.Invoke(EditedClip.Start + time);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (EditedClip is null || _dragging is null) return;
        var position = e.GetPosition(this);
        var original = _dragging;
        var moved = EditedClip.MoveKeyframe(original, TimeAt(position.X),
            ValueAt(position.Y), FrameRate);
        _dragging = moved;
        if (moved == original) return;
        _changed = true;
        Edited?.Invoke();
        InvalidateVisual();
        e.Handled = true;
    }

    private void EndDrag()
    {
        if (_dragging is null) return;
        var point = _dragging;
        _dragging = null;
        EditCompleted?.Invoke();
        if (_changed && EditedClip is not null)
            SeekRequested?.Invoke(EditedClip.Start + point.Time);
        _changed = false;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragging is null) return;
        EndDrag();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndDrag();
    }
}
