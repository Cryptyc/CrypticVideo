using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Controls;

public partial class TimelineView
{
    private readonly List<TrackLayer> _trackLayers = new();
    private readonly OverlayLayer _overlayLayer;

    private void SyncTrackLayers()
    {
        var count = Project is null ? 0 : TrackCount;
        var layoutChanged = _trackLayers.Count != count;
        while (_trackLayers.Count > count)
        {
            var last = _trackLayers[^1];
            VisualChildren.Remove(last);
            _trackLayers.RemoveAt(_trackLayers.Count - 1);
        }
        while (_trackLayers.Count < count)
        {
            var layer = new TrackLayer(this, _trackLayers.Count);
            VisualChildren.Insert(_trackLayers.Count, layer);
            _trackLayers.Add(layer);
        }
        var first = Math.Clamp((int)Math.Floor((_viewportTop - RulerHeight) / TrackHeight), 0, count);
        var lastVisible = double.IsFinite(_viewportHeight)
            ? Math.Clamp((int)Math.Ceiling((_viewportTop + _viewportHeight - RulerHeight) / TrackHeight), first, count)
            : count;
        for (var i = 0; i < count; i++)
            _trackLayers[i].IsVisible = i >= first && i < lastVisible;
        MediaCache?.SetVisibleLanes(Enumerable.Range(first, lastVisible - first));
        if (layoutChanged) InvalidateMeasure();
    }

    internal void InvalidateMediaConsumers(IReadOnlyCollection<object> consumers)
    {
        foreach (var lane in consumers.OfType<int>())
            // Retained drawing data must be marked dirty even if an
            // ancestor is temporarily hidden. Avalonia decides when to record.
            if (lane >= 0 && lane < _trackLayers.Count)
                _trackLayers[lane].InvalidateVisual();
    }

    private void InvalidateEditedLanes(IEnumerable<TimelineClip> clips, IEnumerable<int> previous)
    {
        var dirty = previous.ToHashSet();
        foreach (var clip in clips)
        {
            dirty.Add(clip.TrackIndex);
            // A linked sync badge may change on a lane whose clip did not move.
            foreach (var lane in ClipIndex.LinkedTracks(clip)) dirty.Add(lane);
        }
        foreach (var lane in dirty)
            if (lane >= 0 && lane < _trackLayers.Count && _trackLayers[lane].IsVisible)
                _trackLayers[lane].InvalidateVisual();
        _overlayLayer.InvalidateVisual();
        _topLayer.InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        MediaCache?.SetVisibleLanes(Array.Empty<int>());
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var layer in _trackLayers)
            layer.Measure(new Size(availableSize.Width, TrackHeight));
        _overlayLayer.Measure(availableSize);
        _topLayer.Measure(availableSize);
        return base.MeasureOverride(availableSize);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        for (var i = 0; i < _trackLayers.Count; i++)
            _trackLayers[i].Arrange(new Rect(0, RulerHeight + i * TrackHeight, finalSize.Width, TrackHeight));
        _overlayLayer.Arrange(new Rect(finalSize));
        _topLayer.Arrange(new Rect(finalSize));
        return finalSize;
    }

    private sealed class TrackLayer : Control
    {
        private readonly TimelineView _owner;
        private readonly int _lane;
        internal TrackLayer(TimelineView owner, int lane)
        {
            _owner = owner;
            _lane = lane;
            IsHitTestVisible = false;
            ClipToBounds = true;
        }
        public override void Render(DrawingContext context)
        {
            if (!_owner.IsVisible || !IsVisible || _owner.Project is null || _lane >= _owner.TrackCount) return;
            var cache = _owner.MediaCache;
            cache?.BeginLane(_lane);
            try
            {
                using (context.PushTransform(Matrix.CreateTranslation(0, -RulerHeight - _lane * _owner.TrackHeight)))
                    _owner.RenderTrackLane(context, _lane);
            }
            finally { cache?.EndLane(_lane); }
        }
    }

    private sealed class OverlayLayer : Control
    {
        private readonly TimelineView _owner;
        internal OverlayLayer(TimelineView owner)
        {
            _owner = owner;
            IsHitTestVisible = false;
        }
        public override void Render(DrawingContext context) => _owner.RenderTimelineOverlay(context);
    }
}
