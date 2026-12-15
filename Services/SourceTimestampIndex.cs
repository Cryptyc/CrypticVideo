namespace CrypticVideo.Services;

/// <summary>Immutable verified PTS window. A lookup is accepted only between
/// two observed samples; the unknown tail of a partial probe is never guessed.</summary>
internal sealed class SourceTimestampWindow
{
    private readonly double[] _times;
    internal SourceTimestampWindow(IEnumerable<double> times) =>
        _times = times.Where(t => double.IsFinite(t) && t >= 0).Distinct().OrderBy(t => t).ToArray();
    internal int Count => _times.Length;
    internal bool TryAdjacent(double time, int direction, out double timestamp)
    {
        timestamp = 0;
        if (!double.IsFinite(time) || direction == 0 || _times.Length < 2 ||
            time < _times[0] || time > _times[^1]) return false;
        var index = Array.BinarySearch(_times, time);
        index = index >= 0 ? index + Math.Sign(direction) :
            direction > 0 ? ~index : ~index - 1;
        if (index < 0 || index >= _times.Length) return false;
        timestamp = _times[index];
        return true;
    }
    internal bool TryFloor(double time, out double timestamp)
    {
        timestamp = 0;
        if (!double.IsFinite(time) || _times.Length < 2 || time < _times[0] ||
            time >= _times[^1]) return false;
        var index = Array.BinarySearch(_times, time);
        if (index < 0) index = ~index - 1;
        timestamp = _times[index];
        return true;
    }
}

/// <summary>Bounded source-generation keyed PTS windows. Disk identity is
/// checked before every use by the caller. No pixels or processes are retained.</summary>
internal sealed class SourceTimestampIndex
{
    private const int MaxWindows = 24;
    private const int MaxSamples = 8192;
    private readonly object _gate = new();
    private readonly List<(string Key, SourceTimestampWindow Window)> _windows = new();
    internal bool TryFloor(string key, double time, out double timestamp)
    {
        lock (_gate)
        {
            for (var i = _windows.Count - 1; i >= 0; i--)
            {
                var item = _windows[i];
                if (item.Key != key || !item.Window.TryFloor(time, out timestamp)) continue;
                _windows.RemoveAt(i);
                _windows.Add(item);
                return true;
            }
        }
        timestamp = 0;
        return false;
    }
    internal bool TryAdjacent(string key, double time, int direction, out double timestamp)
    {
        lock (_gate)
        {
            for (var i = _windows.Count - 1; i >= 0; i--)
            {
                var item = _windows[i];
                if (item.Key != key || !item.Window.TryAdjacent(time, direction, out timestamp)) continue;
                _windows.RemoveAt(i);
                _windows.Add(item);
                return true;
            }
        }
        timestamp = 0;
        return false;
    }

    internal void Add(string key, IEnumerable<double> times)
    {
        var window = new SourceTimestampWindow(times.Take(MaxSamples + 1));
        if (window.Count < 2 || window.Count > MaxSamples) return;
        lock (_gate)
        {
            _windows.Add((key, window));
            if (_windows.Count > MaxWindows) _windows.RemoveAt(0);
        }
    }
}
