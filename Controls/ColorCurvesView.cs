using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using CrypticVideo.Models;

namespace CrypticVideo.Controls;

/// <summary>
/// Interactive 3-point master/R/G/B correction graph. Fixed X anchors
/// and bounded Y offsets make saved curves predictable and monotonic.
/// Uses the same sample points passed to FFmpeg's RGB curves filter.
/// </summary>
internal sealed class ColorCurvesView : Control
{
    private static readonly IBrush Grid = Brush.Parse("#344661");
    private static readonly IBrush Neutral = Brush.Parse("#62718A");
    private static readonly IBrush PlotBackground = Brush.Parse("#0F1929");
    private static readonly IPen PointBorder = new Pen(Brush.Parse("#111827"), 1);
    private static readonly IBrush[] ChannelBrushes =
    {
        Brush.Parse("#F0F4FF"), Brush.Parse("#F28B90"),
        Brush.Parse("#85DCA9"), Brush.Parse("#8DACFF")
    };
    private RgbCurves _curves = new();
    private int _channel;
    private int _dragPoint = -1;

    public event Action<RgbCurves>? Changed;
    public int Channel
    {
        get => _channel;
        set { _channel = Math.Clamp(value, 0, 3); InvalidateVisual(); }
    }
    public RgbCurves Curves
    {
        get => _curves;
        set { _curves = value ?? new(); InvalidateVisual(); }
    }

    public ColorCurvesView()
    {
        Height = 185;
        MinWidth = 210;
    }

    private Rect Plot => new Rect(15, 11, Math.Max(1, Bounds.Width - 30),
        Math.Max(1, Bounds.Height - 24));

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var r = Plot;
        context.DrawRectangle(PlotBackground, new Pen(Grid, 1), r);
        for (var i = 1; i < 4; i++)
        {
            var x = r.Left + r.Width * i / 4;
            var y = r.Top + r.Height * i / 4;
            context.DrawLine(new Pen(Grid, .8),
                new Point(x, r.Top), new Point(x, r.Bottom));
            context.DrawLine(new Pen(Grid, .8),
                new Point(r.Left, y), new Point(r.Right, y));
        }
        context.DrawLine(new Pen(Neutral, 1),
            new Point(r.Left, r.Bottom), new Point(r.Right, r.Top));

        var pen = new Pen(ChannelBrushes[_channel], 2.5);
        Point PointAt(int index)
        {
            var x = index / 4.0;
            var offset = index is > 0 and < 4 ?
                _curves.Get(_channel, index - 1) : 0;
            return new Point(r.Left + x * r.Width,
                r.Bottom - (x + offset) * r.Height);
        }
        var last = PointAt(0);
        for (var i = 1; i <= 4; i++)
        {
            var point = PointAt(i);
            context.DrawLine(pen, last, point);
            if (i < 4)
                context.DrawEllipse(ChannelBrushes[_channel],
                    PointBorder, point, 4.5, 4.5);
            last = point;
        }
    }

    private void UpdateFromPointer(Point p)
    {
        if (_dragPoint is < 0 or > 2) return;
        var r = Plot;
        var x = (_dragPoint + 1) / 4.0;
        var y = Math.Clamp((r.Bottom - p.Y) / r.Height, 0, 1);
        var updated = _curves.With(_channel, _dragPoint,
            Math.Clamp(y - x, -.12, .12));
        if (updated == _curves) return;
        _curves = updated;
        InvalidateVisual();
        Changed?.Invoke(updated);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var r = Plot;
        var p = e.GetPosition(this);
        var nearest = Enumerable.Range(0, 3)
            .Select(i => (Index: i, Delta: Math.Abs(p.X -
                (r.Left + r.Width * (i + 1) / 4.0))))
            .MinBy(item => item.Delta);
        if (nearest.Delta > 18) return;
        _dragPoint = nearest.Index;
        e.Pointer.Capture(this);
        UpdateFromPointer(p);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragPoint >= 0 && e.Pointer.Captured == this)
            UpdateFromPointer(e.GetPosition(this));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _dragPoint = -1;
        if (e.Pointer.Captured == this) e.Pointer.Capture(null);
    }
}
