using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using CrypticVideo.Models;

namespace CrypticVideo.Controls;

/// <summary>Clip-relative position path in the same reference coordinates as the
/// transform properties. Paired X/Y keyframes can be dragged as one edit.</summary>
internal sealed class KeyframeMotionPath : Control
{
    private TimelineClip? _clip;
    private TimelineClip? _dragClip;
    private double _playhead;
    private double? _dragTime;
    private readonly IBrush _background = Brush.Parse("#121925");
    private readonly IBrush _grid = Brush.Parse("#415675");
    private readonly IBrush _path = Brush.Parse("#70B9FA");
    private readonly IBrush _key = Brush.Parse("#FFD173");
    private readonly IBrush _play = Brush.Parse("#FC777C");

    public event Action? EditStarting;
    public event Action? Edited;
    public event Action? EditCompleted;
    public event Action<double>? SeekRequested;

    public KeyframeMotionPath(bool viewer = false)
    {
        IsViewer = viewer;
        if (!viewer) Height = MinHeight = 184;
        ClipToBounds = true;
    }
    public bool IsViewer { get; }
    public double CanvasAspect { get; set; } = 16d/9;
    public double PositionWidth { get; set; } = 1920;
    public double PositionHeight { get; set; } = 1080;
    public void FinishGesture() => End();
    private Rect Plot => IsViewer ? ViewerCanvas.Area(Bounds.Size, CanvasAspect)
        : new(12, 12, Math.Max(1, Bounds.Width - 24), Math.Max(1, Bounds.Height - 24));
    private Point Map(double x, double y) => new(Plot.Center.X + x / PositionWidth * Plot.Width,
        Plot.Center.Y + y / PositionHeight * Plot.Height);
    public void Show(TimelineClip? clip, double playhead)
    {
        if (!ReferenceEquals(clip, _clip)) End();
        _clip = clip;
        _playhead = playhead;
        InvalidateVisual();
    }

    private static ClipKeyframe[] Keys(TimelineClip clip, ClipKeyframeProperty p) =>
        clip.Keyframes.Where(k => k.Property == p).OrderBy(k => k.Time).ToArray();
    private Point At(TimelineClip clip, ClipKeyframe[] xs, ClipKeyframe[] ys, double time) =>
        Map(ClipKeyframeMath.EvaluateSorted(clip.PositionX, xs, time),
            ClipKeyframeMath.EvaluateSorted(clip.PositionY, ys, time));
    private static IEnumerable<double> Paired(ClipKeyframe[] xs, ClipKeyframe[] ys) =>
        xs.Where(x => ys.Any(y => Math.Abs(x.Time - y.Time) < 1e-8)).Select(x => x.Time);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Plot.Width < 1 || Plot.Height < 1) return;
        if (!IsViewer)
        {
            context.DrawRectangle(_background, new Pen(_grid), Plot);
            context.DrawLine(new Pen(_grid), Map(-960, 0), Map(960, 0));
            context.DrawLine(new Pen(_grid), Map(0, -540), Map(0, 540));
        }
        using var clipArea = context.PushClip(Plot);
        if (_clip is not { IsAudio: false, IsAdjustmentLayer: false } clip) return;
        var xs = Keys(clip, ClipKeyframeProperty.PositionX);
        var ys = Keys(clip, ClipKeyframeProperty.PositionY);
        if (xs.Length == 0 && ys.Length == 0) return;
        var previous = At(clip, xs, ys, 0);
        // Include all key times; short segments must not vanish between samples.
        var times = Enumerable.Range(1, 128).Select(i => clip.Duration * i / 128)
            .Concat(xs.Select(k => k.Time)).Concat(ys.Select(k => k.Time)).Distinct().OrderBy(t => t);
        var pen = new Pen(_path, 2);
        foreach (var time in times)
        {
            var next = At(clip, xs, ys, time);
            context.DrawLine(pen, previous, next);
            previous = next;
        }
        foreach (var time in Paired(xs, ys))
            context.DrawEllipse(_key, new Pen(_background), At(clip, xs, ys, time), 5, 5);
        if (_playhead >= clip.Start && _playhead <= clip.Start + clip.Duration)
            context.DrawEllipse(_play, null, At(clip, xs, ys, _playhead - clip.Start), 4, 4);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_clip is not { IsAudio: false, IsAdjustmentLayer: false } clip ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var xs = Keys(clip, ClipKeyframeProperty.PositionX);
        var ys = Keys(clip, ClipKeyframeProperty.PositionY);
        var p = e.GetPosition(this);
        if (!Plot.Contains(p)) return;
        double Distance(double t)
        {
            var q = At(clip, xs, ys, t);
            return (q.X - p.X) * (q.X - p.X) + (q.Y - p.Y) * (q.Y - p.Y);
        }
        var paired = Paired(xs, ys).Where(t => Distance(t) <= 100)
            .OrderBy(Distance).ThenBy(t => Math.Abs(t + clip.Start - _playhead)).ToArray();
        if (paired.Length == 0) return;
        _dragTime = paired[0];
        _dragClip = clip;
        SeekRequested?.Invoke(clip.Start + paired[0]);
        EditStarting?.Invoke();
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!IsEnabled || !IsHitTestVisible || _dragTime is not double t || _dragClip is not { } clip || !ReferenceEquals(clip,_clip)) return;
        var p = e.GetPosition(this);
        if (Plot.Width < 1 || Plot.Height < 1) return;
        var x = ClipKeyframeMath.ClampValue(ClipKeyframeProperty.PositionX, (p.X-Plot.Center.X)/Plot.Width*PositionWidth);
        var y = ClipKeyframeMath.ClampValue(ClipKeyframeProperty.PositionY, (p.Y-Plot.Center.Y)/Plot.Height*PositionHeight);
        var kx = clip.Keyframes.FindIndex(k => k.Property == ClipKeyframeProperty.PositionX && Math.Abs(k.Time - t) < 1e-8);
        var ky = clip.Keyframes.FindIndex(k => k.Property == ClipKeyframeProperty.PositionY && Math.Abs(k.Time - t) < 1e-8);
        if (kx < 0 || ky < 0) return;
        var a = clip.Keyframes[kx] with { Value = x };
        var b = clip.Keyframes[ky] with { Value = y };
        if (a == clip.Keyframes[kx] && b == clip.Keyframes[ky]) return;
        clip.Keyframes[kx] = a;
        clip.Keyframes[ky] = b;
        Edited?.Invoke();
        InvalidateVisual();
        e.Handled = true;
    }

    private void End()
    {
        if (_dragTime is null) return;
        _dragTime = null;
        _dragClip = null;
        EditCompleted?.Invoke();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragTime is null) return;
        End();
        e.Pointer.Capture(null);
        e.Handled = true;
    }
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        End();
    }
}
