using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Memory-bounded preview cache. Only chunks requested by the visible
/// timeline are decoded. At most two FFmpeg processes run concurrently.
/// Every Avalonia bitmap is created/disposed on the UI thread.
/// <para>
/// Each visual calls <see cref="BeginConsumer"/> before recording demand. What that
/// repaint uses is never evicted: evicting a thumbnail that is still on
/// screen makes the next repaint decode it again, which evicts another, and
/// with more than <see cref="MaxFinishedEntries"/> on screen that loop never
/// ended. Instead one repaint may use at most <see cref="MaxFrameBitmaps"/>
/// bitmaps; past that, further thumbnails are simply not drawn.
/// </para>
/// </summary>
internal sealed class TimelineMediaCache : IDisposable
{
    private const int MaxFinishedEntries = 64;
    private const int MaxPendingEntries = 64;

    /// <summary>Bitmaps one repaint may use: 1024 thumbnails are about 59 MB.</summary>
    internal const int MaxFrameBitmaps = 1024;

    private const int MaxDecoders = 2;
    private int _running;
    private bool _rendering;
    private readonly Dictionary<ChunkKey, CacheEntry> _cache = new();
    private readonly Dictionary<object, Dictionary<ChunkKey, double>> _consumers = new();
    private readonly Dictionary<ChunkKey, Dictionary<object, double>> _dependents = new();
    private KeyValuePair<ChunkKey, double>[]? _ranked;
    private readonly HashSet<ChunkKey> _changedKeys = new();
    private bool _notificationPosted;
    private Dictionary<ChunkKey, double>? _recording;
    private object? _recordingConsumer;
    private HashSet<ChunkKey> _admitted = new();
    private bool _reconcilePosted;
    private const int MaxAudioChunks = 2048;
    private readonly int _bitmapBudget;
    private readonly Func<string, int, long, string, CancellationToken, Task<byte[][]>> _decodeVideo;
    private const int MaxRequestsPerConsumer = 16384;
    private CancellationTokenSource _cancellation = new();
    private long _access;
    private long _requestOrder;
    private double _priority;
    private readonly Action<Action> _dispatch;
    private readonly Func<string, int, string, CancellationToken, Task<float[]>> _decodeAudio;

    internal TimelineMediaCache(
        Func<string, int, string, CancellationToken, Task<float[]>>? decodeAudio = null,
        Action<Action>? dispatch = null,
        Func<string, int, long, string, CancellationToken, Task<byte[][]>>? decodeVideo = null,
        int bitmapBudget = MaxFrameBitmaps)
    {
        _bitmapBudget = Math.Clamp(bitmapBudget, 1, MaxFrameBitmaps);
        _decodeVideo = decodeVideo ?? ((path, chunk, ms, generation, token) =>
            TimelineDerivedCache.Shared.VideoAsync(path, chunk, ms, async ct => ms >= 0
                ? new[] { await TimelineMediaDecoder.ReadVideoFrameAsync(path, ms / 1000d, ct) }
                : await TimelineMediaDecoder.ReadVideoChunkAsync(path, chunk, ct), token,
                sourceGeneration: generation));
        _dispatch = dispatch ?? (action => Dispatcher.UIThread.Post(action, DispatcherPriority.Background));
        _decodeAudio = decodeAudio ?? ((path, chunk, generation, token) =>
            TimelineDerivedCache.Shared.AudioAsync(path, chunk,
                ct => TimelineMediaDecoder.ReadAudioChunkAsync(path, chunk, ct),
                token, sourceGeneration: generation));
    }

    internal int ActiveJobs => _running;
    internal int EntryCount => _cache.Count;
    public void SetRequestPriority(double distance) =>
        _priority = double.IsFinite(distance) ? Math.Max(0, distance) : double.MaxValue;
    private int _generation;
    private bool _disposed;

    private readonly record struct ChunkKey(
        string MediaId, string Path, int Chunk, bool IsVideo, string SourceGeneration,
        long SingleFrameMilliseconds = -1);

