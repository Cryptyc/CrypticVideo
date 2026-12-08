namespace CrypticVideo.Services;

/// <summary>Immutable, max-pooled waveform levels. A range query returns the
/// loudest measured peak, preserving transients at any timeline zoom.</summary>
internal sealed class WaveformPeakPyramid
{
    private readonly float[][] _levels;
    internal int Count => _levels[0].Length;

    internal WaveformPeakPyramid(float[] peaks)
    {
        var levels = new List<float[]> { peaks };
        while (levels[^1].Length > 1)
        {
            var previous = levels[^1];
            var next = new float[(previous.Length + 1) / 2];
            for (var i = 0; i < next.Length; i++)
                next[i] = Math.Max(previous[i * 2], previous[Math.Min(i * 2 + 1, previous.Length - 1)]);
            levels.Add(next);
        }
        _levels = levels.ToArray();
    }

    internal float Max(int first, int last)
    {
        if (Count == 0) return 0;
        first = Math.Clamp(first, 0, Count - 1);
        last = Math.Clamp(last, first, Count - 1);
        var peak = 0f;
        // Decompose the inclusive range into aligned power-of-two blocks.
        while (first <= last)
        {
            var level = 0;
            while (level + 1 < _levels.Length &&
                (first & ((1 << (level + 1)) - 1)) == 0 &&
                (1 << (level + 1)) <= last - first + 1)
                level++;
            peak = Math.Max(peak, _levels[level][first >> level]);
            first += 1 << level;
        }
        return peak;
    }
}
