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
/// </summary>
internal sealed class TimelineMediaCache : IDisposable
{
    private const int MaxFinishedEntries = 64;
    private const int MaxPendingEntries = 64;

    private readonly SemaphoreSlim _decoders = new(2, 2);
    private readonly Dictionary<ChunkKey, CacheEntry> _cache = new();
    private CancellationTokenSource _cancellation = new();
    private long _access;
    private int _generation;
    private bool _disposed;

    private readonly record struct ChunkKey(
        string MediaId, string Path, int Chunk, bool IsVideo,
        long SingleFrameMilliseconds = -1);

    private sealed class CacheEntry
    {
        public long LastUsed;
        public bool Finished;
        public WriteableBitmap[]? Frames;
        public float[]? Peaks;

        public void Dispose()
        {
            if (Frames is not null)
                foreach (var frame in Frames) frame.Dispose();
            Frames = null;
        }
    }

    /// <summary>Raised on Avalonia's UI thread after a chunk finishes.</summary>
    public event Action? Updated;

    public IReadOnlyList<WriteableBitmap>? GetVideo(MediaAsset media, int chunk,
        string? proxyVideoPath = null)
    {
        if (_disposed || chunk < 0 || !media.HasVideo || string.IsNullOrWhiteSpace(media.FilePath))
            return null;
        // The cache key includes the actual decoder path, so switching
        // original/proxy sources never reuses stale thumbnail bitmaps.
        var source = proxyVideoPath ?? media.FilePath;
        var entry = Request(new ChunkKey(media.Id, source, chunk, true));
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
            IsVideo: true, SingleFrameMilliseconds: milliseconds));
        return entry?.Frames is { Length: > 0 } frames ? frames[0] : null;
    }

    public float[]? GetAudio(MediaAsset media, int chunk)
    {
        if (_disposed || chunk < 0 || !media.HasAudio || string.IsNullOrWhiteSpace(media.FilePath))
            return null;
        var entry = Request(new ChunkKey(media.Id, media.FilePath, chunk, false));
        return entry?.Peaks;
    }

    private CacheEntry? Request(ChunkKey key)
    {
        // Called by TimelineView.Render on the UI thread.
        if (_cache.TryGetValue(key, out var entry))
        {
            entry.LastUsed = ++_access;
            return entry;
        }

        if (_cache.Values.Count(value => !value.Finished) >= MaxPendingEntries)
            return null;

        entry = new CacheEntry { LastUsed = ++_access };
        _cache.Add(key, entry);
        var generation = _generation;
        var token = _cancellation.Token;
        _ = Task.Run(() => DecodeAsync(key, generation, token));
        return entry;
    }

    private async Task DecodeAsync(ChunkKey key, int generation, CancellationToken token)
    {
        var acquired = false;
        try
        {
            await _decoders.WaitAsync(token);
            acquired = true;
            if (key.IsVideo)
            {
                var pixels = key.SingleFrameMilliseconds >= 0
                    ? new[] { await TimelineMediaDecoder.ReadVideoFrameAsync(
                        key.Path, key.SingleFrameMilliseconds / 1000d, token) }
                    : await TimelineMediaDecoder.ReadVideoChunkAsync(
                        key.Path, key.Chunk, token);
                Dispatcher.UIThread.Post(() => CompleteVideo(key, generation, pixels));
            }
            else
            {
                var peaks = await TimelineMediaDecoder.ReadAudioChunkAsync(
                    key.Path, key.Chunk, token);
                Dispatcher.UIThread.Post(() => CompleteAudio(key, generation, peaks));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            // An invalid, moved or unreadable media file must not crash Render.
            // Mark this chunk as failed, avoiding an infinite FFmpeg retry loop.
            Dispatcher.UIThread.Post(() => Fail(key, generation));
        }
        finally
        {
            if (acquired) _decoders.Release();
        }
    }

    private bool Current(ChunkKey key, int generation, out CacheEntry entry)
    {
        entry = null!;
        return !_disposed && generation == _generation &&
               _cache.TryGetValue(key, out entry!);
    }

    private void CompleteVideo(ChunkKey key, int generation, byte[][] pixels)
    {
        if (!Current(key, generation, out var entry)) return;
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
        Updated?.Invoke();
    }

    private void CompleteAudio(ChunkKey key, int generation, float[] peaks)
    {
        if (!Current(key, generation, out var entry)) return;
        entry.Peaks = peaks;
        entry.Finished = true;
        TrimCompleted();
        Updated?.Invoke();
    }

    private void Fail(ChunkKey key, int generation)
    {
        if (!Current(key, generation, out var entry)) return;
        entry.Finished = true;
        TrimCompleted();
        Updated?.Invoke();
    }

    private void TrimCompleted()
    {
        // Prefer retaining recently drawn chunks; do not evict in-flight jobs
        // or create a stream of re-decodes while the user scrolls/zooms.
        var done = _cache.Where(pair => pair.Value.Finished).ToArray();
        if (done.Length <= MaxFinishedEntries) return;
        foreach (var pair in done.OrderBy(pair => pair.Value.LastUsed)
                     .Take(done.Length - MaxFinishedEntries))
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
        _access = 0;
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
    }
}
