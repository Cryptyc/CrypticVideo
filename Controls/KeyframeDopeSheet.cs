using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Controls;

/// <summary>
/// Frame-snapped, multi-property keyframe dope sheet. Ctrl/Shift-click adds
/// points to the selection and dragging any selected diamond shifts the group
/// atomically. Unselected neighbouring keys cannot be overwritten.
/// </summary>
internal sealed class KeyframeDopeSheet : Control
{
    private static readonly (ClipKeyframeProperty Property, string Name)[] Lanes =
    {
        (ClipKeyframeProperty.Rotation, "Rotation"),
        (ClipKeyframeProperty.Zoom, "Zoom"),
        (ClipKeyframeProperty.PositionX, "Position X"),
        (ClipKeyframeProperty.PositionY, "Position Y"),
        (ClipKeyframeProperty.VolumeDb, "Volume"),
        (ClipKeyframeProperty.AdjustmentStrength, "Strength")
    };
    private readonly IBrush _background = Brush.Parse("#121925");
    private readonly IBrush _line = Brush.Parse("#314259");
    private readonly IBrush _text = Brush.Parse("#BFD0E7");
    private readonly IBrush _key = Brush.Parse("#75BDF2");
    private readonly IBrush _selectedKey = Brush.Parse("#FFE08A");
    private readonly IBrush _playhead = Brush.Parse("#FC777C");
    private readonly HashSet<ClipKeyframe> _selected = new();
    private ClipKeyframe? _drag;
    private double _dragX;
    private long _movedFrames;
    private string? _clipId;

    public TimelineClip? EditedClip { get; private set; }
    public ClipKeyframeProperty ActiveProperty { get; set; }
    public double FrameRate { get; set; } = 30;
    public double PlayheadTime { get; set; }
    public int SelectionCount => _selected.Count;
    public event Action? EditStarting;
    public event Action? Edited;
    public Func<bool>? AcceptEdit { get; set; }
    public event Action? EditCompleted;
    public event Action? SelectionChanged;
    public event Action<double>? SeekRequested;
    public event Action<ClipKeyframeProperty>? ActivePropertyRequested;

    private const double LabelWidth = 94;
    private const double HeaderHeight = 25;
    private const double RowHeight = 27;
    private const double RightMargin = 12;

    public KeyframeDopeSheet()
    {
        Height = HeaderHeight + 6 * RowHeight + 16;
        MinHeight = Height;
        ClipToBounds = true;
        Focusable = true;
    }

    public void Show(TimelineClip? clip)
    {
        if (_clipId != clip?.Id)
        {
            EndDrag();
            _selected.Clear();
            _clipId = clip?.Id;
            SelectionChanged?.Invoke();
        }
        EditedClip = clip;
        var oldCount = _selected.Count;
        _selected.RemoveWhere(key => clip is null || !clip.Keyframes.Contains(key));
        if (_selected.Count != oldCount) SelectionChanged?.Invoke();
        InvalidateVisual();
    }

    public void SelectAll()
    {
        _selected.Clear();
        if (EditedClip is { } clip)
            foreach (var key in VisibleKeys(clip)) _selected.Add(key);
        SelectionChanged?.Invoke();
        InvalidateVisual();
    }

    public int SetSelectedEasing(KeyframeEasing easing)
    {
        if (EditedClip is not { } clip || !IsEnabled || _selected.Count == 0) return 0;
        EditStarting?.Invoke();
        var changed = InspectorKeyframeWorkflow.SetEasing(clip, _selected, easing);
        if (changed.Count > 0 && AcceptEdit?.Invoke()==false) changed=Array.Empty<ClipKeyframe>();
        if (changed.Count > 0)
        {
            _selected.Clear();
            foreach (var key in changed) _selected.Add(key);
            Edited?.Invoke();
        }
        EditCompleted?.Invoke();
        SelectionChanged?.Invoke();
        InvalidateVisual();
        return changed.Count;
    }

