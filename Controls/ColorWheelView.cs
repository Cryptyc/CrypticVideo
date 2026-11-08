using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace CrypticVideo.Controls;

/// <summary>
/// An actual draggable two-axis colour-balance puck. The separate slider
/// controls luma level. Values are normalized for independent lift, gamma,
/// and gain wheels, and only the selected clip is ever edited.
/// </summary>
internal sealed class ColorWheelView : Control
{
    private static readonly IBrush Interior = Brush.Parse("#202B3C");
    private static readonly IBrush Crosshair = Brush.Parse("#6F86A5");
    private static readonly IBrush Puck = Brush.Parse("#F4F8FF");
    private static readonly IPen PuckBorder = new Pen(Brush.Parse("#141C2A"), 2);
    private static readonly IPen[] HuePens = Enumerable.Range(0, 96)
        .Select(i => (IPen)new Pen(new SolidColorBrush(Hue(i / 96.0)), 3))
        .ToArray();
    private double _x, _y;

    public double XValue => _x;
    public double YValue => _y;
    public event Action<double, double>? Changed;

    public ColorWheelView()
    {
        Width = 132;
        Height = 132;
    }

    public void SetValue(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y)) return;
        _x = Math.Clamp(x, -1, 1);
        _y = Math.Clamp(y, -1, 1);
        InvalidateVisual();
    }

    private (Point Center, double Radius) Geometry()
    {
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        return (center, Math.Max(3, Math.Min(Bounds.Width, Bounds.Height) / 2 - 9));
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var (center, radius) = Geometry();
        context.DrawEllipse(Interior, new Pen(Crosshair, 1),
            center, radius, radius);
        // Hue ring as compact radial strokes, avoiding bitmap allocations.
        for (var i = 0; i < 96; i++)
        {
            var angle = i * Math.PI * 2 / 96;
            var pen = HuePens[i];
            var sine = Math.Sin(angle);
            var cosine = Math.Cos(angle);
            context.DrawLine(pen,
                new Point(center.X + cosine * (radius - 2),
                    center.Y + sine * (radius - 2)),
                new Point(center.X + cosine * radius,
                    center.Y + sine * radius));
        }
        context.DrawLine(new Pen(Crosshair, 1),
            new Point(center.X - radius * .7, center.Y),
            new Point(center.X + radius * .7, center.Y));
        context.DrawLine(new Pen(Crosshair, 1),
            new Point(center.X, center.Y - radius * .7),
            new Point(center.X, center.Y + radius * .7));
        var dot = new Point(center.X + _x * radius * .84,
            center.Y - _y * radius * .84);
        context.DrawLine(new Pen(Puck, 1), center, dot);
        context.DrawEllipse(Puck, PuckBorder, dot, 5, 5);
    }

    private static Color Hue(double hue)
    {
        var h = hue * 6;
        var c = 1.0;
        var x = 1 - Math.Abs(h % 2 - 1);
        var (r, g, b) = (int)h switch
        {
            0 => (c, x, 0.0), 1 => (x, c, 0.0),
            2 => (0.0, c, x), 3 => (0.0, x, c),
            4 => (x, 0.0, c), _ => (c, 0.0, x)
        };
        return Color.FromRgb((byte)(r * 255), (byte)(g * 255), (byte)(b * 255));
    }

    private void Update(Point position)
    {
        var (center, radius) = Geometry();
        var dx = (position.X - center.X) / (radius * .84);
        var dy = (center.Y - position.Y) / (radius * .84);
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length > 1) { dx /= length; dy /= length; }
        dx = Math.Clamp(dx, -1, 1);
        dy = Math.Clamp(dy, -1, 1);
        if (Math.Abs(dx - _x) + Math.Abs(dy - _y) < 1e-4) return;
        _x = dx;
        _y = dy;
        InvalidateVisual();
        Changed?.Invoke(dx, dy);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Pointer.Capture(this);
        Update(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.Pointer.Captured == this) Update(e.GetPosition(this));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.Pointer.Captured == this) e.Pointer.Capture(null);
    }
}
