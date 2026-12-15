using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Controls;

/// <summary>
/// Subtitle timing surface aligned with decoded project audio waveform.
/// Resize either caption edge with frame snapping; click the ruler to seek.
/// The caller validates locks and records one atomic undo edit on release.
/// </summary>
internal sealed class CaptionTimingView : Control
{
    private readonly IBrush _text = Brush.Parse("#D7E8FE");
    private readonly IBrush _grid = Brush.Parse("#34465C");
    private readonly IBrush _wave = Brush.Parse("#70C9D8");
    private readonly IBrush _caption = Brush.Parse("#365B8E");
    private readonly IBrush _word = Brush.Parse("#6687BE");
    private readonly IBrush _active = Brush.Parse("#F6C86C");
    private readonly IBrush _playhead = Brush.Parse("#F78383");
    private TimelineClip? _clip;
    private EditorProject? _project;
    private TimelineMediaCache? _cache;
    private double _viewFrom;
    private double _viewLength = 10;
    private double _playheadTime;
    private double _left, _right;
    private int _drag; // -1 start, +1 end, 0 idle
    private double _frame = 1d / 30;

    public event Action<double, double>? TrimCommitted;
    public event Action<double>? SeekRequested;

    public CaptionTimingView()
    {
        Height = 156;
        MinWidth = 240;
        ClipToBounds = true;
    }

    public void SetCaption(EditorProject project, TimelineClip? clip,
        TimelineMediaCache? cache)
    {
        if (!ReferenceEquals(_cache, cache)) _cache?.ReleaseConsumer(this);
        _project = project;
        _clip = clip;
        _cache = cache;
        _frame = 1d / Math.Max(1, project.FrameRate);
        if (clip is not null)
        {
            _viewFrom = Math.Max(0, clip.Start - Math.Min(2, clip.Duration));
            _viewLength = Math.Clamp(clip.Duration + 4, 3, 35);
            _left = clip.Start;
            _right = clip.Start + clip.Duration;
        }
        InvalidateVisual();
    }

    public void SetPlayhead(double time)
    {
        if (Math.Abs(time - _playheadTime) < .0001) return;
        _playheadTime = time;
        InvalidateVisual();
    }

    private Rect Plot => new(12, 18, Math.Max(1, Bounds.Width - 24), 124);
    private double XAt(double time) =>
        Plot.Left + (time - _viewFrom) / _viewLength * Plot.Width;
    private double TimeAt(double x) =>
        Math.Max(0, _viewFrom + (x - Plot.Left) / Plot.Width * _viewLength);
    private static void Label(DrawingContext dc, string text, Point point,
        double size, IBrush brush) =>
        dc.DrawText(new FormattedText(text, CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight, new Typeface("Inter"), size, brush), point);

    public override void Render(DrawingContext dc)
    {
        base.Render(dc);
        var cache = _cache;
        cache?.BeginConsumer(this);
        try { RenderCaption(dc); }
        finally { cache?.EndConsumer(this); }
    }