    private sealed class CacheEntry
    {
        public long LastUsed;
        public bool Finished;
        public bool Started;
        public CancellationTokenSource? Cancellation;
        public Task? CancellationTask;
        public long RequestOrder;
        public double Priority;
        public WriteableBitmap[]? Frames;
        public float[]? Peaks;
        public WaveformPeakPyramid? Pyramid;

        public void Dispose()
        {
            if (Frames is not null)
                foreach (var frame in Frames) frame.Dispose();
            Frames = null;
        }
    }

    /// <summary>Full cache reset only. Normal completion uses ConsumersUpdated.</summary>
    public event Action? Updated;
    /// <summary>Batched current consumer identities whose visible media changed.</summary>
    public event Action<IReadOnlyCollection<object>>? ConsumersUpdated;

    private void Notify(ChunkKey key)
    {
        if (_disposed) return;
        _changedKeys.Add(key);
        if (_notificationPosted) return;
        _notificationPosted = true;
        _dispatch(FlushNotifications);
    }

    private void FlushNotifications()
    {
        _notificationPosted = false;
        if (_disposed) return;
        var affected = new HashSet<object>();
        foreach (var key in _changedKeys)
            if (_dependents.TryGetValue(key, out var consumers))
                affected.UnionWith(consumers.Keys);
        _changedKeys.Clear();
        if (affected.Count != 0) ConsumersUpdated?.Invoke(affected.ToArray());
    }

    private void ReplaceDemand(object consumer, Dictionary<ChunkKey, double>? next)
    {
        _consumers.TryGetValue(consumer, out var previous);
        if (previous is null && (next is null || next.Count == 0)) return;
        if (previous is not null && next is not null && previous.Count == next.Count &&
            previous.All(pair => next.TryGetValue(pair.Key, out var priority) && priority.Equals(pair.Value)))
            return;

        if (previous is not null)
            foreach (var key in previous.Keys)
            {
                var owners = _dependents[key];
                owners.Remove(consumer);
                if (owners.Count == 0) _dependents.Remove(key);
            }
        if (next is { Count: > 0 })
        {
            _consumers[consumer] = next;
            foreach (var (key, priority) in next)
            {
                if (!_dependents.TryGetValue(key, out var owners))
                    _dependents.Add(key, owners = new());
                owners[consumer] = priority;
            }
        }
        else _consumers.Remove(consumer);
        _ranked = null;
        ScheduleReconcile();
    }

    // Rendering records demand, not decoder admission. All consumers publish
    // before the background dispatcher reconciliation chooses globally ranked work.
    public void BeginConsumer(object consumer)
    {
        if (_disposed) return;
        _recordingConsumer = consumer;
        _recording = new();
        _priority = 0;
        _rendering = true;
    }

    public void EndConsumer(object consumer)
    {
        if (_disposed || !Equals(_recordingConsumer, consumer)) return;
        var next = _recording!;
        _recordingConsumer = null;
        _recording = null;
        _rendering = false;
        ReplaceDemand(consumer, next);
    }

    public void BeginLane(int lane) => BeginConsumer(lane);
    public void EndLane(int lane) => EndConsumer(lane);

    public void ReleaseConsumer(object consumer)
    {
        ReplaceDemand(consumer, null);
    }

    public void SetVisibleLanes(IEnumerable<int> lanes)
    {
        var visible = lanes.ToHashSet();
        foreach (var lane in _consumers.Keys.OfType<int>().Where(lane => !visible.Contains(lane)).ToArray())
            ReleaseConsumer(lane);
    }

    private void ScheduleReconcile()
    {
        if (_disposed || _reconcilePosted) return;
        _reconcilePosted = true;
        _dispatch(() =>
        {
            _reconcilePosted = false;
            if (!_disposed) Reconcile();
        });
    }