    public int RemoveSelected()
    {
        if (EditedClip is not { } clip || !IsEnabled || _selected.Count == 0) return 0;
        EditStarting?.Invoke();
        var removed = InspectorKeyframeWorkflow.Remove(clip, _selected);
        if (removed != 0 && AcceptEdit?.Invoke()==false) removed=0;
        if (removed != 0) { _selected.Clear(); Edited?.Invoke(); }
        EditCompleted?.Invoke();
        SelectionChanged?.Invoke();
        InvalidateVisual();
        return removed;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = new Rect(0, 0, Bounds.Width, Bounds.Height);
        context.DrawRectangle(_background, null, bounds);
        var right = Math.Max(LabelWidth + 20, Bounds.Width - RightMargin);
        var width = Math.Max(1, right - LabelWidth);
        for (var i = 0; i < 6; i++)
        {
            var y = HeaderHeight + i * RowHeight;
            var lane = Lanes[i];
            var isActive = lane.Property == ActiveProperty;
            if (isActive)
                context.DrawRectangle(Brush.Parse("#273C54"), null,
                    new Rect(0, y, Bounds.Width, RowHeight));
            context.DrawLine(new Pen(_line, .65),
                new Point(0, y + RowHeight), new Point(right, y + RowHeight));
            Text(context, lane.Name, 7, y + 6,
                isActive ? _selectedKey : _text);
        }
        for (var index = 0; index <= 4; index++)
        {
            var x = LabelWidth + width * index / 4;
            context.DrawLine(new Pen(_line, .6), new Point(x, HeaderHeight),
                new Point(x, HeaderHeight + 6 * RowHeight));
            if (EditedClip is { Duration: > 0 } clip)
                Text(context, (clip.Duration * index / 4)
                    .ToString("0.#", CultureInfo.CurrentCulture) + "s",
                    Math.Min(x, right - 35), 4, _text);
        }
        if (EditedClip is not TimelineClip source || source.Duration <= 0)
        {
            Text(context, "Select a clip to view keyframes", LabelWidth + 6,
                HeaderHeight + 15, _text);
            return;
        }
        foreach (var key in VisibleKeys(source))
        {
            var lane = Lane(key.Property);
            var x = LabelWidth + Math.Clamp(key.Time / source.Duration, 0, 1) * width;
            var y = HeaderHeight + (lane + .5) * RowHeight;
            var diamond = new StreamGeometry();
            using (var ctx = diamond.Open())
            {
                ctx.BeginFigure(new Point(x, y - 5.5), true);
                ctx.LineTo(new Point(x + 5.5, y));
                ctx.LineTo(new Point(x, y + 5.5));
                ctx.LineTo(new Point(x - 5.5, y));
                ctx.EndFigure(true);
            }
            context.DrawGeometry(_selected.Contains(key) ? _selectedKey : _key,
                new Pen(_background, 1), diamond);
        }
        var local = PlayheadTime - source.Start;
        if (local >= 0 && local <= source.Duration)
        {
            var x = LabelWidth + local / source.Duration * width;
            context.DrawLine(new Pen(_playhead, 1.5), new Point(x, HeaderHeight - 3),
                new Point(x, HeaderHeight + 6 * RowHeight));
        }
    }

    private static void Text(DrawingContext context, string text,
        double x, double y, IBrush colour) =>
        context.DrawText(new FormattedText(text, CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, new Typeface("Inter"), 10, colour),
            new Point(x, y));

    private static int Lane(ClipKeyframeProperty property) =>
        Array.FindIndex(Lanes, item => item.Property == property);

    private static IEnumerable<ClipKeyframe> VisibleKeys(TimelineClip clip) =>
        clip.IsAdjustmentLayer
            ? clip.Keyframes.Where(k => k.Property == ClipKeyframeProperty.AdjustmentStrength)
            : clip.Keyframes.Where(k => k.Property != ClipKeyframeProperty.AdjustmentStrength);

