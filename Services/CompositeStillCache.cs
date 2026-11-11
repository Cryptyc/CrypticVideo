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
            var oldest = _frames.MinBy(pair => pair.Value.Access).Key;
            _frames.Remove(oldest);
        }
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
        _frames[key] = (pixels, ++_access);
        Trim();
    }

    public void Clear()
    {
        _frames.Clear();
        _access = 0;
    }
}
