using System.Diagnostics;

namespace CrypticVideo.Services;

/// <summary>
/// Bounded, ephemeral timeline navigation predictor. An A/B revisit is only
/// promoted after A -> B -> A, never after an ordinary one-way tile crossing.
/// Time-based decay prevents old guesses being reused on an unrelated edit.
/// All methods are called on the editor's UI thread; tests can supply a
/// deterministic Stopwatch timestamp.
/// </summary>
internal sealed class PreviewNavigationPredictor
{
    private const int TileFrames = BackgroundPreviewCache.SegmentFrames;
    private int _lastFrame = -1;
    private long _lastStamp;
    private int _lastDelta;
    private int _run;
    private int _previousDistinctTile = -1;
    private int _abTileA = -1;
    private int _abTileB = -1;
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
        _previousDistinctTile = -1;
        _abTileA = -1;
        _abTileB = -1;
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
            if (elapsed > TimeSpan.FromSeconds(5))
            {
                // An old endpoint must not create a new A-B-A prediction
                // when the editor resumes after a long unrelated pause.
                _previousDistinctTile = -1;
                _abTileA = _abTileB = _returnTile = -1;
                _lastDelta = 0;
                _run = 0;
            }
            if (delta != 0)
            {
                var direction = Math.Sign(delta);
                var sameDirection = direction == _direction &&
                    elapsed <= TimeSpan.FromSeconds(2);
                _run = sameDirection ? Math.Min(_run + 1, 6) : 1;
                _direction = direction;
                var oldTile = _lastFrame / TileFrames;
                var newTile = frame / TileFrames;
                if (oldTile != newTile)
                {
                    if (playback)
                    {
                        // A monotonically playing timeline is never an
                        // interactive A/B comparison.
                        _abTileA = _abTileB = _returnTile = -1;
                    }
                    else if ((_abTileA == oldTile && _abTileB == newTile) ||
                             (_abTileB == oldTile && _abTileA == newTile))
                    {
                        _returnTile = oldTile;
                    }
                    else if (_previousDistinctTile == newTile)
                    {
                        // Completed a confirmed A -> B -> A round-trip.
                        _abTileA = newTile;
                        _abTileB = oldTile;
                        _returnTile = oldTile;
                    }
                    else
                    {
                        _abTileA = _abTileB = _returnTile = -1;
                    }
                    _previousDistinctTile = oldTile;
                }

                var repetitiveJump = !playback && Math.Abs(delta) >= TileFrames &&
                    Math.Abs((long)delta - _lastDelta) <= TileFrames / 2 &&
                    sameDirection;
                if (repetitiveJump)
                {
                    _predictedFrame = (int)Math.Clamp((long)frame + delta,
                        0, int.MaxValue);
                    _confidence = .9;
                }
                else if (sameDirection && _run >= 2)
                {
                    var lead = Math.Clamp(Math.Abs((long)delta) * 3,
                        1, TileFrames * 6L);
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
                _returnTile = -1;
                _abTileA = _abTileB = -1;
            }
        }
        _lastFrame = frame;
        _lastStamp = nowTicks;
    }

    internal PreviewSchedulingPolicy.CacheHints Hints(
        bool playing, bool highMemoryPressure, int segmentCount,
        double framesPerSecond = 30, double tileRenderSeconds = 0,
        long? nowTicks = null)
    {
        var now = nowTicks ?? Stopwatch.GetTimestamp();
        var age = _lastStamp != 0 && now >= _lastStamp
            ? Stopwatch.GetElapsedTime(_lastStamp, now)
            : TimeSpan.Zero;
        // No new navigation event is needed for confidence to expire.
        var confidence = age > TimeSpan.FromSeconds(5) ? 0 :
            age > TimeSpan.FromSeconds(2) ? _confidence * .3 : _confidence;
        var center = Math.Max(0, _lastFrame / TileFrames);
        var predictedTile = confidence >= .65 && _predictedFrame >= 0
            ? _predictedFrame / TileFrames : -1;

        if (playing && _run >= 2 && age <= TimeSpan.FromSeconds(2) &&
            double.IsFinite(framesPerSecond) && framesPerSecond > 0)
        {
            // A few frames of playback progress should NOT predict just
            // nine frames inside the current 180-frame tile. Promote the
            // tile likely to be needed when a cache render finishes.
            // Use actual completed FFV1 job cost when known, conservative
            // half-tile fallback otherwise. Bound lead to two..five tiles.
            var tileSeconds = TileFrames / framesPerSecond;
            var renderSeconds = double.IsFinite(tileRenderSeconds) &&
                tileRenderSeconds > 0 ? tileRenderSeconds : tileSeconds / 2;
            var lead = Math.Clamp(
                (int)Math.Ceiling(Math.Min(renderSeconds,
                    tileSeconds * 5) / tileSeconds) + 1, 2, 5);
            predictedTile = center + (_direction < 0 ? -lead : lead);
            confidence = .8;
        }
        if (segmentCount <= 0 || predictedTile < 0 ||
            predictedTile >= segmentCount ||
            Math.Abs((long)predictedTile - center) > 6)
            predictedTile = -1;
        return new PreviewSchedulingPolicy.CacheHints(
            Direction: _direction, Playing: playing,
            HighMemoryPressure: highMemoryPressure,
            PredictedTile: predictedTile,
            PredictionConfidence: confidence,
            RevisitTile: !playing && age <= TimeSpan.FromSeconds(5) &&
                _abTileA >= 0 && _abTileB >= 0 &&
                _returnTile >= 0 && _returnTile < segmentCount
                    ? _returnTile : -1);
    }
}
