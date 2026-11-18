using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace CrypticVideo.Controls;

/// <summary>Transparent hit surface temporarily enabled for screen-colour
/// sampling. It does not alter or retain the displayed source bitmap.</summary>
public sealed class KeyColorPickerOverlay : Control
{
    private bool _active;
    public event Action<double, double>? Picked;
    public bool Active
    {
        get => _active;
        set { _active = value; IsHitTestVisible = value; }
    }

    public KeyColorPickerOverlay() { IsHitTestVisible = false; }
    /// <summary>Width/height of the active sequence canvas.</summary>
    public double CanvasAspect { get; set; } = ViewerCanvas.FrameAspect;

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Active)
            context.DrawRectangle(Brushes.Transparent, null,
                new Rect(0, 0, Bounds.Width, Bounds.Height));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!Active ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var point = e.GetPosition(this);
        var area = ViewerCanvas.Area(Bounds.Size, CanvasAspect);
        var (left, top, width, height) = (area.X, area.Y, area.Width, area.Height);
        if (width < 1 || height < 1) return;
        if (point.X < left || point.X > left + width ||
            point.Y < top || point.Y > top + height) return;
        Active = false;
        Picked?.Invoke(
            Math.Clamp((point.X - left) / width, 0, 1),
            Math.Clamp((point.Y - top) / height, 0, 1));
        e.Handled = true;
    }
}
