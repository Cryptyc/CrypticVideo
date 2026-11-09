using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using CrypticVideo.Models;

namespace CrypticVideo.Controls;

/// <summary>Drag speed anchors, double-click to add, click to seek. Both
/// the graph and renderer evaluate the same exact ClipTimeRemap curve.</summary>
internal sealed class SpeedRampCurveEditor : Control
{
    private readonly IBrush _background = Brush.Parse("#101B2A");
    private readonly IBrush _grid = Brush.Parse("#46607B");
    private readonly IBrush _curve = Brush.Parse("#79C7F8");
    private readonly IBrush _point = Brush.Parse("#F3CF83");
    private readonly IBrush _time = Brush.Parse("#FA8B7D");
    private SpeedRampPoint? _drag;
    private bool _changed;

    public TimelineClip? EditedClip { get; set; }
    public int FrameRate { get; set; } = 30;
    public double PlayheadTime { get; set; }
    public double SourceDurationSeconds { get; set; } = double.PositiveInfinity;
    public event Action? EditStarting;
    public event Action? Edited;
    public event Action? EditCompleted;
    public event Action<double>? SeekRequested;

    public SpeedRampCurveEditor()
    {
        Height = 190;
        MinHeight = 190;
        Focusable = true;
        ClipToBounds = true;
    }

    private Rect Graph => new(43, 10, Math.Max(16, Bounds.Width - 55),
        Math.Max(16, Bounds.Height - 44));

    private Point Where(double time, double speed)
    {
        var x = Graph.X + time /
            Math.Max(1e-6, EditedClip?.Duration ?? 1) * Graph.Width;
        var y = Graph.Bottom - (speed - ClipTimeRemap.MinimumSpeed) /
            (ClipTimeRemap.MaximumSpeed - ClipTimeRemap.MinimumSpeed) * Graph.Height;
        return new Point(x, y);
    }

    private double AtX(double x) =>
        Math.Clamp((x - Graph.X) / Graph.Width, 0, 1) *
        (EditedClip?.Duration ?? 1);
    private double AtY(double y) =>
        Math.Clamp(ClipTimeRemap.MinimumSpeed +
            (Graph.Bottom - y) / Graph.Height *
            (ClipTimeRemap.MaximumSpeed - ClipTimeRemap.MinimumSpeed),
            ClipTimeRemap.MinimumSpeed, ClipTimeRemap.MaximumSpeed);

    private static void Text(DrawingContext ctx, string value,
        double x, double y, IBrush color)
    {
        ctx.DrawText(new FormattedText(value, CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, new Typeface("Inter"), 10, color),
            new Point(x, y));
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.DrawRectangle(_background, new Pen(_grid), Graph, 4, 4);
        for (var i = 0; i <= 4; i++)
        {
            var y = Graph.Bottom - Graph.Height * i / 4;
            context.DrawLine(new Pen(_grid, .6),
                new Point(Graph.X, y), new Point(Graph.Right, y));
            var speed = ClipTimeRemap.MinimumSpeed +
                i * (ClipTimeRemap.MaximumSpeed -
                    ClipTimeRemap.MinimumSpeed) / 4;
            Text(context, speed.ToString("0.#", CultureInfo.CurrentCulture) + "×",
                2, y - 6, _grid);
        }
        var clip = EditedClip;
        if (clip is null || clip.Duration < .001)
        {
            Text(context, "Select a video or audio clip",
                Graph.X + 12, Graph.Y + 16, _grid);
            return;
        }
        var remap = clip.TimeRemap;
        var samples = Math.Clamp((int)Graph.Width, 60, 300);
        var pen = new Pen(_curve, 2.4);
        var previous = Where(0, remap.SpeedAt(0));
        for (var i = 1; i <= samples; i++)
        {
            var t = clip.Duration * i / samples;
            var next = Where(t, remap.SpeedAt(t));
            context.DrawLine(pen, previous, next);
            previous = next;
        }
        foreach (var key in remap.SpeedPoints)
        {
            var local = key.Time - remap.CurveOffsetSeconds;
            if (local < -.0001 || local > clip.Duration + .0001) continue;
            var point = Where(local, key.Speed);
            context.DrawEllipse(_point, new Pen(_background, 1.5),
                point, 5.5, 5.5);
        }
        for (var i = 0; i <= 4; i++)
        {
            var t = clip.Duration * i / 4;
            Text(context, t.ToString("0.##", CultureInfo.CurrentCulture) + "s",
                Math.Min(Where(t, 1).X, Graph.Right - 38),
                Graph.Bottom + 4, _grid);
        }
        var localPlayhead = PlayheadTime - clip.Start;
        if (localPlayhead >= 0 && localPlayhead <= clip.Duration)
        {
            var x = Where(localPlayhead, 1).X;
            context.DrawLine(new Pen(_time, 1.5),
                new Point(x, Graph.Top), new Point(x, Graph.Bottom));
        }
        Text(context, "Double-click to add point • Drag to ramp • Click to seek",
            Graph.Left, Bounds.Height - 13, _grid);
    }

