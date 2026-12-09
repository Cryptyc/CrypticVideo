using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using CrypticVideo.Services;

namespace CrypticVideo.Controls;

internal enum ScopeDisplayMode { All, Histogram, Waveform, Vectorscope, Parade }

/// <summary>
/// Read-only preview scopes. Draws cached bin counts, not source pixels,
/// and never blocks or creates FFmpeg subprocesses itself.
/// </summary>
internal sealed class VideoScopesView : Control
{
    private static readonly IBrush BackgroundBrush = Brush.Parse("#0C1421");
    private static readonly IBrush GridBrush = Brush.Parse("#30445E");
    private static readonly IBrush RedBrush = Brush.Parse("#F07886");
    private static readonly IBrush GreenBrush = Brush.Parse("#82D4A1");
    private static readonly IBrush BlueBrush = Brush.Parse("#7FAEFF");
    private static readonly IBrush LumaBrush = Brush.Parse("#E5EBF5");
    private static readonly IBrush AccentBrush = Brush.Parse("#9AD5E8");
    private static readonly IBrush[] DensityBrushes = Enumerable.Range(0, 10)
        .Select(i => (IBrush)new SolidColorBrush(
            Color.FromArgb((byte)(30 + i * 22), 113, 220, 218))).ToArray();
    private ColorScopeSample? _data;
    private ScopeDisplayMode _mode;
    public bool HdrNits { get; init; }

    public ScopeDisplayMode Mode
    {
        get => _mode;
        set { _mode = value; InvalidateVisual(); }
    }

    public void Update(ColorScopeSample data)
    {
        _data = data;
        InvalidateVisual();
    }

    public void Reset()
    {
        _data = null;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var size = Bounds.Size;
        if (size.Width < 30 || size.Height < 30) return;
        context.FillRectangle(BackgroundBrush, new Rect(size));

        var margin = 8.0;
        if (_mode == ScopeDisplayMode.All)
        {
            var part = (size.Height - margin * 4) / 3;
            DrawHistogram(context, new Rect(margin, margin,
                size.Width - margin * 2, part));
            DrawWaveform(context, new Rect(margin, part + margin * 2,
                size.Width - margin * 2, part));
            DrawVectorscope(context, new Rect(margin,
                2 * part + margin * 3, size.Width - margin * 2, part));
        }
        else
        {
            var plot = new Rect(margin, margin,
                size.Width - margin * 2, size.Height - margin * 2);
            switch (_mode)
            {
                case ScopeDisplayMode.Histogram: DrawHistogram(context, plot); break;
                case ScopeDisplayMode.Waveform: DrawWaveform(context, plot); break;
                case ScopeDisplayMode.Vectorscope: DrawVectorscope(context, plot); break;
                case ScopeDisplayMode.Parade: DrawParade(context, plot); break;
            }
        }
    }

    private static void Grid(DrawingContext context, Rect rect)
    {
        context.DrawRectangle(null, new Pen(GridBrush, 1), rect);
        for (var i = 1; i < 4; i++)
        {
            var y = rect.Top + rect.Height * i / 4;
            context.DrawLine(new Pen(GridBrush, .7),
                new Point(rect.Left, y), new Point(rect.Right, y));
        }
    }

    private void DrawHistogram(DrawingContext context, Rect rect)
    {
        Grid(context, rect);
        if (_data is null) return;
        var maximum = Math.Max(1, new[] { _data.Red.Max(), _data.Green.Max(),
            _data.Blue.Max(), _data.Luma.Max() }.Max());
        foreach (var (values, brush, thickness) in new[]
        {
            (_data.Red, RedBrush, 1.1),
            (_data.Green, GreenBrush, 1.1),
            (_data.Blue, BlueBrush, 1.1),
            (_data.Luma, LumaBrush, .7)
        })
        {
            var pen = new Pen(brush, thickness);
            for (var bin = 1; bin < 256; bin++)
            {
                var x1 = rect.Left + rect.Width * (bin - 1) / 255;
                var x2 = rect.Left + rect.Width * bin / 255;
                var y1 = rect.Bottom - rect.Height *
                    Math.Sqrt(values[bin - 1] / (double)maximum);
                var y2 = rect.Bottom - rect.Height *
                    Math.Sqrt(values[bin] / (double)maximum);
                context.DrawLine(pen, new Point(x1, y1), new Point(x2, y2));
            }
        }
    }

