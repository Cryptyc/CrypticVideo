using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Controls;

/// <summary>Visual interaction layer for precision editing. Does not write
/// source-time or timeline geometry; those edits still use the established
/// AdvancedTimelineEdit and TimelineEditHistory operations.</summary>
public partial class TimelineView
{
    public bool SnapToClipEdges { get; set; } = true;
    public bool SnapToMarkers { get; set; } = true;
    public bool SnapToBeats { get; set; } = true;
    public bool SnapToPlayhead { get; set; } = true;
    public int SnapStrengthPixels { get; set; } = 9;
    private string _snapGuideLabel = "";
    private double SnapThreshold => Math.Clamp(SnapStrengthPixels, 2, 24) / Math.Max(1, Pps);

    private double SnapWithGuide(double proposed, IEnumerable<string> excluded,
        double? otherEdge = null, bool includePlayhead = true,
        bool enabled = true)
    {
        if (Project is null) return proposed;
        var result=TimelineEditing.SnapDetailed(Project, proposed,
            excluded, Pps, otherEdge,
            enabled && SnappingEnabled,
            includePlayhead && SnapToPlayhead,
            SnapToClipEdges, SnapToMarkers, SnapStrengthPixels, SnapToBeats,
            enabled && SnappingEnabled && SnapToClipEdges
                ? ClipIndex.NearEdges(proposed, otherEdge, SnapThreshold) : null);
        _snapGuideTime=result.Target;
        _snapGuideLabel=result.Kind;
        return result.Time;
    }

    private void DrawSnapKind(DrawingContext context)
    {
        if (_snapGuideTime is not { } target ||
            string.IsNullOrEmpty(_snapGuideLabel)) return;
        var x=XAt(target)+7;
        if(x<HeaderWidth || x>Bounds.Width-105) return;
        context.FillRectangle(Brush.Parse("#F0182535"),
            new Rect(x, RulerHeight+4, 106, 21));
        Label(context, _snapGuideLabel, x+5, RulerHeight+7, 10,
            _fadeHandleBrush);
    }

    private Point _marqueeBegin;
    private Point _marqueeEnd;
    private bool _marqueeAdditive;
    private string[] _marqueePriorSelection = Array.Empty<string>();
    private string? _hoverClipId;
    private string _hoverRegion = "";

    private void StartMarquee(PointerPressedEventArgs e, Point point)
    {
        _gesture = Gesture.Marquee;
        _marqueeBegin = point;
        _marqueeEnd = point;
        _marqueeAdditive = (e.KeyModifiers & KeyModifiers.Control) != 0;
        _marqueePriorSelection = _marqueeAdditive
            ? _selected.ToArray() : Array.Empty<string>();
        _activeClip = null;
        _gestureWasEditing = false;
        e.Pointer.Capture(this);
        e.Handled = true;
        ShowPlayhead();
    }

    private bool MoveMarquee(Point position)
    {
        if (_gesture != Gesture.Marquee) return false;
        _marqueeEnd = position;
        ShowPlayhead();
        return true;
    }

    private void CompleteMarquee()
    {
        if (Project is null || _gesture != Gesture.Marquee) return;
        var firstX = Math.Max(HeaderWidth, Math.Min(_marqueeBegin.X, _marqueeEnd.X));
        var lastX = Math.Max(HeaderWidth, Math.Max(_marqueeBegin.X, _marqueeEnd.X));
        var firstY = Math.Max(RulerHeight, Math.Min(_marqueeBegin.Y, _marqueeEnd.Y));
        var lastY = Math.Min(RulerHeight + TrackCount * TrackHeight,
            Math.Max(_marqueeBegin.Y, _marqueeEnd.Y));
        if (lastX - firstX < 3 || lastY - firstY < 3)
        {
            if (!_marqueeAdditive) ClearSelection();
            _gesture = Gesture.None;
            ShowPlayhead();
            return;
        }
        var earliest = TimeAt(firstX);
        var latest = TimeAt(lastX);
        var ids = ClipIndex.Visible(earliest, latest).Where(c =>
            c.Start < latest && c.Start + c.Duration > earliest &&
            RulerHeight + (c.TrackIndex + 1) * TrackHeight > firstY &&
            RulerHeight + c.TrackIndex * TrackHeight < lastY)
            .Select(c => c.Id).Concat(_marqueePriorSelection).Distinct().ToArray();
        _gesture = Gesture.None;
        SelectClips(ids);
        ShowPlayhead();
    }

