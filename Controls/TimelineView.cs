using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Controls;

public partial class TimelineView : Control
{
    private const double HeaderWidth = 136;
    private const double RulerHeight = 34;
    private double TrackHeight => _trackHeight;
    private double _trackHeight = 64;
    /// <summary>Visual-only timeline lane height; never changes the media or edit model.</summary>
    public double TrackHeightPixels
    {
        get => _trackHeight;
        set
        {
            var height = Math.Clamp(Math.Round(value), 60, 120);
            if (Math.Abs(_trackHeight - height) < .5) return;
            _trackHeight = height;
            UpdateExtent();
            InvalidateVisual();
        }
    }
    private int TrackCount => Project?.Tracks.Count ?? 5;
    private readonly IBrush _bg = Brush.Parse("#141820");
    private readonly IBrush _header = Brush.Parse("#1B202B");
    private readonly IBrush _border = Brush.Parse("#2A303E");
    private readonly IBrush _text = Brush.Parse("#B6C0D0");
    private readonly IBrush _muted = Brush.Parse("#A2B5D0");
    private readonly IBrush _blue = Brush.Parse("#355F96");
    private readonly IBrush _blueTop = Brush.Parse("#6AA8FA");
    private readonly IBrush _green = Brush.Parse("#245D57");
    private readonly IBrush _greenTop = Brush.Parse("#56D8BD");
    private readonly IBrush _selectionBrush = Brush.Parse("#E9EEF9");
    private readonly IBrush _playhead = Brush.Parse("#FA6D75");
    private readonly IBrush _waveBright = Brush.Parse("#81F4D7");
    private readonly IBrush _waveOnVideo = Brush.Parse("#C4E9F4");
    private readonly IBrush _titleBackdrop = Brush.Parse("#BA101824");
    private readonly IBrush _keyframeBrush = Brush.Parse("#FDD36C");
    private readonly IBrush _fadeBrush = Brush.Parse("#44577EAA");
    private readonly IBrush _fadeHandleBrush = Brush.Parse("#A3C9FF");
    private readonly IBrush _cacheReady = Brush.Parse("#55D3A5");
    private readonly IBrush _cacheRendering = Brush.Parse("#E0B95D");
    private readonly IBrush _cacheQueued = Brush.Parse("#526680");
    private readonly IBrush _cacheFailed = Brush.Parse("#BE6874");
    // Reused on every redraw instead of being parsed or created per track, clip and keyframe.
    private readonly IBrush _evenTrack = Brush.Parse("#191D27");
    private readonly IBrush _adjustmentClip = Brush.Parse("#725194");
    private readonly IBrush _nestedClip = Brush.Parse("#465A82");
    private readonly IPen _borderPen;
    private readonly IPen _selectedClipPen;
    private readonly IPen _fadeLinePen;
    private readonly IPen _effectDropPen;
    private double _viewportLeft;
    private double _viewportWidth = 1200;
    private double _viewportTop;
    private double _viewportHeight = double.PositiveInfinity;
    private readonly Dictionary<(string, double, IBrush), FormattedText> _labels = new();
    private readonly Typeface _labelTypeface = new("Inter");
    private const int MaxLabels = 2048;
    private TimelineClipIndex ClipIndex => TimelineClipIndex.For(Project!);
    private const double TrimHandlePixels = 10;
    private enum Gesture
    {
        None, Playhead, Move, TrimStart, TrimEnd,
        Keyframe, TransitionIn, TransitionOut, Advanced, Marker, Marquee
    }
    private Gesture _gesture;
    private Point _dragOrigin;
    private TimelineClip? _activeClip;
    private ClipKeyframe? _draggingKeyframe;
    private readonly HashSet<string> _selected = new(StringComparer.Ordinal);
    private Dictionary<string, (double Start, double Duration, double SourceIn, int Track)> _original = new();
    private Dictionary<string, ClipTimeRemap> _originalRemaps = new();
    private bool _editChanged;
    private bool _gestureWasEditing;
    private TimelineClipIndex? _liveEditIndex;
    private double? _snapGuideTime;
    private int _dropTrack = -1;
    private double _dropTime;
    private double _dropDuration;
    private string? _effectDropClipId;

    public EditorProject? Project { get; set; }
    internal TimelineMediaCache? MediaCache { get; set; }
    internal Func<MediaAsset, string?>? ProxyVideoLookup { get; set; }
    internal TimelineThumbnailMode ThumbnailMode { get; set; } = TimelineThumbnailMode.FirstFrame;
    internal IReadOnlyList<PreviewCacheRange> PreviewCacheRanges { get; set; } =
        Array.Empty<PreviewCacheRange>();
    public string? SelectedClipId { get; private set; }
    public IReadOnlyCollection<string> SelectedClipIds => _selected;
    public bool SnappingEnabled { get; set; } = true;
    public TimelineTool Tool { get; set; } = TimelineTool.Select;
    public ClipKeyframeProperty ActiveKeyframeProperty { get; set; } = ClipKeyframeProperty.Rotation;
    public event Action<ClipKeyframeProperty, double>? KeyframeActivated;
    public event Action? SelectionChanged;
    public event Action? PlayheadChanged;
    public event Action? ScrubStarted;
    public event Action? ScrubCompleted;
    public event Action? ClipMoved;
    public event Action<TimelineClip>? AnimationDragChanged;
    /// <summary>Zoom changed by the wheel: (anchor time, anchor x inside the viewport).</summary>
    public event Action<double, double>? ZoomChanged;
    public event Action? EditStarting;
    public event Action? EditCompleted;
    public event Action? MediaDropStarting;
    public event Action<TimelineClip>? MediaDropped;
    public event Action<string[], int, double>? ExplorerFilesDropped;
    // The drag-effect catalog is assembly-internal, so its event must not
    // expose an internal type through this public Avalonia control.
    internal event Action<TimelineClip, TimelineEffectDefinition, double>? EffectDropped;
    public event Action<int, bool>? TrackMuteChanged;
    public event Action<int, bool>? TrackSoloChanged;
    public event Action<int, bool>? TrackLockChanged;
    public event Action<int, bool>? TrackTargetChanged;
    public event Action<int, bool>? TrackSyncLockChanged;
    public event Action<TimelineMarker>? MarkerEditRequested;
    public event Action<string, double>? SequenceClipOpened;
    public event Action<string>? EditRejected;
    public event Action<string>? ContextCommand;

    public TimelineView()
    {
        ClipToBounds = true;
        Focusable = true;
        _borderPen = new Pen(_border);
        _selectedClipPen = new Pen(_selectionBrush, 2);
        _fadeLinePen = new Pen(_fadeHandleBrush, 1.2);
        _effectDropPen = new Pen(_fadeHandleBrush, 3);
        _overlayLayer = new OverlayLayer(this);
        VisualChildren.Add(_overlayLayer);
        _topLayer = new TopLayer(this);
        VisualChildren.Add(_topLayer);
        MinHeight = RulerHeight + TrackHeight * TrackCount;
        DragDrop.SetAllowDrop(this, true);
        DragDrop.AddDragOverHandler(this, TimelineDragOver);
        DragDrop.AddDragLeaveHandler(this, (_, _) =>
        {
            ResetDropPreview();
            SetEffectDropHighlight(null);
        });
        DragDrop.AddDropHandler(this, TimelineDrop);
        DoubleTapped += (_, e) =>
        {
            var point = e.GetPosition(this);
            if (FindMarker(point) is { } marker)
            {
                MarkerEditRequested?.Invoke(marker);
                e.Handled = true;
                return;
            }
            if (Project is null || point.X < HeaderWidth ||
                point.Y < RulerHeight ||
                point.Y >= RulerHeight + TrackCount * TrackHeight) return;
            var track = (int)((point.Y - RulerHeight) / TrackHeight);
            var clip = ClipIndex.Hit(track, TimeAt(point.X));
            if (clip is { SourceSequenceId: { Length: > 0 } sourceId })
            {
                // Open the corresponding source frame, not merely the
                // last position previously viewed inside that sequence.
                var sourceTime = Math.Max(0, clip.SourceIn +
                    TimeAt(point.X) - clip.Start);
                SequenceClipOpened?.Invoke(sourceId, sourceTime);
                e.Handled = true;
            }
        };
    }

    private double Pps => Project?.ZoomPixelsPerSecond ?? 24;
    private double TimeAt(double x) => Math.Max(0, (x - HeaderWidth) / Pps);
    private double XAt(double seconds) => HeaderWidth + seconds * Pps;
    public double XForTime(double seconds) => XAt(seconds);

