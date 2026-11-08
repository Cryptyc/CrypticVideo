namespace CrypticVideo.Services;

/// <summary>
/// Small UI-thread-only LRU of fully composed BGRA stills. Repeated stepping
/// and back-and-forth scrubs do not need to re-launch an FFmpeg filter graph.
/// The project revision and proxy revision prevent reuse after edits/relink.
/// </summary>
internal sealed class CompositeStillCache
{
    // ~71 MiB at 960x540 BGRA. Larger than the old twelve-frame
    // LRU so one decoder burst and several recent playback samples
    // survive short back-and-forth scrubs without relaunching FFmpeg.
    private const int Capacity = 36;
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
        if (_frames.Count > Capacity)
        {
            var oldest = _frames.MinBy(pair => pair.Value.Access).Key;
            _frames.Remove(oldest);
        }
    }

    public void Clear()
    {
        _frames.Clear();
        _access = 0;
    }
}