    private void Reconcile()
    {
        if (_rendering) { ScheduleReconcile(); return; }
        var selected = new HashSet<ChunkKey>();
        var bitmaps = 0;
        var audio = 0;
        // Stable tie order avoids oscillation when lanes share equal priorities.
        var ordered = _ranked ??= _dependents.Select(pair =>
                new KeyValuePair<ChunkKey, double>(pair.Key, pair.Value.Values.Min()))
            .OrderBy(pair => pair.Value)
            .ThenBy(pair => pair.Key.MediaId, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.Path, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.SourceGeneration, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.IsVideo)
            .ThenBy(pair => pair.Key.Chunk)
            .ThenBy(pair => pair.Key.SingleFrameMilliseconds).ToArray();
        foreach (var (key, priority) in ordered)
        {
            var weight = Bitmaps(key);
            if (weight > 0 && bitmaps + weight > _bitmapBudget ||
                weight == 0 && audio >= MaxAudioChunks) continue;
            selected.Add(key);
            bitmaps += weight;
            if (weight == 0) audio++;
        }

        foreach (var key in _admitted)
        {
            if (!selected.Contains(key) && _cache.TryGetValue(key, out var entry) && entry.Finished)
                Notify(key);
        }
        foreach (var key in selected)
        {
            if (!_admitted.Contains(key) && _cache.TryGetValue(key, out var entry) && entry.Finished)
                Notify(key);
        }
        _admitted = selected;
        foreach (var pair in _cache.Where(pair => !pair.Value.Finished && !selected.Contains(pair.Key)).ToArray())
        {
            _cache.Remove(pair.Key);
            // Cancellation callbacks and process shutdown must not block UI rendering.
            if (pair.Value.Cancellation is { } stop)
                pair.Value.CancellationTask = stop.CancelAsync();
        }
        // Demand exceeding the pending budget is retained, and automatically
        // reconsidered when workers finish. No repaint is needed to retry it.
        // A newly visible high-priority item may displace a lower-ranked
        // queued item, but not an already-running worker still in demand.
        var queuedBudget = Math.Max(0, MaxPendingEntries - _cache.Values.Count(e => e.Started && !e.Finished));
        var queued = ordered.Where(pair => selected.Contains(pair.Key) &&
            (!_cache.TryGetValue(pair.Key, out var e) || !e.Started && !e.Finished))
            .Take(queuedBudget).Select(pair => pair.Key).ToHashSet();
        foreach (var pair in _cache.Where(pair => !pair.Value.Started && !pair.Value.Finished &&
            !queued.Contains(pair.Key)).ToArray())
            _cache.Remove(pair.Key);
        foreach (var (key, priority) in ordered)
        {
            if (!selected.Contains(key)) continue;
            if (_cache.TryGetValue(key, out var entry))
            {
                entry.Priority = priority;
                continue;
            }
            if (!queued.Contains(key)) continue;
            _cache.Add(key, new CacheEntry { LastUsed = ++_access,
                RequestOrder = ++_requestOrder, Priority = priority });
        }
        TrimCompleted();
        Pump();
    }