    public void SetViewport(double horizontalOffset, double viewportWidth,
        double verticalOffset = 0, double viewportHeight = double.PositiveInfinity)
    {
        var left = Math.Max(0, horizontalOffset);
        var width = viewportWidth > 1 ? viewportWidth : 1200;
        var top = Math.Max(0, verticalOffset);
        var height = viewportHeight > 1 ? viewportHeight : double.PositiveInfinity;
        if (Math.Abs(left - _viewportLeft) < .5 &&
            Math.Abs(width - _viewportWidth) < .5 &&
            Math.Abs(top - _viewportTop) < .5 &&
            (height == _viewportHeight || Math.Abs(height - _viewportHeight) < .5)) return;
        _viewportLeft = left;
        _viewportWidth = width;
        _viewportTop = top;
        _viewportHeight = height;
        InvalidateVisual();
    }

    private void UpdateExtent()
    {
        if (Project is null) return;
        MinHeight = RulerHeight + TrackHeight * TrackCount;
        var last = Math.Max(
            ClipIndex.EndTime(),
            Project.Markers.Select(m => m.Time).DefaultIfEmpty(0).Max());
        // Extend the scrollable timeline beyond 75 seconds and beyond the
        // last clip, without asking Render to decode offscreen content.
        Width = Math.Min(TimelineZoom.MaxTimelineWidth, Math.Max(1800,
            HeaderWidth + Math.Max(75, last + 15) * Pps + 80));
    }

    public override void Render(DrawingContext context)
    {
        using var measurement = RendererProfiler.Measure("Timeline ruler render recording ms");
        base.Render(context);
        context.FillRectangle(_bg, new Rect(Bounds.Size));
        if (Project is null) return;
        context.FillRectangle(_header, new Rect(0, 0, Bounds.Width, RulerHeight));
        var viewLeft = Math.Max(HeaderWidth, _viewportLeft);
        var viewRight = Math.Min(Bounds.Width, _viewportLeft + _viewportWidth + 100);
        DrawRuler(context, viewLeft, viewRight);
        // Thin coloured render-status bar below the time ruler: cached,
        // rendering, queued or failed tiles. Only paint the visible viewport.
        foreach (var tile in PreviewCacheRanges)
        {
            var x0 = Math.Max(HeaderWidth, XAt(tile.Start));
            var x1 = Math.Min(Bounds.Width, XAt(tile.End));
            if (x1 <= viewLeft || x0 >= viewRight || x1 <= x0) continue;
            var brush = tile.State switch
            {
                PreviewCacheState.Ready => _cacheReady,
                PreviewCacheState.Rendering => _cacheRendering,
                PreviewCacheState.Failed => _cacheFailed,
                _ => _cacheQueued
            };
            context.FillRectangle(brush,
                new Rect(x0, RulerHeight - 5, Math.Max(1, x1 - x0), 4));
        }
    }

    private void RenderTrackLane(DrawingContext context, int i)
    {
        if (Project is null || i >= TrackCount) return;
        using var measurement = RendererProfiler.Measure("Timeline lane render recording ms");
        var viewLeft = Math.Max(HeaderWidth, _viewportLeft);
        var viewRight = Math.Min(Bounds.Width, _viewportLeft + _viewportWidth + 100);
        var headerY = RulerHeight + i * TrackHeight;
        context.FillRectangle(i % 2 == 0 ? _evenTrack : _bg, new Rect(0, headerY, Bounds.Width, TrackHeight));
        context.FillRectangle(_header, new Rect(0, headerY, HeaderWidth - 1, TrackHeight - 1));
        context.DrawLine(_borderPen, new Point(0, headerY + TrackHeight), new Point(Bounds.Width, headerY + TrackHeight));
        var definition = Project.Tracks[i];
        var name = definition.Name;
        Label(context, name.Length > 18 ? name[..17] + "…" : name,
            11, headerY + 13, 11,
            definition.Visible ? _text : _muted);
        if (!string.IsNullOrWhiteSpace(definition.GroupId))
            Label(context, "◧ " + (definition.GroupId.Length > 11
                ? definition.GroupId[..11] : definition.GroupId),
                11, headerY + 25, 9, _muted);
        if (definition.Kind == TimelineTrackKind.Video && !definition.Visible)
            Label(context, "HIDDEN", 77, headerY + 14, 9, _playhead);
        // M/S are real hit-tested track controls, not decorative symbols.
        var strip = Project.AudioTracks[i];
        DrawTrackHeaderButton(context, headerY, 0, "M", strip.Mute, _playhead);
        DrawTrackHeaderButton(context, headerY, 1, "S", strip.Solo, _greenTop);
        DrawTrackHeaderButton(context, headerY, 2, Project.LockedTracks[i] ? "X" : "L",
            Project.LockedTracks[i], _lockActive);
        DrawTrackHeaderButton(context, headerY, 3, "T", definition.Targeted, _greenTop);
        DrawTrackHeaderButton(context, headerY, 4, "SY", definition.SyncLocked, _greenTop);

        using (context.PushClip(new Rect(HeaderWidth, RulerHeight + i * TrackHeight,
            Math.Max(0, Bounds.Width - HeaderWidth), TrackHeight)))
        {
            var mediaById = TimelineMediaLookup.For(Project.Media);
            var visible = ClipIndex.Visible(TimeAt(viewLeft), TimeAt(viewRight), i);
            foreach (var clip in visible)
            {
                var x = XAt(clip.Start);
                var endX = XAt(clip.Start + clip.Duration);
                if (endX < viewLeft || x > viewRight) continue;
                var y = RulerHeight + clip.TrackIndex * TrackHeight + 7;
                var w = Math.Max(2, clip.Duration * Pps);
                var rect = new Rect(x, y, w, TrackHeight - 14);
                var nested = !string.IsNullOrEmpty(clip.SourceSequenceId);
                context.DrawRectangle(clip.IsAdjustmentLayer ?
                        _adjustmentClip : nested ? _nestedClip :
                        clip.IsAudio ? _green : _blue,
                    _selected.Contains(clip.Id) ? _selectedClipPen : _borderPen, rect, 5, 5);

                var asset = clip.MediaId is { } mediaId &&
                    mediaById.TryGetValue(mediaId, out var found) ? found : null;
                // Filmstrips and waveforms are clipped to their owning clip.
                // The bitmap cache only receives source-time chunks that
                // intersect the horizontal ScrollViewer viewport.
                if (asset is not null && !asset.IsMissing && MediaCache is not null)
                {
                    using (context.PushClip(new Rect(x + 1, y + 4,
                        Math.Max(0, w - 2), TrackHeight - 19)))
                    {
                        if (!clip.IsAudio && asset.HasVideo)
                        {
                            switch (ThumbnailMode)
                            {
                                case TimelineThumbnailMode.FirstFrame:
                                    DrawFirstThumbnail(context, clip, asset, y, viewLeft, viewRight);
                                    break;
                                case TimelineThumbnailMode.Filmstrip:
                                    DrawFilmstrip(context, clip, asset, y, viewLeft, viewRight);
                                    break;
                                // None: do not schedule any thumbnail decoding.
                            }
                        }
                        if (asset.HasAudio)
                            DrawWaveform(context, clip, asset, y,
                                viewLeft, viewRight, clip.IsAudio);
                    }
                }

                context.FillRectangle(_titleBackdrop,
                    new Rect(x + 1, y + 4, Math.Max(0, w - 2), 18));
                context.FillRectangle(clip.IsAudio ? _greenTop : _blueTop,
                    new Rect(x, y, w, 4));

                var fadeIn = clip.IsAudio ? clip.AudioFadeIn : clip.VideoFadeIn;
                var fadeOut = clip.IsAudio ? clip.AudioFadeOut : clip.VideoFadeOut;
                var transitionActive = clip.IsAudio
                    ? clip.AudioTransition != AudioTransitionKind.None
                    : clip.VideoTransition != VideoTransitionKind.None;
                if (transitionActive)
                {
                    if (fadeIn > 0)
                    {
                        var incomingWidth = Math.Min(w, fadeIn * Pps);
                        context.FillRectangle(_fadeBrush,
                            new Rect(x, y + 22, incomingWidth, TrackHeight - 36));
                        context.DrawLine(_fadeLinePen,
                            new Point(x, y + TrackHeight - 16),
                            new Point(x + incomingWidth, y + 22));
                    }
                    if (fadeOut > 0)
                    {
                        var outgoingWidth = Math.Min(w, fadeOut * Pps);
                        context.FillRectangle(_fadeBrush,
                            new Rect(x + w - outgoingWidth, y + 22,
                                outgoingWidth, TrackHeight - 36));
                        context.DrawLine(_fadeLinePen,
                            new Point(x + w - outgoingWidth, y + 22),
                            new Point(x + w, y + TrackHeight - 16));
                    }
                }
                // The inspector's active property decides which keyframe
                // lane is editable. Diamonds stay large enough to grab at
                // the default 24px/second zoom.
                foreach (var keyframe in clip.Keyframes.Where(k =>
                    k.Property == ActiveKeyframeProperty))
                {
                    var keyframeX = XAt(clip.Start + keyframe.Time);
                    if (keyframeX < viewLeft || keyframeX > viewRight) continue;
                    var markerY = y + TrackHeight - 25;
                    context.DrawGeometry(_keyframeBrush, _borderPen, KeyframeDiamond(keyframeX, markerY));
                }

                if (_selected.Contains(clip.Id) && w >= 28)
                {
                    // Grab near the top third to adjust fade length. The
                    // middle of either clip edge remains the trim handle.
                    var handleY = y + 25;
                    var incomingX = x + (transitionActive ? fadeIn : 0) * Pps;
                    var outgoingX = x + w - (transitionActive ? fadeOut : 0) * Pps;
                    context.FillRectangle(_fadeHandleBrush,
                        new Rect(incomingX - 4, handleY - 4, 8, 8));
                    context.FillRectangle(_fadeHandleBrush,
                        new Rect(outgoingX - 4, handleY - 4, 8, 8));
                }

                if (w > 42)
                {
                    var label = clip.IsAdjustmentLayer ? "◆  ADJUSTMENT  " +
                            (clip.EffectStack.Count > 0
                                ? clip.EffectStack.Count + " FX" : "BASE LOOK") :
                        nested ? "▣  " +
                        (Project.Sequences.FirstOrDefault(seq =>
                            seq.Id == clip.SourceSequenceId)?.Name ?? clip.Name) :
                        clip.Title is { } graphic
                            ? "T  " + graphic.Text.Split('\n')[0]
                            : clip.Name;
                    var speedTag = clip.TimeRemap.Enabled
                        ? clip.TimeRemap.Freeze ? "  ▌▌" :
                          clip.TimeRemap.Reverse ? "  ◀ " +
                            (clip.TimeRemap.IsVariable ? "Ramp" :
                                clip.TimeRemap.SpeedAt(0).ToString("0.#") + "×") :
                          "  ▶ " + (clip.TimeRemap.IsVariable ? "Ramp" :
                                clip.TimeRemap.SpeedAt(0).ToString("0.#") + "×")
                        : "";
                    var title = label.Length > 24 ? label[..21] + "…" : label;
                    var offset = ClipIndex.SyncOffset(clip, Project.FrameRate);
                    var syncTag = offset != 0 ? $"  [{offset:+#;-#}f]" : "";
                    Label(context, title + speedTag + syncTag, x + 8, y + 6, 11,
                        syncTag.Length > 0 ? Brushes.Orange : Brushes.White);
                    if (asset is { IsMissing: true })
                        Label(context, "SOURCE OFFLINE", x + 8, y + 31, 10, _waveBright);
                    else if (asset is null && !string.IsNullOrEmpty(clip.MediaId))
                        Label(context, "SOURCE MISSING", x + 8, y + 31, 10, _waveBright);
                    else if (nested && w > 76)
                        Label(context, "NESTED SEQUENCE  •  DOUBLE-CLICK TO OPEN",
                            x + 8, y + 31, 9, Brushes.White);
                    else if (!clip.IsAudio && (w > 76 || asset is null))
                    {
                        var fx = Math.Abs(clip.RotationDegrees) > .001 ||
                                 Math.Abs(clip.Zoom - 1) > .001 ||
                                 Math.Abs(clip.PositionX) > .001 ||
                                 Math.Abs(clip.PositionY) > .001 ||
                                 Math.Abs(clip.VolumeDb) > .001 ||
                                 clip.EffectPreset != ClipEffectPreset.None ||
                                 clip.Opacity < .999 ||
                                 clip.BlendMode != ClipBlendMode.Normal ||
                                 clip.Keyframes.Count > 0 ||
                                 (transitionActive || clip.Grade is { IsNeutral: false }) ||
                                 clip.EffectStack.Any(effect => effect.Enabled) ? "  •  FX" : "";
                        var transitionTag =
                            transitionActive && w > 156
                                ? "  •  " + ProfessionalTransitionLibrary.Label(
                                    clip.VideoTransition)
                                : "";
                        Label(context, $"{clip.Duration:0.0}s{fx}{transitionTag}",
                            x + 8, y + 32, 9, Brushes.White);
                    }
                }

                if (_selected.Contains(clip.Id) && w >= 20)
                {
                    // Draw trim handles last so they remain legible on frames.
                    context.FillRectangle(_selectionBrush, new Rect(x, y + 10, 3, TrackHeight - 34));
                    context.FillRectangle(_selectionBrush, new Rect(x + w - 3, y + 10, 3, TrackHeight - 34));
                }

                if (_effectDropClipId == clip.Id)
                {
                    // The target is the *clip*, not an empty track/timestamp.
                    // Outline it without covering its image or title.
                    context.DrawRectangle(null, _effectDropPen, rect, 5, 5);
                }
            }
        }
    }

