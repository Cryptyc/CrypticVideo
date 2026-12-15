using System.Diagnostics;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Single-entry, UI-thread-owned immutable preview snapshot cache.
/// Bounded age forces occasional source/readiness revalidation, even when
/// external files change without an editor revision. Never used for export,
/// live transactions or a non-transport refresh.</summary>
internal sealed class ScrubSnapshotCache
{
    internal readonly record struct Key(EditorProject Project, string SequenceId,
        long RenderRevision, int ProxyRevision, ProxyMode ProxyMode, bool Bypass,
        string? BypassClipId, string? BypassSequenceId, long IntermediateEpoch);
    private Key _key;
    private RenderSequence? _snapshot;
    private long _created;
    private long _used;
    private readonly Func<long> _clock;
    internal ScrubSnapshotCache(Func<long>? clock = null) =>
        _clock = clock ?? Stopwatch.GetTimestamp;

    internal RenderSequence Get(Key key, Func<RenderSequence> capture,
        Func<Key> currentKey)
    {
        var now = _clock();
        if (_snapshot is not null && _key == key &&
            Stopwatch.GetElapsedTime(_used, now) < TimeSpan.FromSeconds(2) &&
            Stopwatch.GetElapsedTime(_created, now) < TimeSpan.FromSeconds(5))
        {
            _used = now;
            RendererProfiler.Observe("Scrub immutable snapshot reuse", 1);
            return _snapshot;
        }
        Clear();
        var fresh = capture();
        // Proxy readiness may change on a worker while capture is in progress.
        // Return the fresh capture to the existing seek pipeline, but do not
        // publish it under a different key or retain it for another request.
        if (key == currentKey())
        {
            _key = key;
            _snapshot = fresh;
            _created = _used = _clock();
        }
        RendererProfiler.Observe("Scrub immutable snapshot capture", 1);
        return fresh;
    }

    internal void Clear()
    {
        _snapshot = null;
        _key = default;
        _created = _used = 0;
    }
}
