using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using CrypticVideo.Models;

namespace CrypticVideo.Controls;

public class TimelineView : Control
{
    private const double HeaderWidth = 136;
    private const double RulerHeight = 34;
    private const double TrackHeight = 64;
    private const int TrackCount = 5;
    private readonly IBrush _bg = Brush.Parse("#141820");
    private readonly IBrush _header = Brush.Parse("#1B202B");
    private readonly IBrush _border = Brush.Parse("#2A303E");
    private readonly IBrush _text = Brush.Parse("#B6C0D0");
    private readonly IBrush _muted = Brush.Parse("#798496");
    private readonly IBrush _blue = Brush.Parse("#355F96");
    private readonly IBrush _blueTop = Brush.Parse("#6AA8FA");
    private readonly IBrush _green = Brush.Parse("#245D57");
    private readonly IBrush _greenTop = Brush.Parse("#56D8BD");
    private readonly IBrush _selected = Brush.Parse("#E9EEF9");
    private readonly IBrush _playhead = Brush.Parse("#FA6D75");
    private bool _draggingClip;
    private bool _draggingPlayhead;
    private double _dragOrigin;
    private double _clipOriginalStart;
    private TimelineClip? _activeClip;

    public EditorProject? Project { get; set; }
    public string? SelectedClipId { get; private set; }
    public event Action? SelectionChanged;
    public event Action? PlayheadChanged;

    public TimelineView()
    {
        ClipToBounds = true;
        Focusable = true;
        MinHeight = RulerHeight + TrackHeight * TrackCount;
    }

    private double Pps => Project?.ZoomPixelsPerSecond ?? 24;
    private double TimeAt(double x) => Math.Max(0, (x - HeaderWidth) / Pps);
    private double XAt(double seconds) => HeaderWidth + seconds * Pps;

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(_bg, new Rect(Bounds.Size));
        if (Project is null) return;
        context.FillRectangle(_header, new Rect(0, 0, Bounds.Width, RulerHeight));
        var visibleSeconds = Math.Max(0, (Bounds.Width - HeaderWidth) / Pps);
        double step = Pps >= 30 ? 2 : Pps >= 14 ? 5 : 10;
        for (double t = 0; t <= visibleSeconds + step; t += step)
        {
            var x = XAt(t);
            context.DrawLine(new Pen(_border, 1), new Point(x, RulerHeight), new Point(x, Bounds.Height));
            context.DrawLine(new Pen(_muted, 1), new Point(x, 24), new Point(x, RulerHeight));
            Label(context, TimeSpan.FromSeconds(t).ToString(@"mm\:ss"), x + 5, 6, 11, _muted);
        }

        var names = new[] { "V3  •  Overlay", "V2  •  B-roll", "V1  •  Primary", "A2  •  Music", "A1  •  Dialogue" };
        for (var i = 0; i < TrackCount; i++)
        {
            var y = RulerHeight + i * TrackHeight;
            context.FillRectangle(i % 2 == 0 ? Brush.Parse("#191D27") : _bg, new Rect(0, y, Bounds.Width, TrackHeight));
            context.FillRectangle(_header, new Rect(0, y, HeaderWidth - 1, TrackHeight - 1));
            context.DrawLine(new Pen(_border), new Point(0, y + TrackHeight), new Point(Bounds.Width, y + TrackHeight));
            Label(context, names[i], 14, y + 13, 12, _text);
            Label(context, i < 3 ? "◉     ◇     ▪" : "◉     ♪     ▪", 14, y + 35, 11, _muted);
        }

