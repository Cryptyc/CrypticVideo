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
        var width = Math.Min(Bounds.Width, Bounds.Height * 16.0 / 9);
        var height = width * 9.0 / 16;
        if (width < 1 || height < 1) return;
        var left = (Bounds.Width - width) / 2;
        var top = (Bounds.Height - height) / 2;
        if (point.X < left || point.X > left + width ||
            point.Y < top || point.Y > top + height) return;
        Active = false;
        Picked?.Invoke(
            Math.Clamp((point.X - left) / width, 0, 1),
            Math.Clamp((point.Y - top) / height, 0, 1));
        e.Handled = true;
    }
}
