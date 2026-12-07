using System.Diagnostics;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Dialog-scoped, serialized source decoder and LRU of raw preview
/// frames. Only known conformed CFR media on its source grid can reuse a
/// native-cadence pipe. All other requests retain exact timestamp seeks.
/// All methods are called under the monitor's single decode gate.</summary>
internal sealed class TrimSourceFrameCache : IDisposable
{
    internal const int MaximumFrames = 16;
    internal const int MaximumPipes = 4;
    internal const int WindowFrames = 24;
    private readonly record struct SourceKey(string Path, long Size, long WriteTicks);
    private readonly record struct FrameKey(SourceKey Source, long Microseconds);
    private sealed class Pipe
    {
        public required Process Process;
        public required Task<string> Errors;
        public required double Fps;
        public required long Next;
        public required long Last;
        public long Used;
        public long LastActivity;
    }
    private readonly Dictionary<FrameKey, (byte[] Pixels, long Used)> _frames = new();
    private readonly Dictionary<SourceKey, Pipe> _pipes = new();
    private readonly HashSet<SourceKey> _failedPipes = new();
    private long _access;
    private bool _disposed;

    internal static bool CanStream(MediaAsset media, double seconds, out long frame)
    {
        frame = 0;
        var fps = media.FramesPerSecond;
        // Conform produces CFR media; arbitrary camera/VFR sources must not
        // be assigned synthetic frame indices based on average FPS.
        if (!media.IsConformed || media.IsStillImage || !double.IsFinite(fps) ||
            fps < 1 || fps > 240 || !double.IsFinite(seconds) || seconds < 0 ||
            !double.IsFinite(media.DurationSeconds) ||
            seconds >= media.DurationSeconds - 1e-7) return false;
        var scaled = seconds * fps;
        if (scaled > long.MaxValue / 2 || Math.Abs(scaled - Math.Round(scaled)) > 1e-5)
            return false;
        frame = (long)Math.Round(scaled);
        return true;
    }

    private static FrameKey Key(SourceKey source, double seconds) =>
        new(source, (long)Math.Round(seconds * 1000000));

    private void Store(FrameKey key, byte[] pixels)
    {
        _frames[key] = (pixels, ++_access);
        while (_frames.Count > MaximumFrames)
            _frames.Remove(_frames.MinBy(e => e.Value.Used).Key);
    }

    private void ClosePipe(SourceKey key)
    {
        if (!_pipes.Remove(key, out var pipe)) return;
        FfmpegMediaService.Kill(pipe.Process);
        pipe.Process.Dispose();
        // Observe stderr completion even when cancellation kills the child.
        _ = pipe.Errors.ContinueWith(t => { _ = t.Exception; },
            TaskContinuationOptions.OnlyOnFaulted);
    }

    internal async Task<byte[]?> ReadAsync(MediaAsset media, double seconds, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        token.ThrowIfCancellationRequested();
        var file = new FileInfo(media.FilePath);
        if (!file.Exists) return null;
        var source = new SourceKey(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks);
        foreach (var old in _pipes.Keys.Where(k => k.Path == source.Path && k != source).ToArray())
            ClosePipe(old);
        var key = Key(source, seconds);
        if (_frames.TryGetValue(key, out var cached))
        {
            _frames[key] = (cached.Pixels, ++_access);
            RendererProfiler.CacheHit();
            return cached.Pixels;
        }

        if (CanStream(media, seconds, out var target) && !_failedPipes.Contains(source))
        {
            try
            {
                var fps = media.FramesPerSecond;
                if (!_pipes.TryGetValue(source, out var pipe) || pipe.Fps != fps ||
                    target < pipe.Next || target > pipe.Last || target - pipe.Next > 8)
                {
                    ClosePipe(source);
                    while (_pipes.Count >= MaximumPipes)
                        ClosePipe(_pipes.MinBy(e => e.Value.Used).Key);
                    // Start just before the desired CFR frame to avoid
                    // decimal seek rounding skipping the requested sample.
                    var seek = Math.Max(0, (target - .25) / fps);
                    var process = FfmpegMediaService.StartVideo(source.Path, seek,
                        WindowFrames / fps, singleFrame: false, exactSource: true);
                    pipe = new Pipe { Process = process,
                        Errors = ChildProcess.ReadTailAsync(process.StandardError, ChildProcess.ErrorTailChars),
                        Fps = fps, Next = target, Last = target + WindowFrames - 1,
                        Used = ++_access, LastActivity = Stopwatch.GetTimestamp() };
                    _pipes.Add(source, pipe);
                }
                else RendererProfiler.Observe("Trim monitor decoder reused", 1);

                byte[]? pixels = null;
                while (pipe.Next <= target)
                {
                    pixels = new byte[FfmpegMediaService.FrameByteCount];
                    await ScrubProcessWatchdog.ReadFrameAsync(pipe.Process, pixels, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    Store(Key(source, pipe.Next / fps), pixels);
                    pipe.Next++;
                }
                pipe.Used = ++_access;
                pipe.LastActivity = Stopwatch.GetTimestamp();
                if (pipe.Next > pipe.Last) ClosePipe(source);
                if (pixels is not null)
                {
                    Store(key, pixels);
                    return pixels;
                }
            }
            catch (OperationCanceledException) { ClosePipe(source); throw; }
            catch (Exception ex)
            {
                ClosePipe(source);
                token.ThrowIfCancellationRequested();
                _failedPipes.Add(source);
                DiagnosticsLog.LogIgnored("Trim monitor CFR stream; falling back to timestamp seek", ex);
            }
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(ScrubProcessWatchdog.FrameReadLimit);
        try
        {
            var pixels = await FfmpegMediaService.DecodeStillAsync(source.Path, seconds,
                deadline.Token, exactSource: true).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (pixels is not null && pixels.Length >= FfmpegMediaService.FrameByteCount)
                Store(key, pixels);
            return pixels;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Source frame decode timed out.");
        }
    }

    internal void ReleaseIdlePipes()
    {
        if (_disposed) return;
        foreach (var key in _pipes.Where(e =>
            Stopwatch.GetElapsedTime(e.Value.LastActivity) >= TimeSpan.FromSeconds(2))
            .Select(e => e.Key).ToArray())
            ClosePipe(key);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var key in _pipes.Keys.ToArray()) ClosePipe(key);
        _frames.Clear();
        _failedPipes.Clear();
    }
}