    private SpeedRampPoint? Hit(Point p)
    {
        var clip = EditedClip;
        if (clip is null) return null;
        return clip.TimeRemap.SpeedPoints.FirstOrDefault(key =>
        {
            var local = key.Time - clip.TimeRemap.CurveOffsetSeconds;
            if (local < 0 || local > clip.Duration) return false;
            var position = Where(local, key.Speed);
            return Math.Pow(position.X - p.X, 2) +
                Math.Pow(position.Y - p.Y, 2) < 130;
        });
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsEnabled || EditedClip is not { } clip ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        var p = e.GetPosition(this);
        if (!Graph.Contains(p)) return;
        Focus();
        var hit = Hit(p);
        if (hit is not null)
        {
            _drag = hit;
            _changed = false;
            EditStarting?.Invoke();
            e.Pointer.Capture(this);
            e.Handled = true;
            SeekRequested?.Invoke(clip.Start + Math.Max(0,
                hit.Time - clip.TimeRemap.CurveOffsetSeconds));
            return;
        }
        var local = Math.Round(AtX(p.X) * FrameRate) / FrameRate;
        if (e.ClickCount >= 2)
        {
            EditStarting?.Invoke();
            var updated = clip.TimeRemap.SetPoint(
                clip.TimeRemap.CurveOffsetSeconds + local, AtY(p.Y));
            if (updated != clip.TimeRemap)
            {
                clip.TimeRemap = updated;
                Edited?.Invoke();
            }
            EditCompleted?.Invoke();
        }
        SeekRequested?.Invoke(clip.Start + local);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_drag is null || EditedClip is not { } clip) return;
        var remap = clip.TimeRemap;
        var keys = remap.SpeedPoints.ToArray();
        var original = keys.FirstOrDefault(key =>
            Math.Abs(key.Time - _drag.Time) < .0005);
        if (original is null) return;
        var previous = keys.LastOrDefault(p => p.Time < original.Time - .0005);
        var next = keys.FirstOrDefault(p => p.Time > original.Time + .0005);
        var frame = 1.0 / Math.Max(1, FrameRate);
        var lower = original.Time < frame ? 0 :
            Math.Max(remap.CurveOffsetSeconds,
                (previous?.Time ?? 0) + frame);
        var upper = Math.Min(remap.CurveOffsetSeconds + clip.Duration,
            (next?.Time ?? 86400) - frame);
        var absolute = original.Time < frame ? 0 :
            Math.Round(Math.Clamp(remap.CurveOffsetSeconds + AtX(e.GetPosition(this).X),
                lower, Math.Max(lower, upper)) * FrameRate) / FrameRate;
        var speed = Math.Round(AtY(e.GetPosition(this).Y), 3);
        var changed = keys.Select(point =>
            ReferenceEquals(point, original) || point == original
                ? new SpeedRampPoint(absolute, speed) : point)
            .OrderBy(point => point.Time).ToArray();
        var updated = remap with { Enabled = true, Points = changed };
        if (!ClipTimeRemap.IsValid(updated)) return;
        var span = updated.SourceRange(clip.SourceIn, clip.Duration);
        if (span.Minimum < -.001 ||
            span.Maximum > SourceDurationSeconds + .03) return;
        clip.TimeRemap = updated;
        _drag = changed.First(p => Math.Abs(p.Time - absolute) < .0001);
        _changed = true;
        Edited?.Invoke();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag is null) return;
        _drag = null;
        e.Pointer.Capture(null);
        EditCompleted?.Invoke();
        InvalidateVisual();
        e.Handled = true;
    }
}
