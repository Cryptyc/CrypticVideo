using System.Diagnostics;

namespace CrypticVideo.Services;

/// <summary>
/// Bounded, ephemeral model of the editor's actual navigation. Unlike a
/// fixed forward-only tile queue this detects sustained shuttles, repeat
/// jumps and short A/B loops. No media data or long-lived user history
/// is retained. Call from the UI dispatcher only.
/// </summary>
internal sealed class PreviewNavigationPredictor
{
    private const int TileFrames = BackgroundPreviewCache.SegmentFrames;
    private int _lastFrame = -1;
    private long _lastStamp;
    private int _lastDelta;
    private int _run;
    private int _returnTile = -1;
    private int _predictedFrame = -1;
    private double _confidence;
    private int _direction = 1;

    internal int Direction => _direction;
    internal double Confidence => _confidence;

    internal void Reset()
    {
        _lastFrame = -1;
        _lastStamp = 0;
        _lastDelta = 0;
        _run = 0;
        _returnTile = -1;
        _predictedFrame = -1;
        _confidence = 0;
        _direction = 1;
    }

    internal void ObserveFrame(int frame, long nowTicks, bool playback = false)
    {
        if (frame < 0) return;
        if (_lastFrame >= 0 && nowTicks > _lastStamp)
        {
            var delta = frame - _lastFrame;
            var elapsed = Stopwatch.GetElapsedTime(_lastStamp, nowTicks);
            if (delta != 0)
            {
                var direction = Math.Sign(delta);
                var sameDirection = direction == _direction;
                _run = sameDirection ? Math.Min(_run + 1, 6) : 1;
                _direction = direction;
                var previousTile = _lastFrame / TileFrames;
                if (previousTile != frame / TileFrames)
                    _returnTile = previousTile;

                // A repeated, reasonably sized jump is more predictive
                // than extrapolating a dragging velocity across the project.
                var repetitiveJump = !playback && Math.Abs(delta) >= TileFrames &&
                    Math.Abs((long)delta - _lastDelta) <= TileFrames / 2 &&
                    sameDirection;
                if (repetitiveJump)
                {
                    _predictedFrame = (int)Math.Clamp((long)frame + delta,
                        0, int.MaxValue);
                    _confidence = .9;
                }
                else if (sameDirection && _run >= 2 && elapsed <=
                         TimeSpan.FromSeconds(2))
                {
                    // No assumption about future FFmpeg seek speeds. The
                    // planned lead is capped to six tiles even for fast drags.
                    var lead = Math.Clamp(Math.Abs(delta) * 3L, 1,
                        TileFrames * 6L);
                    _predictedFrame = (int)Math.Clamp(
                        (long)frame + direction * lead, 0, int.MaxValue);
                    _confidence = Math.Min(.85, .50 + .1 * _run);
                }
                else
                {
                    _predictedFrame = -1;
                    _confidence = .15;
                }
                _lastDelta = delta;
            }
            else if (elapsed > TimeSpan.FromSeconds(2))
            {
                _confidence = 0;
                _predictedFrame = -1;
            }
        }
        _lastFrame = frame;
        _lastStamp = nowTicks;
    }

    internal PreviewSchedulingPolicy.CacheHints Hints(
        bool playing, bool highMemoryPressure, int segmentCount)
    {
        var predictedTile = _predictedFrame >= 0
            ? _predictedFrame / TileFrames : -1;
        var center = Math.Max(0, _lastFrame / TileFrames);
        if (segmentCount <= 0 || predictedTile >= segmentCount ||
            Math.Abs((long)predictedTile - center) > 6)
            predictedTile = -1;
        return new PreviewSchedulingPolicy.CacheHints(
            Direction: _direction, Playing: playing,
            HighMemoryPressure: highMemoryPressure,
            PredictedTile: predictedTile,
            PredictionConfidence: _confidence,
            RevisitTile: !playing && _returnTile >= 0 &&
                _returnTile < segmentCount ? _returnTile : -1);
    }
}