    private void RenderTimelineOverlay(DrawingContext context)
    {
        if (Project is null) return;
        var viewLeft = Math.Max(HeaderWidth, _viewportLeft);
        var viewRight = Math.Min(Bounds.Width, _viewportLeft + _viewportWidth + 100);

        // Outline the destination without obscuring clips already on the track.
        if (_dropTrack >= 0)
        {
            var x = XAt(_dropTime);
            var y = RulerHeight + _dropTrack * TrackHeight + 7;
            var width = Math.Max(4, Math.Min(_dropDuration * Pps, Math.Max(4, Bounds.Width - x)));
            using (context.PushClip(new Rect(HeaderWidth, RulerHeight, Math.Max(0, Bounds.Width - HeaderWidth), TrackHeight * TrackCount)))
            {
                context.DrawRectangle(null, new Pen(_blueTop, 2),
                    new Rect(x, y, width, TrackHeight - 14), 5, 5);
                context.DrawLine(new Pen(_blueTop, 2), new Point(x, 0), new Point(x, Bounds.Height));
            }
            Label(context, $"DROP  {TimeSpan.FromSeconds(_dropTime):mm\\:ss\\.ff}",
                Math.Clamp(x + 6, HeaderWidth + 5, Math.Max(HeaderWidth + 5, Bounds.Width - 130)),
                6, 10, _blueTop);
        }

        if (_snapGuideTime is { } guide)
        {
            var gx = XAt(guide);
            context.DrawLine(new Pen(_blueTop, 1), new Point(gx, 0), new Point(gx, Bounds.Height));
        }

        DrawMarkers(context, viewLeft, viewRight);
        DrawReviewPins(context, viewLeft, viewRight);

    }

    private double MediaDistance(double from, double to, double left, double right)
    {
        var focus = XAt(Project?.PlayheadSeconds ?? 0);
        if (focus < left || focus > right) focus = (left + right) / 2;
        return Math.Abs(focus - Math.Clamp(focus, from, Math.Max(from, to)));
    }

    private void DrawFirstThumbnail(DrawingContext context, TimelineClip clip,
        MediaAsset asset, double clipY, double viewportLeft, double viewportRight)
    {
        if (MediaCache is null) return;
        var clipX = XAt(clip.Start);
        var clipWidth = clip.Duration * Pps;
        // The thumbnail belongs to the clip START, not the left edge of
        // the current viewport. Never launch a decode just because the
        // middle of a long clip is visible.
        if (clipX < viewportLeft || clipX >= viewportRight || clipWidth < 2)
            return;
        MediaCache.SetRequestPriority(MediaDistance(clipX, clipX, viewportLeft, viewportRight));
        var thumbnail = MediaCache.GetVideoFrame(
            asset, clip.SourceIn, ProxyVideoLookup?.Invoke(asset));
        if (thumbnail is null) return;
        var height = TrackHeight - 21;
        var width = Math.Min(clipWidth - 2,
            height * TimelineMediaDecoder.ThumbnailWidth /
            (double)TimelineMediaDecoder.ThumbnailHeight);
        if (width <= 0) return;
        context.DrawImage(thumbnail,
            new Rect(0, 0, TimelineMediaDecoder.ThumbnailWidth,
                TimelineMediaDecoder.ThumbnailHeight),
            new Rect(clipX + 1, clipY + 5, width, height));
    }

