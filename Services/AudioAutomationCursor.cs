using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Allocation-free cursor over a validated immutable envelope.
/// First access and backward seeks use binary search; forward samples
/// traverse each segment once. Interpolation retains the reference formula.</summary>
internal struct AudioAutomationCursor
{
    private readonly IReadOnlyList<AudioAutomationPoint>? _points;
    private readonly double _fallback;
    private int _segment;
    private double _lastTime;

    internal AudioAutomationCursor(IReadOnlyList<AudioAutomationPoint>? points, double fallback)
    {
        _points = points;
        _fallback = fallback;
        _segment = -1;
        _lastTime = double.NegativeInfinity;
    }

    internal double At(double time)
    {
        if (_points is not { Count: > 0 } points) return _fallback;
        if (time <= points[0].Time)
        {
            _segment = 0;
            _lastTime = time;
            return points[0].Value;
        }
        if (time >= points[^1].Time)
        {
            _segment = points.Count - 1;
            _lastTime = time;
            return points[^1].Value;
        }
        if (_segment < 0 || time < _lastTime)
        {
            var low = 0;
            var high = points.Count - 1;
            while (high - low > 1)
            {
                var mid = (low + high) / 2;
                if (points[mid].Time <= time) low = mid;
                else high = mid;
            }
            _segment = low;
        }
        else
        {
            while (_segment + 1 < points.Count - 1 && points[_segment + 1].Time <= time)
                _segment++;
        }
        _lastTime = time;
        var a = points[_segment];
        var b = points[_segment + 1];
        return a.Value + (b.Value - a.Value) * (time - a.Time) / (b.Time - a.Time);
    }
}
