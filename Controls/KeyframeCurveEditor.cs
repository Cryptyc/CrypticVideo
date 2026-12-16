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
    private int _handle;
    private double _handleAnchor;
    public bool ShowVelocity { get; set; }
    private double _velocityLimit = 1;
    private (double Min, double Max) DisplayRange => ShowVelocity
        ? (-_velocityLimit, _velocityLimit) : ClipKeyframeMath.Range(Property);

    private TimelineClip? _editedClip;
    public TimelineClip? EditedClip
    {
        get => _editedClip;
        set
        {
            if (!ReferenceEquals(_editedClip, value)) EndDrag();
            _editedClip = value;
        }
    }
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
        var (min, max) = DisplayRange;
        var fraction = Math.Clamp((Graph.Bottom - y) / Graph.Height, 0, 1);
        return min + fraction * (max - min);
    }

    private Point ToPoint(double time, double value)
    {
        var (min, max) = DisplayRange;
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
        var clip = EditedClip;
        var points = clip?.Keyframes.Where(k => k.Property == Property)
            .OrderBy(k => k.Time).ToArray() ?? Array.Empty<ClipKeyframe>();
        if (ShowVelocity)
        {
            _velocityLimit = 1;
            for (var i = 1; i < points.Length; i++)
                for (var j = 0; j <= 16; j++)
                    _velocityLimit = Math.Max(_velocityLimit,
                        Math.Abs(ClipKeyframeMath.SegmentVelocity(points[i - 1], points[i], j / 16.0)));
        }
        var (min, max) = DisplayRange;
        for (var index = 0; index <= 4; index++)
        {
            var y = rect.Bottom - index * rect.Height / 4;
            context.DrawLine(new Pen(_grid, .7),
                new Point(rect.X, y), new Point(rect.Right, y));
            Label(context, (min + index * (max - min) / 4).ToString("0.#",
                CultureInfo.CurrentCulture), 2, y - 6, _label);
        }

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
        var baseline = ClipKeyframeMath.BaseValue(clip.GetEffects(), Property);
        double Sample(double t) => ShowVelocity ? ClipKeyframeMath.VelocitySorted(points, t)
            : ClipKeyframeMath.EvaluateSorted(baseline, points, t);
        var previous = ToPoint(0, Sample(0));
        var pen = new Pen(_curve, 2);
        var samples = Enumerable.Range(1, count).Select(i => clip.Duration * i / count)
            .Concat(points.Select(k => k.Time))
            .Where(t => t > 0 && t <= clip.Duration).Distinct().OrderBy(t => t);
        foreach (var time in samples)
        {
            var next = ToPoint(time, Sample(time));
            context.DrawLine(pen, previous, next);
            previous = next;
        }

        if (!ShowVelocity)
        {
            foreach (var h in Handles(points))
            {
                context.DrawLine(new Pen(_label, 1), ToPoint(h.AnchorTime, h.Anchor), h.Position);
                context.DrawRectangle(_label, new Pen(_background), new Rect(h.Position.X - 3.5,
                    h.Position.Y - 3.5, 7, 7));
            }
        }
        foreach (var keyframe in points)
        {
            if (ShowVelocity) continue;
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
        Label(context, ShowVelocity ? "Velocity (units/s) · click to seek"
            : "Drag dots or square Bézier handles · double-click to add",
            rect.X, Bounds.Height - 13, _label);
    }

    private IEnumerable<(ClipKeyframe Left, int Side, Point Position, double Anchor, double AnchorTime)> Handles(
        IReadOnlyList<ClipKeyframe> points)
    {
        for (var i = 1; i < points.Count; i++)
        {
            var left = points[i - 1];
            var right = points[i];
            if (left.Easing != KeyframeEasing.Bezier) continue;
            var (b, c) = ClipKeyframeMath.BezierControls(left, right);
            var duration = right.Time - left.Time;
            yield return (left, 1, ToPoint(left.Time + duration / 3, b), left.Value, left.Time);
            yield return (left, 2, ToPoint(left.Time + duration * 2 / 3, c), right.Value, right.Time);
        }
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
        if (ShowVelocity)
        {
            SeekRequested?.Invoke(EditedClip.Start + TimeAt(point.X));
            e.Handled = true;
            return;
        }
        var hit = Hit(point);
        if (hit is null)
        {
            var keys = EditedClip.Keyframes.Where(k => k.Property == Property)
                .OrderBy(k => k.Time).ToArray();
            foreach (var handle in Handles(keys))
            {
                var dx = handle.Position.X - point.X;
                var dy = handle.Position.Y - point.Y;
                if (dx * dx + dy * dy > 64) continue;
                _dragging = handle.Left;
                _handle = handle.Side;
                _handleAnchor = handle.Anchor;
                _changed = false;
                EditStarting?.Invoke();
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }
        }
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
        ClipKeyframe moved;
        if (_handle != 0)
        {
            if (!EditedClip.Keyframes.Contains(original)) return;
            var (min, max) = ClipKeyframeMath.Range(original.Property);
            var offset = Math.Clamp((ValueAt(position.Y) - _handleAnchor) / (max - min), -1, 1);
            moved = _handle == 1 ? original with { BezierOut = offset }
                : original with { BezierIn = offset };
            if (moved == original) return;
            EditedClip.Keyframes[EditedClip.Keyframes.IndexOf(original)] = moved;
        }
        else moved = EditedClip.MoveKeyframe(original, TimeAt(position.X),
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
        _handle = 0;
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