    private ClipKeyframe? Hit(Point point)
    {
        if (EditedClip is not TimelineClip clip || clip.Duration <= 0) return null;
        var right = Math.Max(LabelWidth + 20, Bounds.Width - RightMargin);
        var width = Math.Max(1, right - LabelWidth);
        return VisibleKeys(clip)
            .Where(k =>
            {
                var x = LabelWidth + k.Time / clip.Duration * width;
                var y = HeaderHeight + (Lane(k.Property) + .5) * RowHeight;
                return Math.Abs(x - point.X) <= 8 &&
                    Math.Abs(y - point.Y) <= 9;
            })
            .OrderBy(k => Math.Abs(LabelWidth +
                k.Time / clip.Duration * width - point.X))
            .FirstOrDefault();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (EditedClip is not TimelineClip clip || clip.Duration <= 0 ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();
        var point = e.GetPosition(this);
        if (point.Y < HeaderHeight || point.Y >= HeaderHeight + 6 * RowHeight)
            return;
        var row = Math.Clamp((int)((point.Y - HeaderHeight) / RowHeight), 0, 5);
        var property = Lanes[row].Property;
        if (clip.IsAdjustmentLayer !=
            (property == ClipKeyframeProperty.AdjustmentStrength)) return;
        ActivePropertyRequested?.Invoke(property);
        var hit = Hit(point);
        var append = e.KeyModifiers.HasFlag(KeyModifiers.Control) ||
            e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (hit is not null)
        {
            if (!append && !_selected.Contains(hit)) _selected.Clear();
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && _selected.Contains(hit))
                _selected.Remove(hit);
            else _selected.Add(hit);
            SelectionChanged?.Invoke();
            if (_selected.Contains(hit))
            {
                _drag = hit;
                _dragX = point.X;
                _movedFrames = 0;
                EditStarting?.Invoke();
                e.Pointer.Capture(this);
            }
            SeekRequested?.Invoke(clip.Start + hit.Time);
        }
        else
        {
            if (!append) _selected.Clear();
            SelectionChanged?.Invoke();
            var time = Math.Clamp((point.X - LabelWidth) /
                Math.Max(1, Bounds.Width - LabelWidth - RightMargin),
                0, 1) * clip.Duration;
            SeekRequested?.Invoke(clip.Start +
                Math.Round(time * FrameRate) / FrameRate);
        }
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_drag is null || EditedClip is not { } clip || _selected.Count == 0 || !IsEnabled) return;
        var width = Math.Max(1, Bounds.Width - LabelWidth - RightMargin);
        var delta = (long)Math.Round((e.GetPosition(this).X - _dragX) /
            width * clip.Duration * FrameRate);
        var step = delta - _movedFrames;
        if (step == 0) return;
        var previousEarliest = _selected.Min(key => key.Time);
        var moved = InspectorKeyframeWorkflow.Translate(
            clip, _selected, step, FrameRate);
        if (moved.Count == 0 || AcceptEdit?.Invoke()==false) return;
        var actual = (long)Math.Round(
            (moved.Min(key => key.Time) - previousEarliest) * FrameRate,
            MidpointRounding.AwayFromZero);
        _selected.Clear();
        foreach (var key in moved) _selected.Add(key);
        _movedFrames += actual;
        Edited?.Invoke();
        SelectionChanged?.Invoke();
        InvalidateVisual();
        e.Handled = true;
    }

    private void EndDrag()
    {
        if (_drag is null) return;
        _drag = null;
        EditCompleted?.Invoke();
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag is null) return;
        EndDrag();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndDrag();
    }

    /// <summary>Keyboard nudges edit all selected values or times as one
    /// snapshot operation. No other lanes or interpolators are touched.</summary>
    private void NudgeSelection(int frames, double valuePercent)
    {
        if (EditedClip is not { } clip || !IsEnabled || _selected.Count == 0) return;
        EditStarting?.Invoke();
        var changed = frames != 0
            ? InspectorKeyframeWorkflow.Translate(clip, _selected,
                frames, FrameRate)
            : InspectorKeyframeWorkflow.AdjustValues(clip, _selected,
                valuePercent);
        if (changed.Count > 0 && AcceptEdit?.Invoke()==false) changed=Array.Empty<ClipKeyframe>();
        if (changed.Count > 0)
        {
            _selected.Clear();
            foreach (var key in changed) _selected.Add(key);
            Edited?.Invoke();
            SelectionChanged?.Invoke();
        }
        EditCompleted?.Invoke();
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.A && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && _selected.Count > 0)
        {
            RemoveSelected();
            e.Handled = true;
        }
        else if (_selected.Count > 0 && e.Key is
                 (Key.Left or Key.Right or Key.Up or Key.Down))
        {
            var large = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            var frames = e.Key == Key.Left ? (large ? -10 : -1) :
                e.Key == Key.Right ? (large ? 10 : 1) : 0;
            var value = e.Key == Key.Up ? (large ? 10 : 1) :
                e.Key == Key.Down ? (large ? -10 : -1) : 0;
            NudgeSelection(frames, value);
            e.Handled = true;
        }
    }
}