    private void DrawWaveform(DrawingContext context, Rect rect)
    {
        if (!HdrNits)
        {
            Grid(context, rect);
            if (_data is not null) PlotDensity(context, rect, _data.Waveform);
            return;
        }
        // The GPU waveform stores PQ-spaced luminance, derived from
        // linear Rec.2020 RGB. Mark the actual absolute nit positions.
        if (rect.Width < 65 || rect.Height < 20) return;
        var plot = new Rect(rect.X + 52, rect.Y, rect.Width - 52, rect.Height);
        if (_data is not null) PlotDensity(context, plot, _data.Waveform);
        foreach (var nits in new[] { 0, 1, 10, 100, 203, 400, 1000, 4000, 10000 })
        {
            var y = plot.Bottom - plot.Height * HdrScopeMath.NitsToPq(nits);
            context.DrawLine(new Pen(GridBrush, .7), new Point(plot.Left, y), new Point(plot.Right, y));
            context.DrawText(new FormattedText(nits.ToString(),
                System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface("Inter"), 9, LumaBrush), new Point(rect.Left, Math.Clamp(y - 5, rect.Top, rect.Bottom - 10)));
        }
    }

    private void DrawVectorscope(DrawingContext context, Rect rect)
    {
        var size = Math.Min(rect.Width, rect.Height);
        rect = new Rect(rect.Left + (rect.Width - size) / 2,
            rect.Top + (rect.Height - size) / 2, size, size);
        context.DrawEllipse(null, new Pen(GridBrush, 1),
            rect.Center, size / 2, size / 2);
        context.DrawEllipse(null, new Pen(GridBrush, 1),
            rect.Center, size * .25, size * .25);
        context.DrawLine(new Pen(GridBrush, 1),
            new Point(rect.Left, rect.Center.Y), new Point(rect.Right, rect.Center.Y));
        context.DrawLine(new Pen(GridBrush, 1),
            new Point(rect.Center.X, rect.Top), new Point(rect.Center.X, rect.Bottom));
        if (_data is null) return;
        PlotDensity(context, rect, _data.Vectorscope);
        context.DrawEllipse(AccentBrush, null, rect.Center, 2, 2);
    }

    private void DrawParade(DrawingContext context, Rect rect)
    {
        if (_data is null) { Grid(context, rect); return; }
        var channels = new[] { _data.ParadeRed, _data.ParadeGreen, _data.ParadeBlue };
        var colors = new[] { Color.FromRgb(240,120,134), Color.FromRgb(130,212,161),
            Color.FromRgb(127,174,255) };
        var maximum = Math.Max(1, channels.Where(x => x is not null)
            .Select(x => x!.Max()).DefaultIfEmpty(1).Max());
        for (var i = 0; i < 3; i++)
        {
            var panel = new Rect(rect.Left + rect.Width * i / 3, rect.Top,
                rect.Width / 3, rect.Height);
            Grid(context, panel);
            if (channels[i] is not { } values) continue;
            var color = colors[i];
            var brushes = Enumerable.Range(0, 10).Select(j => (IBrush)new SolidColorBrush(
                Color.FromArgb((byte)(30 + j * 22), color.R, color.G, color.B))).ToArray();
            PlotDensity(context, panel, values, brushes, maximum);
        }
    }

    private static void PlotDensity(DrawingContext context, Rect rect, int[] data,
        IBrush[]? brushes = null, int? sharedMaximum = null)
    {
        var bins = ColorScopeAnalyzer.ScopeBins;
        var max = sharedMaximum ?? Math.Max(1, data.Max());
        var cellWidth = rect.Width / bins;
        var cellHeight = rect.Height / bins;
        for (var y = 0; y < bins; y++)
        for (var x = 0; x < bins; x++)
        {
            var density = data[y * bins + x];
            if (density == 0) continue;
            var fraction = Math.Sqrt(density / (double)max);
            var bucket = Math.Clamp((int)(fraction * 9), 0, 9);
            context.FillRectangle((brushes ?? DensityBrushes)[bucket],
                new Rect(rect.Left + x * cellWidth,
                    rect.Top + y * cellHeight,
                    cellWidth + .3, cellHeight + .3));
        }
    }
}