    private void Pump()
    {
        if (_disposed || _rendering) return;
        while (_running < MaxDecoders)
        {
            var next = _cache.Where(pair => !pair.Value.Started &&
                !pair.Value.Finished && _admitted.Contains(pair.Key))
                .OrderBy(pair => pair.Value.Priority)
                .ThenBy(pair => pair.Value.RequestOrder).FirstOrDefault();
            if (next.Value is null) return;
            next.Value.Started = true;
            _running++;
            var key = next.Key;
            var generation = _generation;
            var entry = next.Value;
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token);
            entry.Cancellation = cancellation;
            _ = Task.Run(() => DecodeAsync(key, generation, entry, cancellation));
        }
    }

    public IReadOnlyList<WriteableBitmap>? GetVideo(MediaAsset media, int chunk,
        string? proxyVideoPath = null)
    {
        if (_disposed || chunk < 0 || !media.HasVideo || string.IsNullOrWhiteSpace(media.FilePath))
            return null;
        // The cache key includes the actual decoder path, so switching
        // original/proxy sources never reuses stale thumbnail bitmaps.
        var source = proxyVideoPath ?? media.FilePath;
        var entry = Request(new ChunkKey(media.Id, source, chunk, true, media.SourceGeneration));
        return entry?.Frames;
    }

    /// <summary>
    /// Request exactly one source frame at the clip's trim-in position.
    /// Unlike filmstrip chunks this runs one-frame FFmpeg and caches just
    /// one bitmap; distinct trims can display their own first image.
    /// </summary>
    public WriteableBitmap? GetVideoFrame(MediaAsset media, double sourceSeconds,
        string? proxyVideoPath = null)
    {
        if (_disposed || !media.HasVideo ||
            !double.IsFinite(sourceSeconds) || sourceSeconds < 0 ||
            string.IsNullOrWhiteSpace(media.FilePath))
            return null;
        var source = proxyVideoPath ?? media.FilePath;
        var milliseconds = (long)Math.Round(sourceSeconds * 1000,
            MidpointRounding.AwayFromZero);
        var entry = Request(new ChunkKey(media.Id, source, 0,
            IsVideo: true, SourceGeneration: media.SourceGeneration, SingleFrameMilliseconds: milliseconds));
        return entry?.Frames is { Length: > 0 } frames ? frames[0] : null;
    }

    public float[]? GetAudio(MediaAsset media, int chunk)
    {
        if (_disposed || chunk < 0 || !media.HasAudio || string.IsNullOrWhiteSpace(media.FilePath))
            return null;
        var entry = Request(new ChunkKey(media.Id, media.FilePath, chunk, false, media.SourceGeneration));
        return entry?.Peaks;
    }

    public WaveformPeakPyramid? GetAudioPyramid(MediaAsset media, int chunk)
    {
        if (_disposed || chunk < 0 || !media.HasAudio || string.IsNullOrWhiteSpace(media.FilePath))
            return null;
        return Request(new ChunkKey(media.Id, media.FilePath, chunk, false, media.SourceGeneration))?.Pyramid;
    }

    private CacheEntry? Request(ChunkKey key)
    {
        if (_disposed || _recording is null) return null;
        // Bound the request catalogue independently of bitmap residency.
        if (_recording.TryGetValue(key, out var old))
            _recording[key] = Math.Min(old, _priority);
        else if (_recording.Count < MaxRequestsPerConsumer)
            _recording.Add(key, _priority);
        else return null;

        if (!_admitted.Contains(key) || !_cache.TryGetValue(key, out var entry)) return null;
        entry.LastUsed = ++_access;
        return entry;
    }

    private static int Bitmaps(ChunkKey key) =>
        !key.IsVideo ? 0 :
        key.SingleFrameMilliseconds >= 0 ? 1 : TimelineMediaDecoder.ThumbnailsPerChunk;

    private async Task DecodeAsync(ChunkKey key, int generation, CacheEntry request,
        CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            if (key.IsVideo)
            {
                var pixels = await _decodeVideo(key.Path, key.Chunk, key.SingleFrameMilliseconds,
                    key.SourceGeneration, token);
                _dispatch(() => CompleteVideo(key, generation, request, pixels));
            }
            else
            {
                var peaks = await _decodeAudio(key.Path, key.Chunk, key.SourceGeneration, token);
                var pyramid = new WaveformPeakPyramid(peaks);
                _dispatch(() => CompleteAudio(key, generation, request, peaks, pyramid));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            // An invalid, moved or unreadable media file must not crash Render.
            // Mark this chunk as failed, avoiding an infinite FFmpeg retry loop.
            _dispatch(() => Fail(key, generation, request));
        }
        finally
        {
            _dispatch(() => RetireRequest(request, cancellation));
        }
    }

    private async void RetireRequest(CacheEntry request, CancellationTokenSource cancellation)
    {
        request.Cancellation = null; // No new cancellation can be scheduled after worker exit.
        // CancellationTask is assigned only on the UI thread. Retire after
        // callbacks finish so disposing the CTS cannot race CancelAsync.
        try { if (request.CancellationTask is { } task) await task; }
        catch (Exception ex) { DiagnosticsLog.LogIgnored("Timeline media cancellation", ex); }
        finally
        {
            // Use the same dispatcher even when tests supply a custom queue.
            _dispatch(() =>
            {
                request.Cancellation = null;
                cancellation.Dispose();
                _running--;
                ScheduleReconcile();
            });
        }
    }

    private bool Current(ChunkKey key, int generation, CacheEntry request, out CacheEntry entry)
    {
        entry = null!;
        return !_disposed && generation == _generation &&
               _cache.TryGetValue(key, out entry!) && ReferenceEquals(entry, request);
    }

    private void CompleteVideo(ChunkKey key, int generation, CacheEntry request, byte[][] pixels)
    {
        if (!Current(key, generation, request, out var entry)) return;
        var bitmaps = new List<WriteableBitmap>(pixels.Length);
        try
        {
            foreach (var framePixels in pixels)
            {
                var bitmap = new WriteableBitmap(
                    new PixelSize(TimelineMediaDecoder.ThumbnailWidth,
                        TimelineMediaDecoder.ThumbnailHeight),
                    new Vector(96, 96), PixelFormats.Bgra8888, AlphaFormat.Opaque);
                try
                {
                    using (var locked = bitmap.Lock())
                    {
                        var rowLength = TimelineMediaDecoder.ThumbnailWidth * 4;
                        for (var row = 0; row < TimelineMediaDecoder.ThumbnailHeight; row++)
                            Marshal.Copy(framePixels, row * rowLength,
                                IntPtr.Add(locked.Address, row * locked.RowBytes), rowLength);
                    }
                    bitmaps.Add(bitmap);
                }
                catch
                {
                    bitmap.Dispose();
                    throw;
                }
            }
            entry.Frames = bitmaps.ToArray();
        }
        catch
        {
            foreach (var bitmap in bitmaps) bitmap.Dispose();
        }
        entry.Finished = true;
        TrimCompleted();
        if (_admitted.Contains(key)) Notify(key);
    }

    private void CompleteAudio(ChunkKey key, int generation, CacheEntry request, float[] peaks, WaveformPeakPyramid pyramid)
    {
        if (!Current(key, generation, request, out var entry)) return;
        entry.Peaks = peaks;
        entry.Pyramid = pyramid;
        entry.Finished = true;
        TrimCompleted();
        if (_admitted.Contains(key)) Notify(key);
    }

    private void Fail(ChunkKey key, int generation, CacheEntry request)
    {
        if (!Current(key, generation, request, out var entry)) return;
        entry.Finished = true;
        TrimCompleted();
        if (_admitted.Contains(key)) Notify(key);
    }

    private void TrimCompleted()
    {
        // Prefer retaining recently drawn chunks; do not evict in-flight jobs
        // or create a stream of re-decodes while the user scrolls/zooms.
        // Never evict what the latest repaint drew: it would be decoded again
        // straight away. Only chunks that have gone off screen are dropped.
        var done = _cache.Where(pair => pair.Value.Finished).ToArray();
        var inactive = done.Where(pair => !_admitted.Contains(pair.Key)).ToArray();
        if (inactive.Length <= MaxFinishedEntries) return;
        foreach (var pair in inactive.OrderBy(pair => pair.Value.LastUsed)
                     .Take(inactive.Length - MaxFinishedEntries))
        {
            _cache.Remove(pair.Key);
            pair.Value.Dispose();
        }
    }

    /// <summary>Cancel stale requests after project load/media relink.</summary>
    public void Clear()
    {
        if (_disposed) return;
        _generation++;
        var previous = _cancellation;
        _cancellation = new CancellationTokenSource();
        previous.Cancel();
        previous.Dispose();
        foreach (var entry in _cache.Values) entry.Dispose();
        _cache.Clear();
        _consumers.Clear();
        _dependents.Clear();
        _ranked = null;
        _changedKeys.Clear();
        _admitted.Clear();
        _recording = null;
        _recordingConsumer = null;
        _access = 0;
        _rendering = false;
        Updated?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _generation++;
        _cancellation.Cancel();
        _cancellation.Dispose();
        foreach (var entry in _cache.Values) entry.Dispose();
        _cache.Clear();
        _consumers.Clear();
        _dependents.Clear();
        _ranked = null;
        _changedKeys.Clear();
        _admitted.Clear();
        _recording = null;
        _recordingConsumer = null;
    }
}
