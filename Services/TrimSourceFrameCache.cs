using System.Diagnostics;
using System.Threading.Channels;
using System.Text.RegularExpressions;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Bounded dialog-scoped source windows. Verify decoded PTS before
/// indexing frames, and allow distant edges to retain independent windows.</summary>
internal sealed class TrimSourceFrameCache : IDisposable
{
    internal const int MaximumFrames = 16;
    internal const int MaximumPipes = 4;
    internal const int WindowFrames = 24;
    internal sealed record DecodedSourceFrame(byte[] Pixels, double Time);
    private readonly record struct SourceKey(string Path, long Size, long WriteTicks, string Generation);
    private readonly record struct FrameKey(SourceKey Source, long Microseconds);
    private sealed class Pipe
    {
        public required SourceKey Source;
        public required Process Process;
        public required Channel<double> Timestamps;
        public required Task Reader;
        public required double Fps;
        public required long Next;
        public required long Last;
        public long Used;
        public long LastActivity;
    }
    private readonly Dictionary<FrameKey, (DecodedSourceFrame Frame, long Used)> _frames = new();
    private readonly List<Pipe> _pipes = new();
    private readonly HashSet<SourceKey> _failedPipes = new();
    private long _access;
    private bool _disposed;
    internal int VerifiedStreamFrames { get; private set; }
    internal int ReusedWindows { get; private set; }
    internal int OpenWindowCount => _pipes.Count;

    internal static bool CanStream(MediaAsset media, double seconds, out long frame)
    {
        frame = 0;
        var fps = media.FramesPerSecond;
        if (!media.IsConformed || media.IsStillImage || !double.IsFinite(fps) ||
            fps < 1 || fps > 240 || !double.IsFinite(seconds) || seconds < 0 ||
            !double.IsFinite(media.DurationSeconds) || seconds >= media.DurationSeconds - 1e-7) return false;
        var scaled = seconds * fps;
        if (scaled > long.MaxValue / 2 || Math.Abs(scaled - Math.Round(scaled)) > 1e-5)
            return false;
        frame = (long)Math.Round(scaled);
        return true;
    }

    internal static bool MatchesGrid(double pts, long frame, double fps) =>
        double.IsFinite(pts) && double.IsFinite(fps) && fps > 0 &&
        Math.Abs(pts - frame / fps) <= Math.Min(.0015, .2 / fps);

    private static FrameKey Key(SourceKey source, double seconds) =>
        new(source, (long)Math.Round(seconds * 1000000));

    private void Store(FrameKey key, DecodedSourceFrame frame)
    {
        _frames[key] = (frame, ++_access);
        while (_frames.Count > MaximumFrames)
            _frames.Remove(_frames.MinBy(e => e.Value.Used).Key);
    }

