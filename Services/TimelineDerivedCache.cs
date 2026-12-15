using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace CrypticVideo.Services;

/// <summary>Persistent raw timeline products, not Avalonia objects. A source
/// stamp and versioned decoder request identify each chunk. Damaged, missing
/// or inaccessible cache data is always a miss, never a playback failure.</summary>
internal sealed class TimelineDerivedCache
{
    private const string Version = "timeline-derived-v1";
    private const int DigestBytes = 32;
    private const int HeaderBytes = DigestBytes * 2;
    internal static TimelineDerivedCache Shared { get; } =
        new(PersistentCacheBudget.TimelineDirectory, PersistentCacheBudget.Shared, backgroundWrites: true);
    private readonly string _directory;
    private readonly PersistentCacheBudget _budget;
    private readonly bool _backgroundWrites;
    private readonly CacheSingleFlight<float[]> _audioFlights = new();
    private readonly CacheSingleFlight<byte[][]> _videoFlights = new();
    private const int MaxPendingWrites = 8;
    private readonly SemaphoreSlim _writeSlots = new(MaxPendingWrites, MaxPendingWrites);
    internal int PendingWrites => MaxPendingWrites - _writeSlots.CurrentCount;

    internal TimelineDerivedCache(string directory, PersistentCacheBudget budget,
        bool backgroundWrites = false)
    { _directory = directory; _budget = budget; _backgroundWrites = backgroundWrites; }

    internal Task<float[]> AudioAsync(string path, int chunk,
        Func<CancellationToken, Task<float[]>> decode, CancellationToken token,
        string sourceGeneration = "") =>
        ReadOrDecodeAsync(_audioFlights, path, sourceGeneration, FormattableString.Invariant(
            $"audio:{chunk}:{TimelineMediaDecoder.WaveformSampleRate}:{TimelineMediaDecoder.PeaksPerSecond}:{TimelineMediaDecoder.WaveformChunkSeconds}"),
            ".wave.v1.bin", TimelineMediaDecoder.PeaksPerChunk * sizeof(float),
            DecodePeaks, EncodePeaks, decode, token);

    internal Task<byte[][]> VideoAsync(string path, int chunk, long milliseconds,
        Func<CancellationToken, Task<byte[][]>> decode, CancellationToken token,
        string sourceGeneration = "")
    {
        var count = milliseconds >= 0 ? 1 : TimelineMediaDecoder.ThumbnailsPerChunk;
        return ReadOrDecodeAsync(_videoFlights, path, sourceGeneration, FormattableString.Invariant(
            $"video:{chunk}:{milliseconds}:{TimelineMediaDecoder.ThumbnailWidth}:{TimelineMediaDecoder.ThumbnailHeight}:{TimelineMediaDecoder.ThumbnailSeconds}:{count}"),
            ".thumb.v1.bin", TimelineMediaDecoder.ThumbnailFrameBytes * count,
            bytes => DecodeFrames(bytes, count, milliseconds >= 0), EncodeFrames, decode, token);
    }

