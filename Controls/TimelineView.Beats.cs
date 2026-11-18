using Avalonia;
using Avalonia.Media;
using CrypticVideo.Models;

namespace CrypticVideo.Controls;

/// <summary>
/// Source-anchored beat/downbeat and tempo annotations. Kept distinct from
/// manually editable timeline markers so thousands of musical pulses do not
/// consume the marker limit or become accidentally draggable.
/// </summary>
public partial class TimelineView
{
    private readonly IBrush _beatPulseBrush = Brush.Parse("#6BA8B7");
    private readonly IBrush _beatDownBrush = Brush.Parse("#F4BB64");
    private readonly IBrush _beatRegionBrush = Brush.Parse("#EAD7A3");

    private void DrawBeatGrid(DrawingContext context, double viewLeft, double viewRight)
    {
        if (Project is null || MusicBeatGridTools.Active(Project) is null) return;
        var downbeatPen = new Pen(_beatDownBrush, 1.0);
        var beatPen = new Pen(_beatPulseBrush, .55);
        using (context.PushClip(new Rect(HeaderWidth, 0,
            Math.Max(0, Bounds.Width - HeaderWidth),
            Math.Max(RulerHeight, Bounds.Height))))
        {
            foreach (var (time, beat) in MusicBeatGridTools.Beats(Project))
            {
                var x = XAt(time);
                if (x < viewLeft - 3 || x > viewRight + 3) continue;
                var pen = beat.Downbeat ? downbeatPen : beatPen;
                context.DrawLine(pen, new Point(x, RulerHeight),
                    new Point(x, RulerHeight + TrackHeight * TrackCount));
                context.DrawLine(pen, new Point(x,
                    beat.Downbeat ? RulerHeight - 12 : RulerHeight - 6),
                    new Point(x, RulerHeight));
                if (beat.Downbeat)
                    context.FillRectangle(_beatDownBrush,
                        new Rect(x - 3, RulerHeight - 13, 6, 5));
            }
            foreach (var (time, tempo) in MusicBeatGridTools.Tempos(Project))
            {
                var x = XAt(time);
                if (x < viewLeft - 3 || x > viewRight + 3) continue;
                context.DrawLine(new Pen(_beatRegionBrush, 1.3),
                    new Point(x, RulerHeight - 17), new Point(x, RulerHeight));
                Label(context, $"♩ {tempo.Bpm:0.#} BPM", x + 5,
                    RulerHeight - 29, 10, _beatRegionBrush);
            }
        }
    }
}