    internal void ReleaseMediaDemand() => _cache?.ReleaseConsumer(this);

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ReleaseMediaDemand();
        base.OnDetachedFromVisualTree(e);
    }

    private void RenderCaption(DrawingContext dc)
    {
        var r = Plot;
        dc.DrawRectangle(Brush.Parse("#182337"), new Pen(_grid, 1), r);
        if (_clip is null || _project is null) return;
        for (var tick = Math.Ceiling(_viewFrom); tick <= _viewFrom + _viewLength; tick++)
        {
            var x = XAt(tick);
            dc.DrawLine(new Pen(_grid, 1), new Point(x, r.Top),
                new Point(x, r.Bottom));
            Label(dc, tick.ToString("0", CultureInfo.InvariantCulture) + " s",
                new Point(x + 2, r.Top + 1), 9, _text);
        }

        // The same decoded 20 Hz PCM peaks as the main timeline are reused.
        // This is a real waveform and works even when the subtitle has no
        // accompanying dedicated audio clip on its CC track.
        var possible = _project.Clips.Where(c =>
            c.Id != _clip.Id && c.Start < _viewFrom + _viewLength &&
            c.Start + c.Duration > _viewFrom &&
            (c.IsAudio || !c.SuppressEmbeddedAudio)).ToArray();
        var audio = possible.FirstOrDefault(c => c.IsAudio) ?? possible.FirstOrDefault();
        var asset = audio is null ? null :
            _project.Media.FirstOrDefault(m => m.Id == audio.MediaId && m.HasAudio);
        if (asset is not null && audio is not null && _cache is not null)
        {
            int chunk = -1;
            float[]? peaks = null;
            for (var x = r.Left; x < r.Right; x += 3)
            {
                var t = TimeAt(x);
                if (t < audio.Start || t >= audio.Start + audio.Duration) continue;
                var sourceTime = audio.SourceAt(t - audio.Start);
                var chunkNow = (int)Math.Floor(sourceTime /
                    TimelineMediaDecoder.WaveformChunkSeconds);
                if (chunkNow < 0) continue;
                if (chunkNow != chunk)
                {
                    chunk = chunkNow;
                    peaks = _cache.GetAudio(asset, chunk);
                }
                if (peaks is null || peaks.Length == 0) continue;
                var within = sourceTime -
                    chunk * TimelineMediaDecoder.WaveformChunkSeconds;
                var index = Math.Clamp((int)(within *
                    TimelineMediaDecoder.PeaksPerSecond), 0, peaks.Length - 1);
                var magnitude = Math.Pow(Math.Clamp(peaks[index], 0, 1), .65);
                dc.DrawLine(new Pen(_wave, 1.4),
                    new Point(x, 69 - magnitude * 28),
                    new Point(x, 69 + magnitude * 28));
            }
        }
        var left = XAt(_left);
        var right = XAt(_right);
        var region = new Rect(Math.Max(r.Left, left), 108,
            Math.Max(0, Math.Min(r.Right, right) - Math.Max(r.Left, left)), 28);
        dc.DrawRectangle(_caption, new Pen(_active, 1.2), region);
        foreach (var word in _clip.CaptionWords)
        {
            var x0 = XAt(_clip.Start + word.Start);
            var x1 = XAt(_clip.Start + word.End);
            if (x1 <= r.Left || x0 >= r.Right) continue;
            var rect = new Rect(Math.Max(r.Left, x0), 110,
                Math.Max(0, Math.Min(r.Right, x1) - Math.Max(r.Left, x0)), 23);
            var playing = _playheadTime >= _clip.Start + word.Start &&
                _playheadTime < _clip.Start + word.End;
            dc.DrawRectangle(playing ? _active : _word,
                new Pen(_grid, 1), rect);
            if (rect.Width > 24)
                Label(dc, word.Text.Length > 10 ? word.Text[..10] : word.Text,
                    new Point(rect.Left + 3, 116), 10,
                    playing ? Brush.Parse("#151D2A") : _text);
        }
        foreach (var x in new[] { left, right })
            dc.DrawLine(new Pen(_active, 3),
                new Point(x, 105), new Point(x, 139));
        var play = XAt(_playheadTime);
        if (play >= r.Left && play <= r.Right)
            dc.DrawLine(new Pen(_playhead, 1.8), new Point(play, r.Top),
                new Point(play, r.Bottom));
    }

    private double Snap(double time)
    {
        var snapped = Math.Round(Math.Max(0, time) / _frame) * _frame;
        if (_project is null) return snapped;
        var anchors = _project.Clips
            .Where(c => c.Id != _clip?.Id)
            .SelectMany(c => new[] { c.Start, c.Start + c.Duration })
            .Append(_project.PlayheadSeconds);
        return anchors.Where(anchor => Math.Abs(anchor - snapped) <= .075)
            .OrderBy(anchor => Math.Abs(anchor - snapped))
            .Select(anchor => (double?)anchor).FirstOrDefault() ?? snapped;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_clip is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        var p = e.GetPosition(this);
        _drag = p.Y >= 99 && Math.Abs(p.X - XAt(_left)) < 12 ? -1 :
            p.Y >= 99 && Math.Abs(p.X - XAt(_right)) < 12 ? 1 : 0;
        if (_drag == 0)
            SeekRequested?.Invoke(Snap(TimeAt(p.X)));
        else
        {
            e.Pointer.Capture(this);
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_drag == 0 || e.Pointer.Captured != this) return;
        var time = Snap(TimeAt(e.GetPosition(this).X));
        if (_drag < 0) _left = Math.Clamp(time, 0, _right - _frame);
        else _right = Math.Clamp(time, _left + _frame, 24 * 3600);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag != 0 && _clip is not null && e.Pointer.Captured == this)
        {
            // Releasing capture may synchronously trigger capture-lost and
            // reset the visual handles. Preserve the intended edit first.
            var left = _left;
            var right = _right;
            e.Pointer.Capture(null);
            TrimCommitted?.Invoke(left, right);
        }
        _drag = 0;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _drag = 0;
        if (_clip is not null)
        {
            _left = _clip.Start;
            _right = _clip.Start + _clip.Duration;
        }
        InvalidateVisual();
    }
}