    private void DrawFilmstrip(DrawingContext context, TimelineClip clip,
        MediaAsset asset, double clipY, double viewportLeft, double viewportRight)
    {
        if (MediaCache is null) return;
        var clipX = XAt(clip.Start);
        var visibleFrom = Math.Max(clipX, viewportLeft);
        var visibleTo = Math.Min(XAt(clip.Start + clip.Duration), viewportRight);
        if (visibleTo <= visibleFrom) return;

        if (clip.TimeRemap.Enabled)
        {
            // Sample retimed footage in TIMELINE order. Source chunks can run
            // backwards or stand still, so source-tile iteration is not valid.
            var seconds = (visibleTo - visibleFrom) / Pps;
            var step = Math.Max(.75, seconds / 64);
            var sourceRect = new Rect(0, 0,
                TimelineMediaDecoder.ThumbnailWidth,
                TimelineMediaDecoder.ThumbnailHeight);
            var proxy = ProxyVideoLookup?.Invoke(asset);
            for (var t = (visibleFrom - clipX) / Pps;
                 t < (visibleTo - clipX) / Pps; t += step)
            {
                var sourceTime = clip.SourceAt(t);
                var tileX = clipX + t * Pps;
                MediaCache.SetRequestPriority(MediaDistance(tileX,
                    Math.Min(visibleTo, tileX + step * Pps), viewportLeft, viewportRight));
                var tile = MediaCache.GetVideoFrame(asset,
                    Math.Clamp(sourceTime, 0,
                        Math.Max(0, asset.DurationSeconds - .001)), proxy);
                if (tile is null) continue;
                var width = Math.Min(step * Pps, visibleTo -
                    (clipX + t * Pps));
                if (width > 0)
                    context.DrawImage(tile, sourceRect,
                        new Rect(clipX + t * Pps, clipY + 5,
                            width, TrackHeight - 21));
            }
            return;
        }
        // A thumbnail corresponds to each one-second window of original media
        // time, not timeline time. Trims and splits therefore never reset the
        // source image to the first frame.
        var sourceFirst = clip.SourceIn + (visibleFrom - clipX) / Pps;
        var sourceLast = clip.SourceIn + (visibleTo - clipX) / Pps;
        var firstTile = Math.Max(0, (int)Math.Floor(sourceFirst));
        var lastTile = Math.Min((int)Math.Ceiling(asset.DurationSeconds),
            (int)Math.Ceiling(sourceLast));
        var inputRect = new Rect(0, 0, TimelineMediaDecoder.ThumbnailWidth,
            TimelineMediaDecoder.ThumbnailHeight);
        var proxyPath = ProxyVideoLookup?.Invoke(asset);
        for (var tile = firstTile; tile < lastTile; tile++)
        {
            var chunk = tile / TimelineMediaDecoder.ThumbnailsPerChunk;
            var chunkFrom = Math.Max(visibleFrom, XAt(clip.Start + chunk *
                TimelineMediaDecoder.VideoChunkSeconds - clip.SourceIn));
            var chunkTo = Math.Min(visibleTo, XAt(clip.Start + (chunk + 1) *
                TimelineMediaDecoder.VideoChunkSeconds - clip.SourceIn));
            MediaCache.SetRequestPriority(MediaDistance(chunkFrom, chunkTo, viewportLeft, viewportRight));
            var frames = MediaCache.GetVideo(asset, chunk, proxyPath);
            var index = tile % TimelineMediaDecoder.ThumbnailsPerChunk;
            if (frames is null || index >= frames.Count) continue;

            var sampleFrom = Math.Max(clip.SourceIn, tile);
            var sampleTo = Math.Min(clip.SourceIn + clip.Duration, tile + 1.0);
            if (sampleTo <= sampleFrom) continue;
            var x = XAt(clip.Start + sampleFrom - clip.SourceIn);
            var width = (sampleTo - sampleFrom) * Pps;
            context.DrawImage(frames[index], inputRect,
                new Rect(x, clipY + 5, width, TrackHeight - 21));
        }
    }

