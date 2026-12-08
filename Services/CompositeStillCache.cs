using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Small UI-thread-only LRU of fully composed BGRA stills. Repeated stepping
/// and back-and-forth scrubs do not need to re-launch an FFmpeg filter graph.
/// The project revision and proxy revision prevent reuse after edits/relink.
/// </summary>
internal sealed class CompositeStillCache
{
    // Each cached frame is a full 960x540 BGRA image (~2 MiB).
    // The capacity can shrink under memory pressure without changing
    // the viewer format or invalidating a project revision.
    private int _capacity = 36;

    internal int Count => _frames.Count;
    internal long EstimatedBytes => (long)_frames.Count * FfmpegMediaService.FrameByteCount;

    internal void SetCapacity(int requested)
    {
        _capacity = Math.Clamp(requested, 6, 48);
        Trim();
    }

    private void Trim()
    {
        while (_frames.Count > _capacity)
        {
            var oldest = _frames.MinBy(pair => pair.Value.Access);
            _frames.Remove(oldest.Key);
            Recycle(oldest.Value.Pixels);
        }
    }

    // Frames dropped from the cache, kept for the next playback frame to
    // reuse. Each is a ~2 MiB large-object allocation; making a new one for
    // every cached playback frame churned the heap and forced full GCs.
    private readonly Stack<byte[]> _spare = new();
    private const int MaxSpare = 3;

    /// <summary>
    /// A frame-sized buffer to fill and <see cref="Store"/>: one the cache
    /// dropped, or a new one. Pixels returned by <see cref="TryGet"/> must not
    /// be held after the cache next changes, because dropped frames are reused.
    /// </summary>
    public byte[] RentBuffer() =>
        _spare.Count > 0 ? _spare.Pop() : new byte[FfmpegMediaService.FrameByteCount];

    private void Recycle(byte[] pixels)
    {
        if (_spare.Count < MaxSpare && pixels.Length == FfmpegMediaService.FrameByteCount)
            _spare.Push(pixels);
    }
    private readonly record struct Key(long ProjectRevision, int Frame, int ProxyRevision);
    private readonly Dictionary<Key, (byte[] Pixels, long Access)> _frames = new();
    private long _access;

    public bool TryGet(long projectRevision, int frame, int proxyRevision,
        out byte[] pixels)
    {
        var key = new Key(projectRevision, frame, proxyRevision);
        if (_frames.TryGetValue(key, out var entry))
        {
            _frames[key] = (entry.Pixels, ++_access);
            pixels = entry.Pixels;
            return true;
        }
        pixels = Array.Empty<byte>();
        return false;
    }

    public void Store(long projectRevision, int frame, int proxyRevision, byte[] pixels)
    {
        if (pixels.Length != FfmpegMediaService.FrameByteCount) return;
        var key = new Key(projectRevision, frame, proxyRevision);
        if (_frames.TryGetValue(key, out var replaced) && !ReferenceEquals(replaced.Pixels, pixels))
            Recycle(replaced.Pixels);
        _frames[key] = (pixels, ++_access);
        Trim();
    }

    // Only promote stills from the immediately preceding committed graph.
    // Never promote speculative frames or entries from a different proxy.
    public void AdvanceRevision(long previous, long next, int proxyRevision,
        SequenceFrameRate rate, TimelineEditImpact impact)
    {
        foreach (var pair in _frames.ToArray())
        {
            _frames.Remove(pair.Key);
            var time = SequenceTimecode.SecondsAt(pair.Key.Frame, rate);
            var frame = 1d / rate.Value;
            if (pair.Key.ProjectRevision != previous || pair.Key.ProxyRevision != proxyRevision ||
                !impact.CanReuseStills || impact.Ranges.Any(r => time + frame >= r.Start &&
                    time - frame <= r.End))
            {
                Recycle(pair.Value.Pixels);
                continue;
            }
            _frames[new Key(next,pair.Key.Frame,proxyRevision)] = pair.Value;
        }
    }

    public void Clear()
    {
        foreach (var entry in _frames.Values) Recycle(entry.Pixels);
        _frames.Clear();
        _access = 0;
    }
}
