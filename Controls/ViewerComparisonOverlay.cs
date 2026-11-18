using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace CrypticVideo.Controls;

internal enum ViewerComparisonMode { After, Before, Split }

/// <summary>
/// Draws a frozen composited A frame over the current B preview. The overlay
/// is never part of the FFmpeg graph, export, project or frame cache.
/// </summary>
internal sealed class ViewerComparisonOverlay : Control, IDisposable
{
    private WriteableBitmap? _before;
    private ViewerComparisonMode _mode;
    private double _split = .5;

    public bool HasSnapshot => _before is not null;
    public ViewerComparisonMode Mode
    {
        get => _mode;
        set { _mode = value; InvalidateVisual(); }
    }
    public double Split
    {
        get => _split;
        set { _split = Math.Clamp(value, 0, 1); InvalidateVisual(); }
    }

    public void Capture(byte[] bgra, int width, int height)
    {
        if (bgra.Length != width * height * 4)
            throw new ArgumentException("Expected a complete BGRA preview frame.", nameof(bgra));
        var image = new WriteableBitmap(new PixelSize(width, height),
            new Vector(96, 96), PixelFormats.Bgra8888, AlphaFormat.Opaque);
        using (var framebuffer = image.Lock())
        {
            var rowLength = width * 4;
            if (framebuffer.RowBytes == rowLength)
                Marshal.Copy(bgra, 0, framebuffer.Address, bgra.Length);
            else
                for (var row = 0; row < height; row++)
                    Marshal.Copy(bgra, row * rowLength,
                        IntPtr.Add(framebuffer.Address, row * framebuffer.RowBytes),
                        rowLength);
        }
        var previous = _before;
        _before = image;
        previous?.Dispose();
        InvalidateVisual();
    }

    public void Clear()
    {
        _before?.Dispose();
        _before = null;
        _mode = ViewerComparisonMode.After;
        InvalidateVisual();
    }

    public void Dispose() => Clear();

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_before is not { } before ||
            _mode == ViewerComparisonMode.After) return;
        var area = ViewerCanvas.Area(Bounds.Size, ViewerCanvas.FrameAspect);
        if (area.Width <= 0 || area.Height <= 0) return;

        var share = _mode == ViewerComparisonMode.Before ? 1 : _split;
        if (share <= 0) return;
        context.DrawImage(before,
            new Rect(0, 0, before.PixelSize.Width * share, before.PixelSize.Height),
            new Rect(area.X, area.Y, area.Width * share, area.Height));
        if (_mode == ViewerComparisonMode.Split)
        {
            var x = area.X + area.Width * share;
            var divider = new Pen(Brush.Parse("#FFE9F4FF"), 2);
            context.DrawLine(divider, new Point(x, area.Y),
                new Point(x, area.Bottom));
        }
    }
}