    private void DrawWaveform(DrawingContext context, TimelineClip clip,
        MediaAsset asset, double clipY, double viewportLeft, double viewportRight,
        bool audioTrack)
    {
        if (MediaCache is null) return;
        var clipX = XAt(clip.Start);
        var fromX = Math.Max(viewportLeft, clipX + 3);
        var toX = Math.Min(viewportRight, clipX + clip.Duration * Pps - 3);
        if (toX <= fromX) return;

        var center = audioTrack ? clipY + 35 : clipY + 42;
        var availableHeight = audioTrack ? 13.5 : 5.5;
        var gain = Math.Pow(10, Math.Clamp(clip.VolumeDb, -60, 12) / 20);
        var pen = new Pen(audioTrack ? _waveBright : _waveOnVideo,
            audioTrack ? 1.5 : 1.0);
        // Quiet/silent media should read as a flat centreline, not as a
        // synthetic pattern. Measured peaks are drawn over this guide.
        if (audioTrack)
            context.DrawLine(new Pen(_greenTop, .6),
                new Point(fromX, center), new Point(toX, center));
        // Decode only visible source chunks. Max-pooling across each pixel
        // footprint preserves narrow transients when zoomed out (also for
        // monotonic reverse/ramped source mappings). One path per clip
        // replaces hundreds of independent drawing commands.
        var chunks = new Dictionary<int, (WaveformPeakPyramid? Peaks, double Priority)>();
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            for (var x = Math.Ceiling(fromX / 2) * 2; x < toX; x += 2)
            {
                var sourceA = clip.SourceAt((x - clipX) / Pps);
                var sourceB = clip.SourceAt((Math.Min(toX, x + 2) - clipX) / Pps);
                var low = Math.Max(0, Math.Min(sourceA, sourceB));
                var high = Math.Min(asset.DurationSeconds, Math.Max(sourceA, sourceB));
                if (!double.IsFinite(low) || !double.IsFinite(high) ||
                    low > high || low >= asset.DurationSeconds) continue;
                var first = (int)Math.Floor(low / TimelineMediaDecoder.WaveformChunkSeconds);
                var last = (int)Math.Floor(high / TimelineMediaDecoder.WaveformChunkSeconds);
                var peak = 0f;
                var measured = false;
                for (var chunk = first; chunk <= last; chunk++)
                {
                    var origin = chunk * (double)TimelineMediaDecoder.WaveformChunkSeconds;
                    if (origin >= asset.DurationSeconds) break;
                    var distance = !clip.TimeRemap.Enabled
                        ? MediaDistance(Math.Max(fromX, XAt(clip.Start + origin - clip.SourceIn)),
                            Math.Min(toX, XAt(clip.Start + origin + TimelineMediaDecoder.WaveformChunkSeconds - clip.SourceIn)),
                            viewportLeft, viewportRight)
                        : MediaDistance(x, Math.Min(toX, x + 2), viewportLeft, viewportRight);
                    if (!chunks.TryGetValue(chunk, out var requested) || distance < requested.Priority)
                    {
                        MediaCache.SetRequestPriority(distance);
                        requested = (MediaCache.GetAudioPyramid(asset, chunk), distance);
                        chunks[chunk] = requested;
                    }
                    var peaks = requested.Peaks;
                    if (peaks is null || peaks.Count == 0) continue;
                    var begin = (int)Math.Floor(Math.Max(0, low - origin) *
                        TimelineMediaDecoder.PeaksPerSecond);
                    var end = (int)Math.Floor(Math.Max(0, high - origin) *
                        TimelineMediaDecoder.PeaksPerSecond);
                    if (begin >= peaks.Count) continue;
                    peak = Math.Max(peak, peaks.Max(begin, end));
                    measured = true;
                }
                if (!measured) continue;
                var height = Math.Pow(Math.Clamp(peak * gain, 0, 1), 0.65) * availableHeight;
                path.BeginFigure(new Point(x, center - height), isFilled: false);
                path.LineTo(new Point(x, center + height));
                path.EndFigure(isClosed: false);
            }
        }
        context.DrawGeometry(null, pen, geometry);
    }

    private static readonly double[] RulerSecondSteps =
        { 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800, 3600 };
    private static readonly int[] RulerFrameSteps = { 1, 2, 5, 10 };

    /// <summary>
    /// Ruler labels adapt to the zoom: whole seconds when zoomed out, and
    /// sequence timecode on frame boundaries (with per-frame ticks) when a
    /// second is wider than the viewport can label comfortably.
    /// </summary>
    private void DrawRuler(DrawingContext context, double viewLeft, double viewRight)
    {
        var settings = Project!.SequenceSettings;
        var frame = 1.0 / Math.Max(1, settings.FrameRate.Value);
        var step = RulerSecondSteps[^1];
        var frameLabels = false;
        foreach (var frames in RulerFrameSteps)
            if (frames * frame < 1 && frames * frame * Pps >= 95)
            {
                step = frames * frame;
                frameLabels = true;
                break;
            }
        if (!frameLabels)
            step = RulerSecondSteps.FirstOrDefault(s => s * Pps >= 60, RulerSecondSteps[^1]);

        var lastTime = TimeAt(viewRight);
        if (frameLabels && frame * Pps >= 6)
        {
            var minorPen = new Pen(_muted, 1);
            for (var k = (long)Math.Floor(TimeAt(viewLeft) / frame); k * frame <= lastTime; k++)
            {
                var x = XAt(k * frame);
                context.DrawLine(minorPen, new Point(x, 29), new Point(x, RulerHeight));
            }
        }
        var gridPen = new Pen(_border, 1);
        var tickPen = new Pen(_muted, 1);
        for (var k = (long)Math.Max(0, Math.Floor(TimeAt(viewLeft) / step)); ; k++)
        {
            var t = k * step;
            if (t > lastTime + step) break;
            var x = XAt(t);
            context.DrawLine(gridPen, new Point(x, RulerHeight), new Point(x, Bounds.Height));
            context.DrawLine(tickPen, new Point(x, 24), new Point(x, RulerHeight));
            string text;
            if (frameLabels)
            {
                text = SequenceTimecode.Format(t, settings);
                if (text.StartsWith("00:", StringComparison.Ordinal)) text = text[3..];
            }
            else
                text = t >= 3600
                    ? TimeSpan.FromSeconds(t).ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
                    : TimeSpan.FromSeconds(t).ToString(@"mm\:ss", CultureInfo.InvariantCulture);
            Label(context, text, x + 5, 6, 11, _muted);
        }
    }

    private void Label(DrawingContext dc, string s, double x, double y, double size, IBrush color)
    {
        var key = (s, size, color);
        if (!_labels.TryGetValue(key, out var text))
        {
            if (_labels.Count >= MaxLabels) _labels.Clear();
            text = new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                _labelTypeface, size, color);
            _labels.Add(key, text);
        }
        dc.DrawText(text, new Point(x, y));
    }

    private bool TryGetDropLocation(DragEventArgs e, out int track, out double time)
    {
        track = -1;
        time = 0;
        if (Project is null) return false;
        var position = e.GetPosition(this);
        if (position.X < HeaderWidth || position.X > Bounds.Width ||
            position.Y < RulerHeight || position.Y >= RulerHeight + TrackHeight * TrackCount)
            return false;
        track = (int)((position.Y - RulerHeight) / TrackHeight);
        if (Project.LockedTracks[track]) return false;
        time = TimelineEditing.Quantize(Project, TimeAt(position.X));
        return true;
    }

    private bool TryGetMediaDrop(DragEventArgs e, out MediaAsset asset, out int track, out double time)
    {
        asset = null!;
        if (!TryGetDropLocation(e, out track, out time) || Project is null)
            return false;
        var draggedId = e.DataTransfer.TryGetValue(MediaDragData.AssetId);
        var dragged = Project.Media.FirstOrDefault(m => m.Id == draggedId);
        if (dragged is null ||
            (Project.IsVideoTrack(track) ? !dragged.HasVideo : !dragged.HasAudio))
            return false;
        if (Project.IsVideoTrack(track) && dragged.HasAudio &&
            Project.LockedTracks[Project.LinkedAudioTrackForVideo(track)]) return false;
        asset = dragged;
        return true;
    }

    private bool TryGetExplorerFileDrop(DragEventArgs e, out string[] paths,
        out int track, out double time)
    {
        // Read Windows Explorer's real file list; do not assume that it has
        // the app-specific media-ID drag payload used by the Media Bin.
        paths = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>()
            .Select(file => file.TryGetLocalPath())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray() ?? Array.Empty<string>();
        if (!TryGetDropLocation(e, out track, out time)) return false;
        // C# disallows capturing an out parameter in a LINQ expression.
        var destinationTrack = track;
        return paths.Any(path => MediaFileTypes.CanPlaceOnTrack(path,
            Project!.IsVideoTrack(destinationTrack)));
    }

    /// <summary>
    /// Effects are applied to the topmost clip actually under the cursor.
    /// Unlike media drops, they cannot create clips in empty gaps and must
    /// respect both video/audio compatibility and track locks.
    /// </summary>
    private (TimelineEffectDefinition Effect, TimelineClip Clip, double Time)?
        TryGetEffectDrop(DragEventArgs e)
    {
        if (Project is null) return null;
        var id = e.DataTransfer.TryGetValue(TimelineEffectDragData.EffectId);
        var effect = TimelineEffectsCatalog.Find(id);
        if (effect is null) return null;
        var pointer = e.GetPosition(this);
        if (pointer.X < HeaderWidth || pointer.X > Bounds.Width ||
            pointer.Y < RulerHeight ||
            pointer.Y >= RulerHeight + TrackHeight * TrackCount)
            return null;

        var track = (int)((pointer.Y - RulerHeight) / TrackHeight);
        if (Project.LockedTracks[track]) return null;
        var clip = ClipIndex.Hit(track, TimeAt(pointer.X));
        if (clip is null || !effect.CanApply(clip)) return null;
        return (effect, clip, TimeAt(pointer.X));
    }

    private void SetEffectDropHighlight(string? clipId)
    {
        if (_effectDropClipId == clipId) return;
        _effectDropClipId = clipId;
        InvalidateVisual();
    }

    private void TimelineDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.Contains(TimelineEffectDragData.EffectId))
        {
            // Do not reuse the existing insertion outline: effects replace
            // or update properties on a target clip, not timeline geometry.
            ResetDropPreview();
            var effectTarget = TryGetEffectDrop(e);
            SetEffectDropHighlight(effectTarget?.Clip.Id);
            e.DragEffects = effectTarget is null ?
                DragDropEffects.None : DragDropEffects.Copy;
            e.Handled = true;
            return;
        }

        SetEffectDropHighlight(null);
        if (e.DataTransfer.Contains(DataFormat.File))
        {
            if (TryGetExplorerFileDrop(e, out var explorerPaths,
                    out var explorerTrack, out var explorerTime))
            {
                e.DragEffects = DragDropEffects.Copy;
                // Duration is unknown until ffprobe completes. Show a
                // five-second placeholder (the still-image default).
                var first = explorerPaths.First(path =>
                    MediaFileTypes.CanPlaceOnTrack(path,
                        Project!.IsVideoTrack(explorerTrack)));
                var imported = Project?.Media.FirstOrDefault(asset =>
                    string.Equals(asset.FilePath, first, StringComparison.OrdinalIgnoreCase));
                var duration = imported is null ? 5 :
                    imported.IsStillImage ? 5 : imported.DurationSeconds;
                if (_dropTrack != explorerTrack || _dropTime != explorerTime ||
                    _dropDuration != duration)
                {
                    _dropTrack = explorerTrack;
                    _dropTime = explorerTime;
                    _dropDuration = duration;
                    InvalidateVisual();
                }
            }
            else
            {
                e.DragEffects = DragDropEffects.None;
                ResetDropPreview();
            }
            // Consume the routed event so MainWindow doesn't highlight the
            // Media Bin or intercept a timeline-targeted Explorer drop.
            e.Handled = true;
            return;
        }
        if (!e.DataTransfer.Contains(MediaDragData.AssetId)) return;
        if (TryGetMediaDrop(e, out var asset, out var track, out var time))
        {
            e.DragEffects = DragDropEffects.Copy;
            if (_dropTrack != track || _dropTime != time || _dropDuration != asset.DurationSeconds)
            {
                _dropTrack = track;
                _dropTime = time;
                _dropDuration = asset.DurationSeconds;
                InvalidateVisual();
            }
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
            ResetDropPreview();
        }
        e.Handled = true;
    }

    private void TimelineDrop(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.Contains(TimelineEffectDragData.EffectId))
        {
            var effectTarget = TryGetEffectDrop(e);
            SetEffectDropHighlight(null);
            ResetDropPreview();
            e.Handled = true;
            e.DragEffects = effectTarget is null ?
                DragDropEffects.None : DragDropEffects.Copy;
            if (effectTarget is { } target)
            {
                SelectClips(new[] { target.Clip.Id }, target.Clip.Id);
                EffectDropped?.Invoke(target.Clip, target.Effect, target.Time);
            }
            else EditRejected?.Invoke(
                "Drop the effect onto an unlocked compatible video/audio clip.");
            return;
        }

        if (e.DataTransfer.Contains(DataFormat.File))
        {
            // Resolve paths during the synchronous drop event; Avalonia's
            // IDataTransfer is not valid once this callback returns.
            var explorerValid = TryGetExplorerFileDrop(e, out var explorerPaths,
                out var explorerTrack, out var explorerTime);
            ResetDropPreview();
            e.DragEffects = explorerValid ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
            if (explorerValid)
                ExplorerFilesDropped?.Invoke(explorerPaths, explorerTrack, explorerTime);
            else EditRejected?.Invoke("Drop a supported media file onto an unlocked, compatible timeline track.");
            return;
        }
        if (!e.DataTransfer.Contains(MediaDragData.AssetId)) return;
        var valid = TryGetMediaDrop(e, out var asset, out var track, out var time);
        ResetDropPreview();
        if (!valid || Project is null)
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            return;
        }
        MediaDropStarting?.Invoke();
        var clip = Project.AddLinkedToTimeline(asset, track, time);
        SelectClips(new[] { clip.Id }, clip.Id);
        MediaDropped?.Invoke(clip);
        InvalidateVisual();
        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void ResetDropPreview()
    {
        if (_dropTrack < 0) return;
        _dropTrack = -1;
        _dropDuration = 0;
        InvalidateVisual();
    }

    private IReadOnlyList<TimelineClip> Linked(TimelineClip clip) =>
        Project is null ? Array.Empty<TimelineClip>() :
            TimelineEditing.WithLinkedClips(Project, new[] { clip.Id });

    private void SelectClick(TimelineClip clip, KeyModifiers modifiers)
    {
        if (Project is null) return;
        if ((modifiers & KeyModifiers.Control) != 0)
        {
            var linked = Linked(clip);
            var remove = _selected.Contains(clip.Id);
            foreach (var item in linked)
            {
                if (remove) _selected.Remove(item.Id);
                else _selected.Add(item.Id);
            }
            SelectedClipId = _selected.Contains(clip.Id) ? clip.Id :
                _selected.FirstOrDefault();
        }
        else if ((modifiers & KeyModifiers.Shift) != 0 &&
                 SelectedClipId is { } selectedId)
        {
            var anchor = Project.Clips.FirstOrDefault(c => c.Id == selectedId);
            if (anchor is not null)
            {
                var left = Math.Min(anchor.Start, clip.Start);
                var right = Math.Max(anchor.Start, clip.Start);
                var range = Project.Clips.Where(c => c.TrackIndex == clip.TrackIndex &&
                    c.Start >= left && c.Start <= right).Select(c => c.Id);
                foreach (var item in TimelineEditing.WithLinkedClips(Project, range))
                    _selected.Add(item.Id);
                SelectedClipId = clip.Id;
            }
        }
        else if (!_selected.Contains(clip.Id))
        {
            _selected.Clear();
            foreach (var item in Linked(clip)) _selected.Add(item.Id);
            SelectedClipId = clip.Id;
        }
        else
        {
            SelectedClipId = clip.Id;
        }
        SelectionChanged?.Invoke();
        InvalidateVisual();
    }

    private ClipKeyframe? HitKeyframe(TimelineClip clip, Point pointer)
    {
        var markerY = RulerHeight + clip.TrackIndex * TrackHeight + 7 +
            TrackHeight - 25;
        if (Math.Abs(pointer.Y - markerY) > 8) return null;
        return clip.Keyframes.Where(k => k.Property == ActiveKeyframeProperty)
            .OrderBy(k => Math.Abs(XAt(clip.Start + k.Time) - pointer.X))
            .FirstOrDefault(k => Math.Abs(XAt(clip.Start + k.Time) - pointer.X) <= 9);
    }

    private Gesture HitTransitionHandle(TimelineClip clip, Point pointer)
    {
        var clipY = RulerHeight + clip.TrackIndex * TrackHeight + 7;
        if (Math.Abs(pointer.Y - (clipY + 25)) > 7 ||
            clip.Duration * Pps < 28) return Gesture.None;
        var start = XAt(clip.Start);
        var end = XAt(clip.Start + clip.Duration);
        var active = clip.IsAudio
            ? clip.AudioTransition != AudioTransitionKind.None
            : clip.VideoTransition != VideoTransitionKind.None;
        var fadeIn = active ? (clip.IsAudio ? clip.AudioFadeIn : clip.VideoFadeIn) : 0;
        var fadeOut = active ? (clip.IsAudio ? clip.AudioFadeOut : clip.VideoFadeOut) : 0;
        var incoming = Math.Abs(pointer.X - (start + fadeIn * Pps));
        var outgoing = Math.Abs(pointer.X - (end - fadeOut * Pps));
        if (Math.Min(incoming, outgoing) > 9) return Gesture.None;
        return incoming <= outgoing ? Gesture.TransitionIn : Gesture.TransitionOut;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Project is null) return;
        if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
        {
            ShowTimelineContextMenu(e);
            return;
        }
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();
        var point = e.GetPosition(this);
        if (TryHandleTrackHeaderPress(e, point) ||
            TryHandleReviewPress(e, point) || TryHandleMarkerPress(e, point))
            return;
        _dragOrigin = point;
        _activeClip = null;
        _draggingKeyframe = null;
        _gesture = Gesture.None;
        _snapGuideTime = null;
        if (point.X >= HeaderWidth && point.Y >= RulerHeight &&
            point.Y < RulerHeight + TrackCount * TrackHeight)
        {
            var track = (int)((point.Y - RulerHeight) / TrackHeight);
            _activeClip = ClipIndex.Hit(track, TimeAt(point.X));
        }

        if (_activeClip is { } clip)
        {
            SelectClick(clip, e.KeyModifiers);
            if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift)) != 0) return;
            if (Linked(clip).Any(c => Project.LockedTracks[c.TrackIndex]))
            {
                EditRejected?.Invoke("Unlock the clip and all linked tracks before editing.");
                return;
            }
            if (TryStartAdvancedGesture(e, clip, point)) return;
            _draggingKeyframe = HitKeyframe(clip, point);
            if (_draggingKeyframe is { } selectedKeyframe)
            {
                _gesture = Gesture.Keyframe;
                EditStarting?.Invoke();
                KeyframeActivated?.Invoke(selectedKeyframe.Property,
                    clip.Start + selectedKeyframe.Time);
            }
            else
            {
                _gesture = HitTransitionHandle(clip, point);
                if (_gesture == Gesture.None)
                {
                    var left = XAt(clip.Start);
                    var right = XAt(clip.Start + clip.Duration);
                    _gesture = Math.Abs(point.X - left) <= TrimHandlePixels ? Gesture.TrimStart :
                        Math.Abs(point.X - right) <= TrimHandlePixels ? Gesture.TrimEnd :
                        Gesture.Move;
                }
                IReadOnlyList<TimelineClip> group;
                if (_gesture == Gesture.Move)
                    group = TimelineEditing.WithLinkedClips(Project, _selected);
                else if (_gesture is Gesture.TrimStart or Gesture.TrimEnd)
                    group = Linked(clip);
                else
                    group = new[] { clip };
                if (group.Any(c => Project.LockedTracks[c.TrackIndex]))
                {
                    EditRejected?.Invoke("Unlock all affected tracks before editing linked clips.");
                    return;
                }
                _original = group.ToDictionary(c => c.Id,
                    c => (c.Start, c.Duration, c.SourceIn, c.TrackIndex));
                _originalRemaps = group.ToDictionary(c => c.Id,
                    c => c.TimeRemap.DeepCopy());
                if (_gesture is Gesture.Move or Gesture.TrimStart or Gesture.TrimEnd)
                {
                    _liveEditIndex = ClipIndex;
                    _liveEditIndex.BeginLiveEdits();
                }
                EditStarting?.Invoke();
            }
            _editChanged = false;
            _gestureWasEditing = true;
        }
        else if (point.X >= HeaderWidth)
        {
            if ((e.KeyModifiers & (KeyModifiers.Shift | KeyModifiers.Control)) != 0 &&
                point.Y >= RulerHeight)
            {
                StartMarquee(e, point);
                return;
            }
            _selected.Clear();
            SelectedClipId = null;
            SelectionChanged?.Invoke();
            _gesture = Gesture.Playhead;
            ScrubStarted?.Invoke();
            UpdatePlayhead(point.X, e.KeyModifiers);
        }
        else
        {
            return;
        }
        e.Pointer.Capture(this);
        InvalidateVisual();
    }

    private void ShowTimelineContextMenu(PointerPressedEventArgs e)
    {
        if (Project is null) return;
        var position = e.GetPosition(this);
        var row = position.Y >= RulerHeight &&
            position.Y < RulerHeight + TrackCount * TrackHeight
            ? (int)((position.Y - RulerHeight) / TrackHeight) : -1;
        TimelineClip? clip = null;
        if (row >= 0 && position.X >= HeaderWidth)
            clip = ClipIndex.Hit(row, TimeAt(position.X));
        var menu = new ContextMenu();
        var actions = new List<MenuItem>();
        void Add(string label, string command, bool enabled = true)
        {
            var item = new MenuItem { Header = label, IsEnabled = enabled };
            item.Click += (_, _) => ContextCommand?.Invoke(command);
            actions.Add(item);
        }
        if (clip is not null)
        {
            // Keep an existing multi-selection when opening its context menu.
            // Right-clicking an unselected clip still selects its link group.
            if (_selected.Contains(clip.Id))
                SelectClips(_selected.ToArray(), clip.Id);
            else
                SelectClips(Linked(clip).Select(c => c.Id), clip.Id);
            var writable = !Linked(clip).Any(c => Project.LockedTracks[c.TrackIndex]);
            Add("Split at playhead", "Split", writable);
            Add("Precise trim…", "PreciseTrim", writable);
            Add("Precision edit (roll / slip / slide / track)…",
                "PrecisionEdit", writable);
            Add("Select all clips on this track",
                $"SelectTrack:{clip.TrackIndex}");
            Add("Select clips to the right on track",
                $"SelectRight:{clip.Id}");
            Add("Zoom to selection", "ZoomSelection");
            Add("Render in Place…", "RenderInPlace");
            Add("Manage pre-render regions…", "ManagePrerenders");
            Add("Copy selected clips", "Copy");
            Add("Copy attributes from this clip", "CopyAttributes");
            if (clip.Title is not null)
                Add("Browse motion graphics templates…", "MotionTemplates");
            // These batch tools skip locked destinations individually, so do
            // not disable them merely because the clicked clip is locked.
            Add("Paste attributes to selected clips…", "PasteAttributes");
            Add("Batch edit effects on selected clips…", "BatchEffects");
            if (clip.IsAudio)
                Add("Analyse music beats…", "BeatEditor");
            if (!clip.IsAudio && clip.Title is null &&
                !clip.IsAdjustmentLayer && !string.IsNullOrEmpty(clip.MediaId))
                Add("Automatic colour match…", "MatchColours");
            Add("Delete selected clips", "Delete", writable);
            Add("Ripple delete", "RippleDelete", writable);
            Add("Link selected clips", "Link", writable);
            // Also supports legacy clips whose audio is still embedded
            // in the video. Disabled for audio-only, offline/unavailable
            // streams and locked destination tracks.
            Add("Separate video and audio", "SeparateVideoAudio",
                TimelineEditing.CanSeparateVideoAudio(Project, clip));
            Add("Unlink selected clips", "Unlink", writable);
        }
        else if (row >= 0 && position.X < HeaderWidth)
        {
            Add("Select all clips on this track", $"SelectTrack:{row}");
            Add(Project.Tracks[row].Targeted ? "Remove track edit target" : "Target track for editing",
                $"ToggleTrackTarget:{row}");
            Add(Project.Tracks[row].SyncLocked ? "Disable track sync lock" : "Enable track sync lock",
                $"ToggleTrackSync:{row}");
            Add("Manage tracks…", "ManageTracks");
            Add("Add video track", "AddVideoTrack");
            Add("Add audio track", "AddAudioTrack");
        }
        else
        {
            Add("Paste at playhead", "Paste");
            Add("Paste insert (ripple)", "PasteInsert");
            Add("Paste overwrite", "PasteOverwrite");
            Add("Source / Record monitor…", "SourceRecord");
            Add("Close gap at playhead", "RemoveGap");
            Add("Next empty gap", "NextGap");
            Add("Previous empty gap", "PreviousGap");
            Add("Zoom to fit", "ZoomFit");
            Add("Add marker at playhead", "Marker");
            Add("Select all clips", "SelectAll");
        }
        Add(SnapToClipEdges ? "✓ Snap to clip edges" : "Snap to clip edges",
            "SnapClipEdges");
        Add(SnapToMarkers ? "✓ Snap to markers" : "Snap to markers",
            "SnapMarkers");
        Add(SnapToPlayhead ? "✓ Snap to playhead" : "Snap to playhead",
            "SnapPlayhead");
        Add("Increase snap strength", "SnapStronger");
        Add("Decrease snap strength", "SnapWeaker");
        Add("Increase track height", "LargerTracks");
        Add("Decrease track height", "SmallerTracks");
        Add("Reset track height", "ResetTracks");
        menu.ItemsSource = actions;
        ContextMenu = menu;
        menu.Open(this);
        e.Handled = true;
    }

    private void UpdatePlayhead(double x, KeyModifiers modifiers, bool skipUnchanged = false)
    {
        using var measurement = RendererProfiler.Measure("Timeline pointer seek dispatch ms");
        if (Project is null) return;
        var candidate = TimeAt(x);
        var enabled = SnappingEnabled && (modifiers & KeyModifiers.Shift) == 0;
        var snapped = TimelineEditing.SnapDetailed(Project, candidate,
            Array.Empty<string>(), Pps, enabled: enabled,
            includePlayhead: false, snapClips: SnapToClipEdges,
            snapMarkers: SnapToMarkers, thresholdPixels: SnapStrengthPixels,
            snapBeats: SnapToBeats, clipCandidates: enabled && SnapToClipEdges
                ? ClipIndex.NearEdges(candidate, null, SnapThreshold) : null).Time;
        var time = PreviewFrameConsistency.Snap(snapped, ClipIndex.EndTime(),
            Project.SequenceSettings.FrameRate);
        if (skipUnchanged && time.Equals(Project.PlayheadSeconds)) return;
        Project.PlayheadSeconds = time;
        PlayheadChanged?.Invoke();
        ShowPlayhead();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (Project is null) return;
        var point = e.GetPosition(this);
        if (_gesture == Gesture.None)
        {
            UpdateTrackHeaderTooltip(point);
            UpdateHoverFeedback(point);
            return;
        }
        if (MoveMarquee(point)) return;
        if (_gesture == Gesture.Playhead)
        {
            UpdatePlayhead(point.X, e.KeyModifiers, skipUnchanged: true);
            return;
        }
        if (TryHandleAdvancedMotion(e, point)) return;
        if (_activeClip is null) return;
        if (_gesture == Gesture.Keyframe && _draggingKeyframe is { } keyframe)
        {
            var proposedTime = TimeAt(point.X) - _activeClip.Start;
            if (Project.LockedTracks[_activeClip.TrackIndex]) return;
            var before = _activeClip.Keyframes.ToArray();
            var updated = _activeClip.MoveKeyframe(keyframe, proposedTime,
                keyframe.Value, Project.FrameRate);
            if (!LinkedAnimationEditing.TryMirror(Project,_activeClip,before))
            {
                _activeClip.Keyframes.Clear();_activeClip.Keyframes.AddRange(before);
                EditRejected?.Invoke("Linked volume key move would collide, leave a clip, or edit a locked track.");
                return;
            }
            _draggingKeyframe = updated;
            var moved = updated != keyframe;
            _editChanged |= moved;
            if (moved) AnimationDragChanged?.Invoke(_activeClip);
            InvalidateVisual();
            return;
        }
        if (_gesture is Gesture.TransitionIn or Gesture.TransitionOut)
        {
            var clip = _activeClip;
            var beforeIn = clip.IsAudio ? clip.AudioFadeIn : clip.VideoFadeIn;
            var beforeOut = clip.IsAudio ? clip.AudioFadeOut : clip.VideoFadeOut;
            var transitionFrame = TimelineEditing.Frame(Project);
            var candidate = _gesture == Gesture.TransitionIn
                ? TimeAt(point.X) - clip.Start
                : clip.Start + clip.Duration - TimeAt(point.X);
            var seconds = Math.Clamp(Math.Round(candidate / transitionFrame) *
                transitionFrame, 0, clip.Duration);
            if (clip.IsAudio)
            {
                if (_gesture == Gesture.TransitionIn)
                    clip.AudioFadeIn = Math.Min(seconds, clip.Duration - clip.AudioFadeOut);
                else
                    clip.AudioFadeOut = Math.Min(seconds, clip.Duration - clip.AudioFadeIn);
                if (clip.AudioFadeIn + clip.AudioFadeOut > 0 &&
                    clip.AudioTransition == AudioTransitionKind.None)
                    clip.AudioTransition = AudioTransitionKind.Crossfade;
            }
            else
            {
                if (_gesture == Gesture.TransitionIn)
                    clip.VideoFadeIn = Math.Min(seconds, clip.Duration - clip.VideoFadeOut);
                else
                    clip.VideoFadeOut = Math.Min(seconds, clip.Duration - clip.VideoFadeIn);
                if (clip.VideoFadeIn + clip.VideoFadeOut > 0 &&
                    clip.VideoTransition == VideoTransitionKind.None)
                    clip.VideoTransition = VideoTransitionKind.Dissolve;
            }
            var changedFade = Math.Abs(beforeIn -
                (clip.IsAudio ? clip.AudioFadeIn : clip.VideoFadeIn)) > .0001 ||
                Math.Abs(beforeOut -
                (clip.IsAudio ? clip.AudioFadeOut : clip.VideoFadeOut)) > .0001;
            _editChanged |= changedFade;
            if (changedFade) AnimationDragChanged?.Invoke(clip);
            InvalidateVisual();
            return;
        }
        if (!_original.TryGetValue(_activeClip.Id, out var active)) return;
        var movingClips = _original.Keys.Select(id => ClipIndex.ById(id)).OfType<TimelineClip>().ToArray();
        if (movingClips.Length == 0) return;
        var previousLanes = movingClips.Select(c => c.TrackIndex).ToArray();
        var delta = (point.X - _dragOrigin.X) / Pps;
        var snap = SnappingEnabled && (e.KeyModifiers & KeyModifiers.Shift) == 0;
        var excluded = _original.Keys;
        var frame = TimelineEditing.Frame(Project);
        _snapGuideTime = null;

        if (_gesture == Gesture.Move)
        {
            var minStart = _original.Values.Min(c => c.Start);
            var proposed = Math.Max(active.Start - minStart, active.Start + delta);
            var aligned = SnapWithGuide(proposed, excluded,
                proposed + active.Duration, enabled: snap);
            var offset = TimelineEditing.Quantize(Project,
                Math.Max(active.Start - minStart, aligned)) - active.Start;
            var targetTrack = (int)((point.Y - RulerHeight) / TrackHeight);
            var verticalOffset = targetTrack - active.Track;
            var validTrack = Project.TrackExists(targetTrack) &&
                Project.IsVideoTrack(active.Track) ==
                    Project.IsVideoTrack(targetTrack);
            int TargetLane(TimelineClip moved)
            {
                var origin = _original[moved.Id].Track;
                if (!validTrack) return origin;
                if (moved.IsAudio == _activeClip.IsAudio)
                    return moved.IsAudio
                        ? Math.Clamp(origin + verticalOffset,
                            Project.FirstAudioTrack, Project.Tracks.Count - 1)
                        : Math.Clamp(origin + verticalOffset,
                            0, Project.VideoTrackCount - 1);
                if (verticalOffset != 0 &&
                    !string.IsNullOrEmpty(moved.LinkGroupId) &&
                    moved.LinkGroupId == _activeClip.LinkGroupId)
                    return _activeClip.IsAudio
                        ? Project.LinkedVideoTrackForAudio(targetTrack)
                        : Project.LinkedAudioTrackForVideo(targetTrack);
                return origin;
            }

            // A vertical move must not shift *any* linked component onto a
            // locked destination. Reject the entire drag, not just that clip.
            var blockedDestination = validTrack && movingClips
                .Any(c =>
                {
                    return Project.LockedTracks[TargetLane(c)];
                });
            if (blockedDestination) offset = 0;
            foreach (var clip in movingClips)
            {
                var baseline = _original[clip.Id];
                clip.Start = Math.Max(0, baseline.Start + offset);
                clip.TrackIndex = baseline.Track;
                if (!validTrack || blockedDestination) continue;
                clip.TrackIndex = TargetLane(clip);
            }
        }
        else
        {
            double adjusted;
            if (_gesture == Gesture.TrimStart)
            {
                // Never read before source time zero or create a clip shorter
                // than one sequence frame, across *all* linked pieces.
                var lower = movingClips
                    .Max(c =>
                    {
                        var baseline = _original[c.Id];
                        var map = _originalRemaps[c.Id];
                        return Math.Max(Math.Max(-baseline.Start, -baseline.SourceIn),
                            map.Enabled ? -map.CurveOffsetSeconds :
                            -baseline.SourceIn);
                    });
                var upper = _original.Values.Min(c => c.Duration - frame);
                var proposed = active.Start + Math.Clamp(delta, lower, upper);
                var aligned = SnapWithGuide(proposed, excluded,
                    enabled: snap);
                adjusted = Math.Clamp(TimelineEditing.Quantize(Project, aligned) -
                    active.Start, lower, upper);
                foreach (var clip in movingClips)
                {
                    var c = _original[clip.Id];
                    clip.Start = c.Start + adjusted;
                    clip.Duration = c.Duration - adjusted;
                    var map = _originalRemaps[clip.Id];
                    clip.SourceIn = map.SourceAt(c.SourceIn, adjusted);
                    clip.TimeRemap = map.Slice(adjusted);
                }
            }
            else
            {
                var lower = _original.Values.Max(c => frame - c.Duration);
                var upper = double.PositiveInfinity;
                foreach (var clip in movingClips)
                {
                    var c = _original[clip.Id];
                    var asset = TimelineMediaLookup.For(Project.Media).GetValueOrDefault(clip.MediaId);
                    if (asset is not null)
                    {
                        var map = _originalRemaps[clip.Id];
                        var remaining = map.Enabled && map.Reverse ?
                            c.SourceIn : asset.DurationSeconds - c.SourceIn;
                        upper = Math.Min(upper, map.Enabled
                            ? (map.Freeze ? 3600 :
                                map.DurationForTravel(Math.Max(0, remaining))) -
                                c.Duration
                            : asset.DurationSeconds - c.SourceIn - c.Duration);
                    }
                    else if (!string.IsNullOrEmpty(clip.SourceSequenceId))
                    {
                        var child = Project.Sequences.FirstOrDefault(seq =>
                            seq.Id == clip.SourceSequenceId);
                        if (child is not null)
                            upper = Math.Min(upper,
                                child.DurationSeconds - c.SourceIn - c.Duration);
                    }
                }
                if (!double.IsFinite(upper)) upper = 3600;
                upper = Math.Max(lower, upper);
                var proposed = active.Start + active.Duration + Math.Clamp(delta, lower, upper);
                var aligned = SnapWithGuide(proposed, excluded,
                    enabled: snap);
                adjusted = Math.Clamp(TimelineEditing.Quantize(Project, aligned -
                    (active.Start + active.Duration)), lower, upper);
                foreach (var clip in movingClips)
                {
                    var c = _original[clip.Id];
                    clip.Duration = c.Duration + adjusted;
                }
            }
        }

        _editChanged = movingClips.Any(c => _original.TryGetValue(c.Id, out var original) &&
            (Math.Abs(c.Start - original.Start) > 0.00001 ||
             Math.Abs(c.Duration - original.Duration) > 0.00001 ||
             Math.Abs(c.SourceIn - original.SourceIn) > 0.00001 ||
             c.TrackIndex != original.Track));
        InvalidateEditedLanes(movingClips, previousLanes);
    }

    private void FinishGesture()
    {
        if (_gesture == Gesture.Playhead)
        {
            _gesture = Gesture.None;
            _snapGuideTime = null;
            _snapGuideLabel = "";
            ScrubCompleted?.Invoke();
            InvalidateOverlay();
            return;
        }
        if (_gesture == Gesture.Advanced && _editChanged)
            _advancedEdit?.Complete();
        var changed = (_gesture is Gesture.Move or Gesture.TrimStart or Gesture.TrimEnd
            or Gesture.Keyframe or Gesture.TransitionIn or Gesture.TransitionOut
            or Gesture.Advanced or Gesture.Marker) && _editChanged;
        if (changed && (_gesture is Gesture.TrimStart or Gesture.TrimEnd) &&
            Project is not null)
        {
            foreach (var clip in Project.Clips.Where(c => _original.ContainsKey(c.Id)))
            {
                var initial = _original[clip.Id];
                // Clip-keyframe and mask times are timeline-local even when
                // video source seconds run at a different or negative rate.
                var from = _gesture == Gesture.TrimStart ?
                    clip.Start - initial.Start : 0;
                clip.KeepKeyframesInRange(from, from + clip.Duration);
                clip.KeepCaptionWordsInRange(from, from + clip.Duration);
                clip.ClampTransitionsToDuration(clip.Duration);
            }
        }
        _gesture = Gesture.None;
        _activeClip = null;
        _draggingKeyframe = null;
        _original.Clear();
        _originalRemaps.Clear();
        _advancedEdit = null;
        _dragMarkerId = null;
        _snapGuideTime = null;
        _snapGuideLabel = "";
        _editChanged = false;
        // Complete even when a drag returns to its original position or loses
        // pointer capture; no large live overlay should survive a gesture.
        var liveIndex = _liveEditIndex;
        _liveEditIndex = null;
        liveIndex?.CommitEdits();
        if (changed) ClipMoved?.Invoke();
        // Even an unmodified click closes the gesture transaction opened
        // on PointerPressed; history ignores identical before/after states.
        if (_gestureWasEditing) EditCompleted?.Invoke();
        _gestureWasEditing = false;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_gesture == Gesture.None) return;
        if (_gesture == Gesture.Marquee)
        {
            _marqueeEnd = e.GetPosition(this);
            CompleteMarquee();
            e.Pointer.Capture(null);
            return;
        }
        if (_gesture == Gesture.Playhead)
            UpdatePlayhead(e.GetPosition(this).X, e.KeyModifiers, skipUnchanged: true);
        FinishGesture();
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_gesture == Gesture.Marquee) CompleteMarquee();
        else if (_gesture != Gesture.None) FinishGesture();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Project is null) return;
        // Keep the time under the pointer fixed while zooming.
        var pointerX = e.GetPosition(this).X;
        var anchor = TimeAt(Math.Max(HeaderWidth, pointerX));
        var content = Math.Max(
            ClipIndex.EndTime(),
            Project.Markers.Select(m => m.Time).DefaultIfEmpty(0).Max());
        Project.ZoomPixelsPerSecond = TimelineZoom.Step(Project.ZoomPixelsPerSecond,
            Math.Sign(e.Delta.Y), content);
        UpdateExtent();
        ZoomChanged?.Invoke(anchor, pointerX - _viewportLeft);
        InvalidateVisual();
        e.Handled = true;
    }

    public void ClearSelection() => SelectClips(Array.Empty<string>());

    public void SelectClips(IEnumerable<string> ids, string? primary = null)
    {
        _selected.Clear();
        if (Project is not null)
            foreach (var clip in TimelineEditing.WithLinkedClips(Project, ids))
                _selected.Add(clip.Id);
        SelectedClipId = primary is not null && _selected.Contains(primary) ?
            primary : _selected.FirstOrDefault();
        SelectionChanged?.Invoke();
        InvalidateVisual();
    }

    public void Refresh()
    {
        UpdateExtent();
        InvalidateVisual();
    }
}
