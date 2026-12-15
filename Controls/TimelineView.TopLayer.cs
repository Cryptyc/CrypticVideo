using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace CrypticVideo.Controls;

/// <summary>
/// The playhead, and what must stay drawn above it (gesture feedback and the
/// corner header), live on their own layer. Moving the playhead during
/// playback or a scrub then repaints that thin layer instead of every clip,
/// filmstrip and waveform.
/// </summary>
public partial class TimelineView
{
    private readonly TopLayer _topLayer;

    /// <summary>
    /// Redraw the timeline and its top layer. This hides
    /// <see cref="Visual.InvalidateVisual"/> so every redraw request, from the
    /// timeline itself or from the editor, keeps the layer in step.
    /// </summary>
    public new void InvalidateVisual()
    {
        SyncTrackLayers();
        base.InvalidateVisual();
        foreach (var layer in _trackLayers)
            if (layer.IsVisible) layer.InvalidateVisual();
        _overlayLayer.InvalidateVisual();
        _topLayer.InvalidateVisual();
    }

    /// <summary>The playhead moved and nothing else changed: repaint only the layer it is drawn on.</summary>
    public void ShowPlayhead() => _topLayer.InvalidateVisual();

    internal void InvalidateRuler() => base.InvalidateVisual();

    internal void InvalidateOverlay()
    {
        _overlayLayer.InvalidateVisual();
        _topLayer.InvalidateVisual();
    }

    private readonly IPen _playheadPen = new Pen(Brush.Parse("#FA6D75"), 2);
    private readonly IBrush _tooltipBackdrop = Brush.Parse("#ED0F1725");

    private void RenderTopLayer(DrawingContext context)
    {
        if (Project is null) return;
        var px = XAt(Project.PlayheadSeconds);
        if (px >= HeaderWidth && px <= Bounds.Width)
        {
            context.DrawLine(_playheadPen, new Point(px, 3), new Point(px, Bounds.Height));
            context.FillRectangle(_playhead, new Rect(px - 5, 0, 10, 10));
        }
        DrawPrecisionFeedback(context);
        DrawSnapKind(context);
        DrawPrecisionReadout(context);
        // During a trim show frame-aligned source and sequence edge times
        // in a high-contrast tooltip, even when a narrow clip hides its label.
        if (_activeClip is { } trimClip &&
            _gesture is Gesture.TrimStart or Gesture.TrimEnd)
        {
            var edge = _gesture == Gesture.TrimStart
                ? trimClip.Start : trimClip.Start + trimClip.Duration;
            var text = _gesture == Gesture.TrimStart ? "TRIM IN" : "TRIM OUT";
            var x = Math.Clamp(XAt(edge) + 10,
                HeaderWidth + 6, Math.Max(HeaderWidth + 6, Bounds.Width - 280));
            var y = Math.Clamp(RulerHeight + trimClip.TrackIndex * TrackHeight - 31,
                RulerHeight + 3, Math.Max(RulerHeight + 3, Bounds.Height - 53));
            context.FillRectangle(_tooltipBackdrop, new Rect(x, y, 268, 45));
            context.DrawRectangle(null, new Pen(_blueTop, 1),
                new Rect(x, y, 268, 45));
            Label(context, $"{text}  {edge:0.000}s  •  {trimClip.Duration:0.000}s",
                x + 8, y + 4, 12, Brushes.White);
            var sourceEdge = _gesture == Gesture.TrimStart
                ? trimClip.SourceIn : trimClip.SourceAt(trimClip.Duration);
            Label(context, $"SOURCE {sourceEdge:0.000}s  ·  {Project.FrameRate:0.###} fps",
                x + 8, y + 24, 10, _fadeHandleBrush);
        }
        context.FillRectangle(_header, new Rect(0, 0, HeaderWidth - 1, RulerHeight));
        Label(context, "TRACKS", 14, 9, 11, _muted);
        context.DrawLine(_borderPen, new Point(HeaderWidth - 1, 0), new Point(HeaderWidth - 1, Bounds.Height));
    }

    /// <summary>A keyframe marker. Its corners keep the three-decimal precision of the path text it replaces.</summary>
    private static Geometry KeyframeDiamond(double x, double y)
    {
        static double R(double value) => Math.Round(value, 3, MidpointRounding.AwayFromZero);
        var diamond = new StreamGeometry();
        using (var path = diamond.Open())
        {
            path.BeginFigure(new Point(R(x), R(y - 5)), isFilled: true);
            path.LineTo(new Point(R(x + 5), R(y)));
            path.LineTo(new Point(R(x), R(y + 5)));
            path.LineTo(new Point(R(x - 5), R(y)));
            path.EndFigure(isClosed: true);
        }
        return diamond;
    }

    /// <summary>Covers the timeline at the same size; draws <see cref="RenderTopLayer"/>.</summary>
    private sealed class TopLayer : Control
    {
        private readonly TimelineView _owner;

        public TopLayer(TimelineView owner)
        {
            _owner = owner;
            IsHitTestVisible = false;
        }

        public override void Render(DrawingContext context) => _owner.RenderTopLayer(context);
    }
}
