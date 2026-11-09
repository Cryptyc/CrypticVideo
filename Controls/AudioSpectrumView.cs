using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace CrypticVideo.Controls;

/// <summary>24 log-spaced frequency bands from the audible stereo PCM tap.</summary>
internal sealed class AudioSpectrumView : Control
{
    private static readonly IBrush BackgroundBrush = Brush.Parse("#121B2B");
    private static readonly IBrush Grid = Brush.Parse("#344A67");
    private static readonly IBrush[] Palette = Enumerable.Range(0, 24)
        .Select(i => (IBrush)new SolidColorBrush(
            Color.FromRgb((byte)(89 + i * 5), (byte)(165 + i * 2),
                (byte)(228 - i * 3)))).ToArray();
    private double[] _bands = new double[24];

    public AudioSpectrumView() { Height = 120; MinWidth = 185; }
    public void Update(double[] bands)
    {
        if (bands.Length != 24) return;
        _bands = (double[])bands.Clone();
        InvalidateVisual();
    }
    public void Reset()
    {
        _bands = new double[24];
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var r = new Rect(6, 6, Math.Max(1, Bounds.Width - 12),
            Math.Max(1, Bounds.Height - 12));
        context.DrawRectangle(BackgroundBrush, new Pen(Grid, 1), r);
        for (var i = 1; i <= 3; i++)
        {
            var y = r.Top + r.Height * i / 4;
            context.DrawLine(new Pen(Grid, .65),
                new Point(r.Left, y), new Point(r.Right, y));
        }
        var pitch = r.Width / _bands.Length;
        for (var i = 0; i < _bands.Length; i++)
        {
            var height = Math.Clamp(_bands[i], 0, 1) * r.Height;
            context.FillRectangle(Palette[i],
                new Rect(r.Left + pitch * i + .5, r.Bottom - height,
                    Math.Max(.5, pitch - 2), height));
        }
    }
}