    private void UpdateHoverFeedback(Point point)
    {
        if (Project is null || _gesture != Gesture.None)
        {
            if (_hoverClipId is not null)
            {
                _hoverClipId = null;
                ShowPlayhead();
            }
            return;
        }
        var hovered = point.X >= HeaderWidth && point.Y >= RulerHeight &&
            point.Y < RulerHeight + TrackCount * TrackHeight
            ? ClipIndex.Hit((int)((point.Y - RulerHeight) / TrackHeight), TimeAt(point.X))
            : null;
        string region = "";
        if (hovered is not null)
        {
            var clipStart = XAt(hovered.Start);
            var clipEnd = XAt(hovered.Start + hovered.Duration);
            if (Math.Abs(point.X - clipStart) <= TrimHandlePixels)
                region = "Trim in";
            else if (Math.Abs(point.X - clipEnd) <= TrimHandlePixels)
                region = "Trim out";
            else if (HitTransitionHandle(hovered, point) != Gesture.None)
                region = "Fade handle";
            else region = Tool switch
            {
                TimelineTool.Roll => "Roll • grab clip edge",
                TimelineTool.Slip => "Slip • move source inside clip",
                TimelineTool.Slide => "Slide • move clip between neighbours",
                TimelineTool.Ripple => "Ripple • grab clip edge",
                _ => "Move / select"
            };
            if (Project.LockedTracks[hovered.TrackIndex])
                region = "Track locked";
        }
        if (_hoverClipId != hovered?.Id || _hoverRegion != region)
        {
            _hoverClipId = hovered?.Id;
            _hoverRegion = region;
            ShowPlayhead();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_gesture != Gesture.None) return;
        if (_hoverClipId is null) return;
        _hoverClipId = null;
        _hoverRegion = "";
        ShowPlayhead();
    }

    private void DrawPrecisionFeedback(DrawingContext context)
    {
        if (Project is null) return;
        if (_gesture == Gesture.Marquee)
        {
            var x = Math.Max(HeaderWidth, Math.Min(_marqueeBegin.X, _marqueeEnd.X));
            var right = Math.Max(HeaderWidth, Math.Max(_marqueeBegin.X, _marqueeEnd.X));
            var y = Math.Max(RulerHeight, Math.Min(_marqueeBegin.Y, _marqueeEnd.Y));
            var bottom = Math.Min(Bounds.Height, Math.Max(_marqueeBegin.Y, _marqueeEnd.Y));
            if (right > x && bottom > y)
            {
                var rect = new Rect(x, y, right - x, bottom - y);
                context.FillRectangle(Brush.Parse("#304A91EE"), rect);
                context.DrawRectangle(null, new Pen(_fadeHandleBrush, 1.5), rect);
            }
        }
        if (_gesture == Gesture.None && _hoverClipId is not null)
        {
            var hovered = ClipIndex.ById(_hoverClipId);
            if (hovered is null) return;
            var left = XAt(hovered.Start);
            var right = XAt(hovered.Start + hovered.Duration);
            if (_hoverRegion is "Trim in" or "Trim out")
            {
                var x = _hoverRegion == "Trim in" ? left : right;
                var y = RulerHeight + hovered.TrackIndex * TrackHeight + 8;
                context.DrawLine(new Pen(_fadeHandleBrush, 4),
                    new Point(x, y), new Point(x, y + TrackHeight - 16));
            }
            else if (_hoverRegion == "Fade handle")
            {
                var y = RulerHeight + hovered.TrackIndex * TrackHeight + 7;
                context.DrawRectangle(null, new Pen(_fadeHandleBrush, 1.8),
                    new Rect(left, y, Math.Max(2, right-left), TrackHeight - 14), 5, 5);
            }
        }
    }

    private void DrawPrecisionReadout(DrawingContext context)
    {
        if (Project is null || _activeClip is null ||
            _gesture is not (Gesture.Move or Gesture.Advanced or
                Gesture.TransitionIn or Gesture.TransitionOut))
            return;
        var clip = _activeClip;
        var description = _gesture switch
        {
            Gesture.Move => "MOVE",
            Gesture.TransitionIn => "FADE IN",
            Gesture.TransitionOut => "FADE OUT",
            _ => Tool.ToString().ToUpperInvariant()
        };
        var value = _gesture switch
        {
            Gesture.TransitionIn => clip.IsAudio ? clip.AudioFadeIn : clip.VideoFadeIn,
            Gesture.TransitionOut => clip.IsAudio ? clip.AudioFadeOut : clip.VideoFadeOut,
            _ => clip.Start
        };
        var caption = _gesture is Gesture.TransitionIn or Gesture.TransitionOut
            ? $"{description}  {value:0.000}s"
            : $"{description}  {value:0.000}s  •  IN {clip.SourceIn:0.000}s";
        var x = Math.Clamp(XAt(clip.Start) + 12, HeaderWidth + 6,
            Math.Max(HeaderWidth + 6, Bounds.Width - 285));
        var y = Math.Clamp(RulerHeight + clip.TrackIndex * TrackHeight - 29,
            RulerHeight + 3, Math.Max(RulerHeight + 3, Bounds.Height - 35));
        var rect = new Rect(x, y, 273, 27);
        context.FillRectangle(Brush.Parse("#F0141C29"), rect);
        context.DrawRectangle(null, new Pen(_blueTop, 1), rect);
        Label(context, caption, x + 8, y + 6, 11, Brushes.White);
    }
}
