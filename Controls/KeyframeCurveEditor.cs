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
    private double _handleEndTime;
    private double _velocityDragLimit;
    private double _viewStart, _viewScale = 1;
    public void ResetView() { _viewStart = 0; _viewScale = 1; InvalidateVisual(); }
    private double ViewDuration => Math.Max(1e-6, (EditedClip?.Duration ?? 1) / _viewScale);
    private bool _showVelocity;
    public bool ShowVelocity
    {
        get=>_showVelocity;
        set {if(_showVelocity!=value){EndDrag();_showVelocity=value;InvalidateVisual();}}
    }
    private double _velocityLimit = 1;
    private (double Min, double Max) DisplayRange => ShowVelocity
        ? (-_velocityLimit, _velocityLimit) : ClipKeyframeMath.Range(Property);

    private TimelineClip? _editedClip;
    public TimelineClip? EditedClip
    {
        get => _editedClip;
        set
        {
            if (!ReferenceEquals(_editedClip, value)) { EndDrag(); ResetView(); }
            _editedClip = value;
            _viewStart=Math.Clamp(_viewStart,0,Math.Max(0,(value?.Duration??0)-ViewDuration));
        }
    }
    private ClipKeyframeProperty _property;
    public ClipKeyframeProperty Property
    {
        get=>_property;
        set {if(_property!=value){EndDrag();_property=value;InvalidateVisual();}}
    }
    public double FrameRate { get; set; } = 30;
    public double PlayheadTime { get; set; }
    public event Action? EditStarting;
    public event Action? Edited;
    public Func<bool>? AcceptEdit { get; set; }
    public Func<TimelineClip,ClipKeyframeProperty,double,double,bool>? InsertKey { get; set; }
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
        return Math.Clamp(_viewStart + Math.Clamp((x - Graph.X) / Graph.Width, 0, 1) * ViewDuration, 0, EditedClip.Duration);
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
        return new Point(Graph.X + (time - _viewStart) / ViewDuration * Graph.Width,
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
            if(_dragging is not null) _velocityLimit=_velocityDragLimit;
            else
            {
                _velocityLimit=1;
                for(var i=1;i<points.Length;i++)
                {
                    var left=points[i-1];var right=points[i];
                    if(right.Time<_viewStart || left.Time>_viewStart+ViewDuration)continue;
                    void Include(double? v)
                    {
                        if(v is double slope && double.IsFinite(slope))
                            _velocityLimit=Math.Max(_velocityLimit,Math.Min(Math.Abs(slope),double.MaxValue/4));
                    }
                    Include(ClipKeyframeMath.EndpointVelocity(left,right,false));
                    Include(ClipKeyframeMath.EndpointVelocity(left,right,true));
                    for(var j=1;j<16;j++)Include(ClipKeyframeMath.SegmentVelocity(left,right,j/16d));
                }
            }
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
            Label(context, (_viewStart + ViewDuration * index / 4).ToString("0.##",
                CultureInfo.CurrentCulture) + "s",
                Math.Min(x, rect.Right - 40), rect.Bottom + 4, _label);
        }

        // Sampling is solely for visualization; FFmpeg and C# evaluate the
        // exact keyframe interpolation, not these display segments.
        var count = Math.Clamp((int)rect.Width, 40, 360);
        var baseline = ClipKeyframeMath.BaseValue(clip.GetEffects(), Property);
        double Sample(double t) => ShowVelocity ? ClipKeyframeMath.VelocitySorted(points, t)
            : ClipKeyframeMath.EvaluateSorted(baseline, points, t);
        var previous = ToPoint(_viewStart, Sample(_viewStart));
        var pen = new Pen(_curve, 2);
        var samples = Enumerable.Range(1, count).Select(i => _viewStart + ViewDuration * i / count)
            .Concat(points.Select(k => k.Time))
            .Where(t => t > _viewStart && t <= _viewStart + ViewDuration && t <= clip.Duration).Distinct().OrderBy(t => t);
        foreach (var time in samples)
        {
            var next = ToPoint(time, Sample(time));
            context.DrawLine(pen, previous, next);
            previous = next;
        }

        using (context.PushClip(rect))
        {
            foreach (var h in Handles(points))
            {
                if (!ShowVelocity) context.DrawLine(new Pen(_label, 1), ToPoint(h.AnchorTime, h.Anchor), h.Position);
                context.DrawRectangle(_label, new Pen(_background), new Rect(h.Position.X - 3.5,
                    h.Position.Y - 3.5, 7, 7));
            }
        }
        foreach (var keyframe in points)
        {
            if (ShowVelocity || keyframe.Time < _viewStart || keyframe.Time > _viewStart + ViewDuration) continue;
            var point = ToPoint(keyframe.Time, keyframe.Value);
            context.DrawEllipse(_point, new Pen(_background, 1.2),
                point, 5.5, 5.5);
        }

        var localTime = PlayheadTime - clip.Start;
        if (localTime >= _viewStart && localTime <= _viewStart + ViewDuration && localTime <= clip.Duration)
        {
            var x = ToPoint(localTime, min).X;
            context.DrawLine(new Pen(_playhead, 1),
                new Point(x, rect.Y), new Point(x, rect.Bottom));
        }
        Label(context, ShowVelocity ? "Velocity (units/s) · drag slope handles"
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
            if (ShowVelocity)
            {
                // Two independent endpoint slope controls are shown slightly
                // inside the segment to keep incoming/outgoing handles distinct.
                yield return (left, 1, ToPoint(left.Time + duration * .08,
                    (ClipKeyframeMath.EndpointVelocity(left,right,false) ?? Math.CopySign(_velocityLimit,b-left.Value))), left.Value, left.Time);
                yield return (left, 2, ToPoint(right.Time - duration * .08,
                    (ClipKeyframeMath.EndpointVelocity(left,right,true) ?? Math.CopySign(_velocityLimit,right.Value-c))), right.Value, right.Time);
            }
            else
            {
                yield return (left, 1, ToPoint(left.Time + duration * left.BezierTimeOut, b), left.Value, left.Time);
                yield return (left, 2, ToPoint(left.Time + duration * left.BezierTimeIn, c), right.Value, right.Time);
            }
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
        var hit = ShowVelocity ? null : Hit(point);
        if (hit is null || !ShowVelocity)
        {
            var keys = EditedClip.Keyframes.Where(k => k.Property == Property)
                .OrderBy(k => k.Time).ToArray();
            foreach (var handle in Handles(keys))
            {
                var dx = handle.Position.X - point.X;
                var dy = handle.Position.Y - point.Y;
                if (dx * dx + dy * dy > 64) continue;
                if (hit is not null && !e.KeyModifiers.HasFlag(KeyModifiers.Alt)) continue;
                _dragging = handle.Left;
                _handle = handle.Side;
                _handleAnchor = handle.Anchor;
                _handleEndTime = keys.First(k => k.Time > handle.Left.Time).Time;
                _velocityDragLimit = _velocityLimit;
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
        if (!ShowVelocity && e.ClickCount >= 2)
        {
            EditStarting?.Invoke();
            var at=Math.Clamp(time,0,EditedClip.Duration);
            bool accepted;
            if(InsertKey is not null)accepted=InsertKey(EditedClip,Property,at,ValueAt(point.Y));
            else
            {
                var plan=ClipKeyframeMath.PlanKeyEdit(EditedClip,Property,at,ValueAt(point.Y));
                accepted=plan is not null;
                if(plan is not null)
                {
                    ClipKeyframeMath.ApplyKeyPlan(EditedClip,plan);
                    accepted=AcceptEdit?.Invoke()!=false;
                }
            }
            if(accepted)Edited?.Invoke();
            EditCompleted?.Invoke();
            InvalidateVisual();
        }
        SeekRequested?.Invoke(EditedClip.Start + time);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (EditedClip is null || _dragging is null || !IsEnabled) return;
        var position = e.GetPosition(this);
        var original = _dragging;
        ClipKeyframe moved;
        if (_handle != 0)
        {
            if (!EditedClip.Keyframes.Contains(original)) return;
            var (min, max) = ClipKeyframeMath.Range(original.Property);
            var duration = _handleEndTime - original.Time;
            if (duration <= 0) return;
            var time = Math.Clamp((TimeAt(position.X) - original.Time) / duration, 0, 1);
            double offset;
            if (ShowVelocity)
            {
                var slope = (2 * Math.Clamp((Graph.Bottom-position.Y)/Graph.Height,0,1)-1)*_velocityDragLimit;
                time = _handle == 1 ? original.BezierTimeOut : original.BezierTimeIn;
                // A vertical temporal tangent has no finite slope control.
                // Pull that endpoint slightly into the segment when edited.
                if(_handle==1 && time<.001)time=Math.Min(.01,Math.Max(.001,original.BezierTimeIn));
                if(_handle==2 && time>.999)time=Math.Max(.99,Math.Min(.999,original.BezierTimeOut));
                var dx = _handle == 1 ? time : 1-time;
                offset = Math.Clamp(slope * duration * Math.Max(dx, 1e-9) / (max-min) * (_handle == 1 ? 1 : -1), -1, 1);
            }
            else offset = Math.Clamp((ValueAt(position.Y) - _handleAnchor) / (max - min), -1, 1);
            moved = _handle == 1 ? original with { BezierOut = offset,
                    BezierTimeOut = ShowVelocity?time:Math.Min(time,original.BezierTimeIn),
                    BezierTimeIn = ShowVelocity?Math.Max(time,original.BezierTimeIn):original.BezierTimeIn }
                : original with { BezierIn = offset, BezierTimeIn = ShowVelocity?time:Math.Max(time,original.BezierTimeOut),
                    BezierTimeOut = ShowVelocity?Math.Min(time,original.BezierTimeOut):original.BezierTimeOut };
            if (moved == original) return;
            EditedClip.Keyframes[EditedClip.Keyframes.IndexOf(original)] = moved;
        }
        else moved = EditedClip.MoveKeyframe(original, TimeAt(position.X),
            ValueAt(position.Y), FrameRate);
        if (moved == original || AcceptEdit?.Invoke()==false) return;
        _dragging = moved;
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

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (EditedClip is not { Duration: > 0 } clip || _dragging is not null ||
            !Graph.Contains(e.GetPosition(this)) || !e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            _viewStart = Math.Clamp(_viewStart - e.Delta.Y * ViewDuration * .15, 0, Math.Max(0, clip.Duration-ViewDuration));
        else
        {
            var ratio = Math.Clamp((e.GetPosition(this).X-Graph.X)/Graph.Width,0,1);
            var anchor = _viewStart + ratio*ViewDuration;
            _viewScale = Math.Clamp(_viewScale*Math.Pow(1.25,e.Delta.Y),1,128);
            _viewStart = Math.Clamp(anchor-ratio*ViewDuration,0,Math.Max(0,clip.Duration-ViewDuration));
        }
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndDrag();
    }
}