    private async Task<T> ReadOrDecodeAsync<T>(CacheSingleFlight<T> flights, string path, string sourceGeneration, string request, string suffix,
        int limit, Func<byte[], T?> unpack, Func<T, byte[]> pack,
        Func<CancellationToken, Task<T>> decode, CancellationToken token) where T : class
    {
        token.ThrowIfCancellationRequested();
        MediaSourceFileStamp stamp;
        try { stamp = MediaSourceFileStamp.CapturePersistent(path); }
        catch (Exception ex) when (PersistentCacheBudget.Recoverable(ex))
        {
            // Cache availability must not decide whether FFmpeg can decode.
            _budget.Miss();
            _budget.Skip();
            return await decode(token).ConfigureAwait(false);
        }
        var identity = FormattableString.Invariant(
            $"{Version}\n{stamp.Size}\n{stamp.LastWriteTicks}\n{request}\n{sourceGeneration.Length}:{sourceGeneration}\n{stamp.SampleHash}\n{stamp.Path}");
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        var destination = Path.Combine(_directory, Convert.ToHexString(key) + suffix);
        var value = await flights.RunAsync(destination, ct => ReadOrDecodeCoreAsync(
            path, stamp, destination, key, limit, unpack, pack, decode, ct, token), token,
                waitForRetiredWorker: true)
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!stamp.Matches(path)) throw new IOException("Source changed before timeline data was returned.");
        return value;
    }

    private async Task<T> ReadOrDecodeCoreAsync<T>(string path, MediaSourceFileStamp stamp,
        string destination, byte[] key, int limit, Func<byte[], T?> unpack, Func<T, byte[]> pack,
        Func<CancellationToken, Task<T>> decode, CancellationToken token, CancellationToken publicationToken) where T : class
    {
        var cached = await ReadAsync(destination, key, limit, token).ConfigureAwait(false);
        if (cached is not null && unpack(cached) is { } value)
        {
            token.ThrowIfCancellationRequested();
            if (!stamp.Matches(path)) throw new IOException("Source changed while reading its cached timeline data.");
            _budget.Hit(destination);
            RendererProfiler.CacheHit();
            return value;
        }

        _budget.Miss();
        var result = await decode(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!stamp.Matches(path)) throw new IOException("Source changed while decoding timeline data.");
        var payload = pack(result);
        if (payload.Length > 0 && payload.Length <= limit && _budget.CanFit(HeaderBytes + payload.Length))
        {
            var envelope = new byte[HeaderBytes + payload.Length];
            key.CopyTo(envelope, 0);
            SHA256.HashData(payload).CopyTo(envelope, DigestBytes);
            payload.CopyTo(envelope, HeaderBytes);
            if (_backgroundWrites)
                QueueWrite(destination, envelope, stamp, publicationToken);
            else
                await TryPublishAsync(destination, envelope, stamp, token).ConfigureAwait(false);
        }
        else _budget.Skip();
        token.ThrowIfCancellationRequested();
        return result;
    }

    // Visible timeline jobs must never wait for disk-quota scans, a
    // cross-process writer lock or a forced disk flush. At most eight
    // disposable payloads may wait for low-priority admission; under
    // sustained pressure we skip persistence, not the decoded result.
    private void QueueWrite(string destination, byte[] envelope, MediaSourceFileStamp stamp,
        CancellationToken token)
    {
        if (token.IsCancellationRequested || !_writeSlots.Wait(0)) { _budget.Skip(); return; }
        _ = Task.Run(async () =>
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                using var lease = await GlobalResourceManager.Shared.AcquireAsync(
                    GlobalResourceManager.Priority.Low, 1, 1, deadline.Token, "Timeline cache publication")
                    .ConfigureAwait(false);
                await TryPublishAsync(destination, envelope, stamp, lease.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { _budget.Skip(); }
            catch (Exception ex) { _budget.Skip(); DiagnosticsLog.LogIgnored("Timeline cache publication", ex); }
            finally { _writeSlots.Release(); }
        });
    }

    private async Task TryPublishAsync(string destination, byte[] envelope,
        MediaSourceFileStamp stamp, CancellationToken token)
    {
        try
        {
            await _budget.PublishAsync(destination, envelope, () => stamp.Matches(stamp.Path), token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (PersistentCacheBudget.Recoverable(ex) || ex is InvalidDataException) { _budget.Skip(); }
    }

    private static async Task<byte[]?> ReadAsync(string path, byte[] key, int limit,
        CancellationToken token)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 16384, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var length = stream.Length;
            if (length <= HeaderBytes || length > HeaderBytes + limit) return null;
            var envelope = new byte[(int)length];
            await stream.ReadExactlyAsync(envelope, token).ConfigureAwait(false);
            if (stream.Length != length || !envelope.AsSpan(0, DigestBytes).SequenceEqual(key)) return null;
            var payload = envelope[HeaderBytes..];
            return envelope.AsSpan(DigestBytes, DigestBytes).SequenceEqual(SHA256.HashData(payload))
                ? payload : null;
        }
        catch (Exception ex) when (PersistentCacheBudget.Recoverable(ex)) { return null; }
    }

    private static byte[] EncodePeaks(float[] peaks)
    {
        if (peaks.Length != TimelineMediaDecoder.PeaksPerChunk) return Array.Empty<byte>();
        var bytes = new byte[peaks.Length * sizeof(float)];
        for (var i = 0; i < peaks.Length; i++)
        {
            if (!float.IsFinite(peaks[i]) || peaks[i] is < 0 or > 1) return Array.Empty<byte>();
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * sizeof(float)), peaks[i]);
        }
        return bytes;
    }

    private static float[]? DecodePeaks(byte[] bytes)
    {
        if (bytes.Length != TimelineMediaDecoder.PeaksPerChunk * sizeof(float)) return null;
        var peaks = new float[TimelineMediaDecoder.PeaksPerChunk];
        for (var i = 0; i < peaks.Length; i++)
        {
            var peak = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * sizeof(float)));
            if (!float.IsFinite(peak) || peak is < 0 or > 1) return null;
            peaks[i] = peak;
        }
        return peaks;
    }

    private static byte[] EncodeFrames(byte[][] frames)
    {
        if (frames.Length == 0 || frames.Length > TimelineMediaDecoder.ThumbnailsPerChunk ||
            frames.Any(f => f.Length != TimelineMediaDecoder.ThumbnailFrameBytes)) return Array.Empty<byte>();
        var bytes = new byte[frames.Length * TimelineMediaDecoder.ThumbnailFrameBytes];
        for (var i = 0; i < frames.Length; i++)
            frames[i].CopyTo(bytes, i * TimelineMediaDecoder.ThumbnailFrameBytes);
        return bytes;
    }

    private static byte[][]? DecodeFrames(byte[] bytes, int maximum, bool single)
    {
        var size = TimelineMediaDecoder.ThumbnailFrameBytes;
        if (bytes.Length == 0 || bytes.Length % size != 0 || bytes.Length / size > maximum ||
            single && bytes.Length != size) return null;
        var frames = new byte[bytes.Length / size][];
        for (var i = 0; i < frames.Length; i++)
            frames[i] = bytes.AsSpan(i * size, size).ToArray();
        return frames;
    }
}