        using (context.PushClip(new Rect(HeaderWidth, RulerHeight, Math.Max(0, Bounds.Width - HeaderWidth), TrackHeight * TrackCount)))
        {
            foreach (var clip in Project.Clips)
            {
                var x = XAt(clip.Start);
                var y = RulerHeight + clip.TrackIndex * TrackHeight + 7;
                var w = Math.Max(2, clip.Duration * Pps);
                var rect = new Rect(x, y, w, TrackHeight - 14);
                context.DrawRectangle(clip.IsAudio ? _green : _blue,
                    clip.Id == SelectedClipId ? new Pen(_selected, 2) : new Pen(_border), rect, 5, 5);
                context.FillRectangle(clip.IsAudio ? _greenTop : _blueTop, new Rect(x, y, w, 4));
                if (w > 42)
                {
                    var text = clip.Name.Length > 24 ? clip.Name[..21] + "…" : clip.Name;
                    Label(context, text, x + 9, y + 12, 11, Brushes.White);
                    if (clip.IsAudio)
                    {
                        var centerY = y + 36;
                        for (var j = 0; j < w - 8; j += 5)
                        {
                            var amplitude = 3 + Math.Abs(Math.Sin(j * .17) * Math.Cos(j * .07)) * 8;
                            context.DrawLine(new Pen(_greenTop, 1), new Point(x + j + 4, centerY - amplitude), new Point(x + j + 4, centerY + amplitude));
                        }
                    }
                    else
                        Label(context, $"{clip.Duration:0.0}s  •  {(string.IsNullOrEmpty(clip.MediaId) ? "DEMO" : "SOURCE VIDEO")}", x + 9, y + 32, 9, Brush.Parse("#C2D6EC"));
                }
            }
        }

        var px = XAt(Project.PlayheadSeconds);
        if (px >= HeaderWidth && px <= Bounds.Width)
        {
            context.DrawLine(new Pen(_playhead, 2), new Point(px, 3), new Point(px, Bounds.Height));
            context.FillRectangle(_playhead, new Rect(px - 5, 0, 10, 10));
        }
        context.FillRectangle(_header, new Rect(0, 0, HeaderWidth - 1, RulerHeight));
        Label(context, "TRACKS", 14, 9, 11, _muted);
        context.DrawLine(new Pen(_border), new Point(HeaderWidth - 1, 0), new Point(HeaderWidth - 1, Bounds.Height));
    }

    private static void Label(DrawingContext dc, string s, double x, double y, double size, IBrush color)
    {
        var text = new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface("Inter"), size, color);
        dc.DrawText(text, new Point(x, y));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Project is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();
        var p = e.GetPosition(this);
        _activeClip = null;
        if (p.X > HeaderWidth && p.Y >= RulerHeight)
        {
            var track = (int)((p.Y - RulerHeight) / TrackHeight);
            _activeClip = Project.Clips.LastOrDefault(c => c.TrackIndex == track && p.X >= XAt(c.Start) && p.X <= XAt(c.Start + c.Duration));
        }
        if (_activeClip is not null)
        {
            SelectedClipId = _activeClip.Id;
            _draggingClip = true;
            _dragOrigin = p.X;
            _clipOriginalStart = _activeClip.Start;
        }
        else if (p.X > HeaderWidth)
        {
            SelectedClipId = null;
            _draggingPlayhead = true;
            Project.PlayheadSeconds = TimeAt(p.X);
            PlayheadChanged?.Invoke();
        }
        SelectionChanged?.Invoke();
        e.Pointer.Capture(this);
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (Project is null) return;
        var p = e.GetPosition(this);
        if (_draggingPlayhead)
        {
            Project.PlayheadSeconds = TimeAt(p.X);
            PlayheadChanged?.Invoke();
            InvalidateVisual();
        }
        else if (_draggingClip && _activeClip is not null)
        {
            var candidate = Math.Max(0, _clipOriginalStart + (p.X - _dragOrigin) / Pps);
            if ((e.KeyModifiers & KeyModifiers.Shift) == 0)
                candidate = Math.Round(candidate * Project.FrameRate) / Project.FrameRate;
            _activeClip.Start = candidate;
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _draggingClip = _draggingPlayhead = false;
        _activeClip = null;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _draggingClip = _draggingPlayhead = false;
        _activeClip = null;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Project is null) return;
        Project.ZoomPixelsPerSecond = Math.Clamp(Project.ZoomPixelsPerSecond + Math.Sign(e.Delta.Y) * 4, 8, 100);
        InvalidateVisual();
        e.Handled = true;
    }

    public void Refresh() => InvalidateVisual();
}