    // Integer PTS and input timebase retain precision on long sources.
    private static readonly Regex TimeBase = new(@"config in time_base:\s*(\d+)/(\d+)", RegexOptions.Compiled);
    private static readonly Regex FramePts = new(@"\bn:\s*\d+\s+pts:\s*(-?\d+)\s+pts_time:", RegexOptions.Compiled);
    private static async Task ReadTimestampsAsync(Process process, ChannelWriter<double> writer)
    {
        double scale = double.NaN;
        try
        {
            while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (!line.Contains("showinfo", StringComparison.Ordinal)) continue;
                var config = TimeBase.Match(line);
                if (config.Success && long.TryParse(config.Groups[1].Value, out var numerator) &&
                    long.TryParse(config.Groups[2].Value, out var denominator) && denominator > 0)
                    scale = numerator / (double)denominator;
                var match = FramePts.Match(line);
                if (match.Success && long.TryParse(match.Groups[1].Value, out var pts))
                    writer.TryWrite(pts * scale);
            }
            writer.TryComplete();
        }
        catch (Exception ex) { writer.TryComplete(ex); }
    }

    private static Pipe OpenPipe(SourceKey source, double seek, double fps, long next, int count)
    {
        var process = FfmpegMediaService.StartVideo(source.Path, seek, 0,
            singleFrame: count == 1, exactSource: true, verifiedSourceFrames: count);
        // FFmpeg bounds the number of output frames; drain metadata separately
        // so a full stderr pipe cannot stall stdout.
        var channel = Channel.CreateUnbounded<double>();
        return new Pipe { Source = source, Process = process, Timestamps = channel,
            Reader = ReadTimestampsAsync(process, channel.Writer), Fps = fps,
            Next = next, Last = next + count - 1, LastActivity = Stopwatch.GetTimestamp() };
    }

    private void ClosePipe(Pipe pipe)
    {
        _pipes.Remove(pipe);
        try { FfmpegMediaService.Kill(pipe.Process); }
        catch (Exception ex) { DiagnosticsLog.LogIgnored("Trim decoder kill", ex); }
        try { pipe.Process.Dispose(); }
        catch (Exception ex) { DiagnosticsLog.LogIgnored("Trim decoder process disposal", ex); }
        _ = pipe.Reader.ContinueWith(t => { _ = t.Exception; },
            TaskContinuationOptions.OnlyOnFaulted);
    }

    private static async Task<DecodedSourceFrame> ReadVerifiedAsync(Pipe pipe, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(ScrubProcessWatchdog.FrameReadLimit);
        var pixels = new byte[FfmpegMediaService.FrameByteCount];
        try
        {
            await ScrubProcessWatchdog.ReadFrameAsync(pipe.Process, pixels, deadline.Token).ConfigureAwait(false);
            var pts = await pipe.Timestamps.Reader.ReadAsync(deadline.Token).ConfigureAwait(false);
            if (!double.IsFinite(pts) || pts < -1e-6)
                throw new InvalidDataException("Source decoder did not report a valid frame timestamp.");
            return new DecodedSourceFrame(pixels, Math.Max(0, pts));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Verified source frame decode timed out.");
        }
    }

    internal async Task<DecodedSourceFrame?> ReadFrameAsync(MediaAsset media, double seconds, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        token.ThrowIfCancellationRequested();
        if (!double.IsFinite(seconds) || seconds < 0) return null;
        var file = new FileInfo(media.FilePath);
        if (!file.Exists) return null;
        var source = new SourceKey(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks, media.SourceGeneration);
        foreach (var old in _pipes.Where(p => p.Source.Path == source.Path && p.Source != source).ToArray())
            ClosePipe(old);
        foreach (var stale in _frames.Keys.Where(k => k.Source.Path == source.Path && k.Source != source).ToArray())
            _frames.Remove(stale);
        _failedPipes.RemoveWhere(k => k.Path == source.Path && k != source);
        if (_failedPipes.Count >= 64) _failedPipes.Clear();
        var key = Key(source, seconds);
        if (_frames.TryGetValue(key, out var cached))
        {
            _frames[key] = (cached.Frame, ++_access);
            RendererProfiler.CacheHit();
            return cached.Frame;
        }

        if (CanStream(media, seconds, out var target) && !_failedPipes.Contains(source))
        {
            Pipe? pipe = null;
            try
            {
                var fps = media.FramesPerSecond;
                pipe = _pipes.Where(p => p.Source == source && p.Fps == fps &&
                    target >= p.Next && target <= p.Last && target - p.Next <= 8)
                    .OrderByDescending(p => p.Next).FirstOrDefault();
                if (pipe is null)
                {
                    while (_pipes.Count >= MaximumPipes)
                        ClosePipe(_pipes.MinBy(p => p.Used)!);
                    pipe = OpenPipe(source, Math.Max(0, (target - .25) / fps), fps, target, WindowFrames);
                    _pipes.Add(pipe);
                }
                else
                {
                    ReusedWindows++;
                    RendererProfiler.Observe("Trim monitor decoder reused", 1);
                }

                DecodedSourceFrame? frame = null;
                while (pipe.Next <= target)
                {
                    frame = await ReadVerifiedAsync(pipe, token).ConfigureAwait(false);
                    if (!MatchesGrid(frame.Time, pipe.Next, fps))
                        throw new InvalidDataException("Decoded PTS does not match the expected CFR frame.");
                    token.ThrowIfCancellationRequested();
                    Store(Key(source, pipe.Next / fps), frame);
                    VerifiedStreamFrames++;
                    pipe.Next++;
                }
                pipe.Used = ++_access;
                pipe.LastActivity = Stopwatch.GetTimestamp();
                if (pipe.Next > pipe.Last) ClosePipe(pipe);
                if (frame is not null)
                {
                    Store(key, frame);
                    return frame;
                }
            }
            catch (OperationCanceledException) { if (pipe is not null) ClosePipe(pipe); throw; }
            catch (Exception ex)
            {
                if (pipe is not null) ClosePipe(pipe);
                token.ThrowIfCancellationRequested();
                _failedPipes.Add(source);
                DiagnosticsLog.LogIgnored("Trim monitor CFR verification; using timestamp probe", ex);
            }
        }

        if (media.IsStillImage)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(ScrubProcessWatchdog.FrameReadLimit);
            var pixels = await FfmpegMediaService.DecodeStillAsync(source.Path, 0,
                deadline.Token, exactSource: true).ConfigureAwait(false);
            if (pixels is null) return null;
            var image = new DecodedSourceFrame(pixels, 0);
            Store(key, image);
            return image;
        }
        // Non-grid and VFR sources are resolved from actual video timestamps.
        var verifiedTime = await FfmpegMediaService.ProbeVideoFrameTimeAsync(media, seconds, token).ConfigureAwait(false);
        if (verifiedTime is not double timestamp) return null;
        while (_pipes.Count >= MaximumPipes)
            ClosePipe(_pipes.MinBy(p => p.Used)!);
        var exact = OpenPipe(source, Math.Max(0, timestamp - .000002), 0, 0, 1);
        try
        {
            var frame = await ReadVerifiedAsync(exact, token).ConfigureAwait(false);
            if (Math.Abs(frame.Time - timestamp) > .00001)
                throw new InvalidDataException("Decoded source timestamp did not match the probed frame.");
            Store(key, frame);
            return frame;
        }
        finally { ClosePipe(exact); }
    }

    internal async Task<byte[]?> ReadAsync(MediaAsset media, double seconds, CancellationToken token) =>
        (await ReadFrameAsync(media, seconds, token).ConfigureAwait(false))?.Pixels;

    internal void ReleaseIdlePipes()
    {
        if (_disposed) return;
        foreach (var pipe in _pipes.Where(p =>
            Stopwatch.GetElapsedTime(p.LastActivity) >= TimeSpan.FromSeconds(2)).ToArray())
            ClosePipe(pipe);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var pipe in _pipes.ToArray()) ClosePipe(pipe);
        _frames.Clear();
        _failedPipes.Clear();
    }
}
