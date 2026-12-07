using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using CrypticVideo.Services;

namespace CrypticVideo.Controls;

/// <summary>
/// Non-interactive, monitor-only geometry drawn by Avalonia above software
/// and native GPU surfaces. Never enters a RenderSequence, snapshot, export,
/// keyframe graph or source file. Canvas aspect follows current sequence.
/// </summary>
internal sealed class ProfessionalViewerOverlay : Control
{
    private static readonly IBrush ActionBrush = Brush.Parse("#B9E7FC");
    private static readonly IBrush TitleBrush = Brush.Parse("#F4C986");
    private static readonly IBrush GuideBrush = Brush.Parse("#B3DFEE");
    private static readonly IBrush MatteBrush = Brush.Parse("#A8000000");
    private ViewerGuideMode _guide;
    private double _aspect = ViewerCanvas.FrameAspect;

    internal ViewerGuideMode Guide
    {
        get => _guide;
        set { if (_guide == value) return; _guide = value; InvalidateVisual(); }
    }

    internal double CanvasAspect
    {
        get => _aspect;
        set
        {
            var aspect = double.IsFinite(value) && value > 0
                ? value : ViewerCanvas.FrameAspect;
            if (_aspect == aspect) return;
            _aspect = aspect;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_guide == ViewerGuideMode.Off) return;
        var area = ViewerCanvas.Area(Bounds.Size, _aspect);
        if (area.Width <= 1 || area.Height <= 1) return;

        void Line(double x1, double y1, double x2, double y2,
            IBrush brush, double thickness = 1) =>
            context.DrawLine(new Pen(brush, thickness),
                new Point(x1, y1), new Point(x2, y2));

        Rect Inset(double fraction) => new(
            area.X + area.Width * (1 - fraction) / 2,
            area.Y + area.Height * (1 - fraction) / 2,
            area.Width * fraction, area.Height * fraction);

        switch (_guide)
        {
            case ViewerGuideMode.ActionTitleSafe:
                context.DrawRectangle(null, new Pen(ActionBrush, 1), Inset(.90));
                context.DrawRectangle(null, new Pen(TitleBrush, 1.2), Inset(.80));
                break;
            case ViewerGuideMode.Thirds:
                for (var i = 1; i < 3; i++)
                {
                    Line(area.X + area.Width * i / 3, area.Y,
                        area.X + area.Width * i / 3, area.Bottom, GuideBrush);
                    Line(area.X, area.Y + area.Height * i / 3,
                        area.Right, area.Y + area.Height * i / 3, GuideBrush);
                }
                break;
            case ViewerGuideMode.Centre:
                Line(area.Center.X, area.Y, area.Center.X,
                    area.Bottom, GuideBrush);
                Line(area.X, area.Center.Y, area.Right,
                    area.Center.Y, GuideBrush);
                context.DrawEllipse(null, new Pen(TitleBrush, 1.2),
                    area.Center, 8, 8);
                break;
            case ViewerGuideMode.Cinema239:
                // Letterbox only the monitoring surface. It cannot
                // modify sequence geometry, titles or final exports.
                const double cinemaAspect = 2.39;
                if (_aspect < cinemaAspect)
                {
                    var targetHeight = area.Width / cinemaAspect;
                    var bar = Math.Max(0, (area.Height - targetHeight) / 2);
                    context.FillRectangle(MatteBrush, new Rect(
                        area.X, area.Y, area.Width, bar));
                    context.FillRectangle(MatteBrush, new Rect(
                        area.X, area.Bottom - bar, area.Width, bar));
                    Line(area.X, area.Y + bar, area.Right,
                        area.Y + bar, TitleBrush);
                    Line(area.X, area.Bottom - bar, area.Right,
                        area.Bottom - bar, TitleBrush);
                }
                else
                {
                    var targetWidth = area.Height * cinemaAspect;
                    var bar = Math.Max(0, (area.Width - targetWidth) / 2);
                    context.FillRectangle(MatteBrush, new Rect(
                        area.X, area.Y, bar, area.Height));
                    context.FillRectangle(MatteBrush, new Rect(
                        area.Right - bar, area.Y, bar, area.Height));
                    Line(area.X + bar, area.Y, area.X + bar, area.Bottom, TitleBrush);
                    Line(area.Right - bar, area.Y, area.Right - bar, area.Bottom, TitleBrush);
                }
                break;
        }
    }
}
