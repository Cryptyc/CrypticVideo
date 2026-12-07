using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal enum PreviewCacheState { Queued, Rendering, Ready, Failed }
internal sealed record PreviewCacheRange(double Start, double End, PreviewCacheState State);

/// <summary>
/// Content-addressed, disk-backed lossless composite preview. Every segment's
/// identity is derived from its exact visual filter graph, FFmpeg input seeks,
/// chosen proxies and source file timestamps/sizes, not the global edit
/// revision. An edit to another portion of the timeline therefore preserves
/// unrelated rendered segments, including across application restarts.
///
/// One low-priority FFmpeg process at a time pre-renders segments around the
/// playhead. Finished files are atomically published; incomplete files are
/// never playable. The foreground player may read a segment at any time.
/// </summary>
internal sealed class BackgroundPreviewCache : IDisposable
{
    public const int SegmentFrames = 180; // Six seconds at 30 FPS.
    private const int MaxKnownSegments = 80;
    private const string FingerprintVersion = "cv-composite-bgra-ffv1-v1";

    internal sealed record Segment(int StartFrame, int FrameCount, SequenceFrameRate Rate,
        string Key, string FilePath, RenderSequence Slice, string Graph)
    {
        public double Fps => Rate.Value;
        public double Start => StartFrame / (double)Fps;
        public double End => (StartFrame + FrameCount) / (double)Fps;
    }

    private readonly object _gate = new();
    private readonly string _folder;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Task _worker;
    private List<Segment> _pending = new();
    private Dictionary<int, Segment> _known = new();
    private readonly HashSet<string> _failed = new(StringComparer.Ordinal);
    private CancellationTokenSource? _activeCancellation;
    private Task? _activeTask;
    private string? _activeKey;
    private int _activeTileIndex = -1;
    private bool _foregroundBusy;
    private bool _gpuFirstPlayback;
    private bool _pressureThrottled;
    private long _clearVersion;
    private bool _enabled;
    private int _limitMb;
    private bool _disposed;
    private double _estimatedTileRenderSeconds;

    // Optional, internal test seam. The real FFmpeg job still runs when
    // this delegate returns, and cancellation is the real worker token.
    // Enables deterministic cancellation tests without racing process
    // startup on an unusually fast Windows machine.
    internal Func<Segment, CancellationToken, Task>? BeforeRenderAsync { get; set; }

    public event Action? Changed;

    public BackgroundPreviewCache(bool enabled = true, int limitMb = 2048,
        string? folder = null)
    {
        _folder = folder ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CrypticVideo", "render-cache");
        _limitMb = Math.Clamp(limitMb, 256, 16384);
        try
        {
            Directory.CreateDirectory(_folder);
            _enabled = enabled;
        }
        catch (IOException) { _enabled = false; }
        catch (UnauthorizedAccessException) { _enabled = false; }
        _worker = Task.Run(WorkerAsync);
        // Reopen a previous session within the configured budget without
        // blocking the window; abandoned partial files expire after one day.
        _ = Task.Run(Prune);
    }

    public bool Enabled { get { lock (_gate) return _enabled && !_disposed; } }
    public int LimitMb { get { lock (_gate) return _limitMb; } }
    /// <summary>EWMA of successfully completed FFV1 tile jobs, including
    /// process startup. Read while planning a future tile; never block the
    /// viewer or use this value to create an additional render worker.</summary>
    internal double EstimatedTileRenderSeconds
    {
        get { lock (_gate) return _estimatedTileRenderSeconds; }
    }

    /// <summary>Foreground video and interactive scrubbing always outrank
    /// low-priority FFV1 generation. Keep completed files and the planned
    /// tile list; cancel only an unfinished job. No new renderer/worker
    /// process is created while suspended.</summary>
    internal void SetForegroundDemand(bool interactiveSeek, bool gpuFirstPlayback,
        int? foregroundTile = null, bool sustainedScrub = false)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var wasSuspended = SuspendedLocked();
            _foregroundBusy = interactiveSeek;
            _gpuFirstPlayback = gpuFirstPlayback;
            // A single nearby frame-step may borrow a busy CPU for a
            // moment, but must not destroy an expensive, still-valid tile.
            // Three quick seeks constitute a drag and preempt it. Test
            // this on every seek, not just the initial suspension edge.
            var preempt = gpuFirstPlayback || interactiveSeek &&
                PreviewSchedulingPolicy.PreemptForForeground(
                    _activeTileIndex, foregroundTile, sustainedScrub);
            if (SuspendedLocked() && preempt &&
                _activeCancellation is { IsCancellationRequested: false } active)
            {
                active.Cancel();
                RendererProfiler.Observe("Cache foreground preemptions", 1);
            }
            if (!SuspendedLocked() && wasSuspended) Wake();
        }
    }

    /// <summary>Reversible pressure response; does not evict completed
    /// cache data or abandon planned tiles.</summary>
    internal void SetPlaybackPressure(bool throttled)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var wasSuspended = SuspendedLocked();
            _pressureThrottled = throttled;
            if (SuspendedLocked() && !wasSuspended)
                _activeCancellation?.Cancel();
            else if (!SuspendedLocked() && wasSuspended)
                Wake();
        }
    }

    internal bool RenderingSuspended
    {
        get { lock (_gate) return SuspendedLocked(); }
    }

    private bool SuspendedLocked() =>
        _foregroundBusy || _gpuFirstPlayback || _pressureThrottled;

    public void Configure(bool enabled, int limitMb)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _limitMb = Math.Clamp(limitMb, 256, 16384);
            _enabled = enabled && Directory.Exists(_folder);
            if (!_enabled)
            {
                _pending.Clear();
                _known.Clear();
                _activeCancellation?.Cancel();
            }
            else
            {
                _failed.Clear();
                Wake();
            }
        }
        if (enabled) _ = Task.Run(Prune);
        NotifyChanged();
    }

    /// <summary>
    /// Replan based on the UI thread's immutable RenderSequence snapshot.
    /// Jobs prioritize the current tile plus nearby tiles in the user's
    /// movement direction. Under memory pressure, planning is reduced.
    /// Existing content-addressed FFV1 tiles are reused unchanged.
    /// </summary>
    public void Schedule(RenderSequence sequence, double playhead,
        CancellationToken token = default,
        PreviewSchedulingPolicy.CacheHints hints = default)
    {
        if (!Enabled || sequence.DurationSeconds <= 0) return;
        using var profiling = RendererProfiler.Measure("Cache planning and fingerprinting");
        var fps = sequence.FramesPerSecond;
        var total = TotalFrames(sequence);
        var center = Math.Clamp((int)Math.Floor(playhead * fps / SegmentFrames),
            0, Math.Max(0, (total - 1) / SegmentFrames));
        var tiles = Math.Max(1, (int)Math.Ceiling(
            total / (double)SegmentFrames));
        var priority = PreviewSchedulingPolicy.CachePriority(
            center, tiles, hints);
        int[] older;
        lock (_gate) older = _known.Keys.ToArray();
        // Old tiles remain discoverable on demand by content hash, without
        // rebuilding 80 expensive filter graphs on every minor seek.
        var budget = hints.HighMemoryPressure ? 12 : 32;
        var requested = priority.Concat(older).Where(i => i >= 0 &&
                i < tiles).Distinct().Take(Math.Min(MaxKnownSegments, budget)).ToArray();
        var planned = new Dictionary<int, Segment>();
        foreach (var index in requested)
        {
            token.ThrowIfCancellationRequested();
            try { planned[index] = Describe(sequence, index); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or ArgumentException or InvalidOperationException or InvalidDataException
                or NotSupportedException)
            {
                // A broken source/effect is still reported by the live player.
                // Do not block normal editing or the rest of the cache.
            }
        }

        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_disposed || !_enabled) return;
            _known = planned;
            _pending = priority.Where(planned.ContainsKey)
                .Select(i => planned[i])
                // Keep even the currently active key in the pending
                // plan: a foreground seek or pressure change can cancel
                // that FFmpeg render while its old active key is still
                // registered. The single worker will retry after cleanup.
                // If the active job succeeds, Ready() skips it instead.
                .Where(segment => !Ready(segment) && !_failed.Contains(segment.Key))
                .DistinctBy(segment => segment.Key).ToList();
            if (_activeKey is not null &&
                PreviewSchedulingPolicy.PreemptChangedCacheJob(
                    _activeTileIndex, center, _activeKey,
                    planned.TryGetValue(_activeTileIndex, out var expected)
                        ? expected.Key : null))
            {
                _activeCancellation?.Cancel();
                RendererProfiler.Observe("Cache obsolete graph preemptions", 1);
            }
            if (!SuspendedLocked()) Wake();
        }
        NotifyChanged();
    }

    public IReadOnlyList<PreviewCacheRange> Ranges
    {
        get
        {
            lock (_gate)
            {
                if (!_enabled) return Array.Empty<PreviewCacheRange>();
                return _known.Values.OrderBy(x => x.StartFrame)
                    .Select(segment => new PreviewCacheRange(segment.Start,
                        segment.End,
                        Ready(segment) ? PreviewCacheState.Ready :
                        _failed.Contains(segment.Key) ? PreviewCacheState.Failed :
                        _activeKey == segment.Key ? PreviewCacheState.Rendering :
                        PreviewCacheState.Queued)).ToArray();
            }
        }
    }

    /// <summary>Find an exact, completed segment containing a timeline frame.</summary>
    public bool TryGet(RenderSequence sequence, double time,
        out Segment? segment, out int frameOffset)
    {
        segment = null;
        frameOffset = 0;
        if (!Enabled || time < 0 || time >= sequence.DurationSeconds) return false;
        var fps = sequence.FramesPerSecond;
        var frame = Math.Max(0, (int)Math.Round(time * fps));
        var index = frame / SegmentFrames;
        if (index * SegmentFrames >= TotalFrames(sequence)) return false;
        try
        {
            var candidate = Describe(sequence, index);
            if (!Ready(candidate)) return false;
            segment = candidate;
            frameOffset = frame - candidate.StartFrame;
            Touch(candidate.FilePath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or InvalidDataException
            or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>End the live FFmpeg window before the next ready cache tile.</summary>
    public double SecondsUntilNextReady(RenderSequence sequence,
        double position, double maximumSeconds)
    {
        if (!Enabled) return maximumSeconds;
        var fps = sequence.FramesPerSecond;
        var now = Math.Max(0, (int)Math.Round(position * fps));
        var next = (now / SegmentFrames + 1) * SegmentFrames;
        var end = Math.Min(TotalFrames(sequence),
            now + (int)Math.Ceiling(maximumSeconds * fps));
        for (var frame = next; frame < end; frame += SegmentFrames)
        {
            if (TryGet(sequence, frame / (double)fps, out _, out _))
                return Math.Max(1.0 / fps, (frame - now) / (double)fps);
        }
        return maximumSeconds;
    }

    public void InvalidateFile(Segment segment)
    {
        try { File.Delete(segment.FilePath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        NotifyChanged();
    }

    public void ResetProject()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _pending.Clear();
            _known.Clear();
            _activeCancellation?.Cancel();
        }
        NotifyChanged();
    }

    public async Task ClearAsync()
    {
        Task? active;
        lock (_gate)
        {
            if (_disposed) return;
            _clearVersion++;
            _pending.Clear();
            _known.Clear();
            _failed.Clear();
            _activeCancellation?.Cancel();
            active = _activeTask;
        }
        if (active is not null)
        {
            try { await active.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException
                or IOException or InvalidOperationException) { }
        }
        try
        {
            foreach (var file in Directory.EnumerateFiles(_folder))
                TryDelete(file);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        NotifyChanged();
    }

    private static int TotalFrames(RenderSequence sequence) =>
        Math.Max(1, (int)Math.Ceiling(
            sequence.DurationSeconds * sequence.FramesPerSecond - .0001));

    private Segment Describe(RenderSequence sequence, int index)
    {
        var start = index * SegmentFrames;
        var total = TotalFrames(sequence);
        if (start < 0 || start >= total)
            throw new ArgumentOutOfRangeException(nameof(index));
        var count = Math.Min(SegmentFrames, total - start);
        var fps = sequence.FramesPerSecond;
        var slice = TimelinePreviewGraph.ForVideo(TimelinePreviewGraph.Slice(
            sequence, start / (double)fps, count / (double)fps));
        var graph = TimelinePreviewGraph.VideoFilter(slice);

        var fingerprint = new StringBuilder(graph.Length + 512);
        fingerprint.Append(FingerprintVersion).Append('\n').Append(sequence.FrameRate.Ffmpeg)
            .Append('\n').Append(graph);
        foreach (var clip in TimelineNestedGraph.LeafInputs(slice))
        {
            var input = !clip.IsAudio && clip.PreviewVideoPath is { Length: > 0 }
                ? clip.PreviewVideoPath : clip.SourcePath;
            var (seek, span) = TimeRemapFilterBuilder.InputSpan(
                clip, fps);
            fingerprint.Append('\n').Append(Path.GetFullPath(input))
                .Append('|').Append(seek.ToString("R", CultureInfo.InvariantCulture))
                .Append('|').Append(span.ToString("R", CultureInfo.InvariantCulture))
                .Append('|').Append(clip.IsStillImage);
            var file = new FileInfo(input);
            fingerprint.Append('|').Append(file.Exists ? file.Length : -1)
                .Append('|').Append(file.Exists ? file.LastWriteTimeUtc.Ticks : 0);
        }
        var hash = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(fingerprint.ToString()))).ToLowerInvariant();
        return new Segment(start, count, sequence.FrameRate, hash,
            Path.Combine(_folder, hash + ".mkv"), slice, graph);
    }

    private static bool Ready(Segment segment)
    {
        try { return new FileInfo(segment.FilePath) is { Exists: true, Length: > 1024 }; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static void Touch(string path)
    {
        try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void Wake()
    {
        if (_wake.CurrentCount == 0)
            try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    private async Task WorkerAsync()
    {
        try
        {
            while (!_shutdown.IsCancellationRequested)
            {
                Segment? job;
                CancellationTokenSource? cancellation = null;
                long version = 0;
                lock (_gate)
                {
                    job = SuspendedLocked() ? null : _pending.FirstOrDefault();
                    if (job is not null)
                    {
                        _pending.RemoveAt(0);
                        if (Ready(job) || _failed.Contains(job.Key)) job = null;
                        else
                        {
                            cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                                _shutdown.Token);
                            _activeCancellation = cancellation;
                            _activeKey = job.Key;
                            _activeTileIndex = job.StartFrame / SegmentFrames;
                            version = _clearVersion;
                        }
                    }
                }
                if (job is null || cancellation is null)
                {
                    bool hasMore;
                    lock (_gate) hasMore =
                        !SuspendedLocked() && _pending.Count > 0;
                    if (!hasMore) await _wake.WaitAsync(_shutdown.Token);
                    continue;
                }

                NotifyChanged();
                var startedAt = Stopwatch.GetTimestamp();
                Task task = RenderSegmentAsync(job, version, cancellation.Token);
                lock (_gate) _activeTask = task;
                try
                {
                    await task;
                    if (!cancellation.IsCancellationRequested && Ready(job))
                    {
                        var seconds = Stopwatch.GetElapsedTime(startedAt)
                            .TotalSeconds;
                        lock (_gate)
                            if (seconds > 0 && double.IsFinite(seconds))
                                _estimatedTileRenderSeconds =
                                    _estimatedTileRenderSeconds <= 0
                                        ? seconds
                                        : .25 * Math.Min(seconds, 60) +
                                          .75 * _estimatedTileRenderSeconds;
                        RendererProfiler.Observe(
                            "FFV1 cache completed tile wall ms",
                            seconds * 1000);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception)
                {
                    lock (_gate)
                    {
                        if (!cancellation.IsCancellationRequested)
                            _failed.Add(job.Key);
                    }
                }
                finally
                {
                    lock (_gate)
                    {
                        _activeKey = null;
                        _activeTileIndex = -1;
                        _activeCancellation = null;
                        _activeTask = null;
                    }
                    cancellation.Dispose();
                    NotifyChanged();
                    // Immediately pick the next priority job, if any.
                    lock (_gate)
                        if (_pending.Count > 0 && !SuspendedLocked()) Wake();
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RenderSegmentAsync(Segment segment, long version,
        CancellationToken token)
    {
        using var profiling = RendererProfiler.Measure("Background cache tile render");
        Directory.CreateDirectory(_folder);
        var temp = Path.Combine(_folder,
            segment.Key + "." + Guid.NewGuid().ToString("N") + ".partial.mkv");
        string? script = null;
        ChildProcess? child = null;
        try
        {
            if (BeforeRenderAsync is { } before)
                await before(segment, token);
            token.ThrowIfCancellationRequested();
            script = Path.Combine(Path.GetTempPath(),
                "crypticvideo-cache-" + Guid.NewGuid().ToString("N") + ".txt");
            await File.WriteAllTextAsync(script, segment.Graph, token);
            var info = new ProcessStartInfo
            {
                FileName = FfmpegMediaService.FindTool("ffmpeg"),
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true
            };
            foreach (var arg in new[] { "-hide_banner", "-loglevel", "error",
                "-nostdin", "-filter_complex_threads", "2" })
                info.ArgumentList.Add(arg);
            foreach (var clip in TimelineNestedGraph.LeafInputs(segment.Slice))
            {
                var input = !clip.IsAudio && clip.PreviewVideoPath is { Length: > 0 }
                    ? clip.PreviewVideoPath : clip.SourcePath;
                info.ArgumentList.Add("-threads");
                info.ArgumentList.Add("2");
                if (clip.IsStillImage)
                {
                    info.ArgumentList.Add("-loop");
                    info.ArgumentList.Add("1");
                    info.ArgumentList.Add("-framerate");
                    info.ArgumentList.Add(segment.Rate.Ffmpeg);
                }
                var (seek, span) = TimeRemapFilterBuilder.InputSpan(
                    clip, segment.Fps);
                if (!clip.IsStillImage)
                {
                    info.ArgumentList.Add("-ss");
                    info.ArgumentList.Add(seek.ToString("0.######",
                        CultureInfo.InvariantCulture));
                }
                info.ArgumentList.Add("-t");
                info.ArgumentList.Add(span.ToString("0.######",
                    CultureInfo.InvariantCulture));
                info.ArgumentList.Add("-i");
                info.ArgumentList.Add(input);
            }
            foreach (var arg in new[] {
                "-/filter_complex", script, "-map", "[vout]", "-an",
                "-c:v", "ffv1", "-level", "3", "-pix_fmt", "bgra",
                "-frames:v", segment.FrameCount.ToString(CultureInfo.InvariantCulture),
                "-f", "matroska", "-y", temp })
                info.ArgumentList.Add(arg);

            token.ThrowIfCancellationRequested();
            child = ChildProcess.Start(info, "preview cache FFmpeg", token);
            var process = child.Process;
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception ex) when (ex is InvalidOperationException or
                System.ComponentModel.Win32Exception) { }
            await process.WaitForExitAsync(token);
            var message = await child.Errors;
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0 || !File.Exists(temp) ||
                new FileInfo(temp).Length <= 1024)
                throw new InvalidOperationException(
                    "Background preview render failed: " + message);

            lock (_gate)
            {
                if (_clearVersion != version || !_enabled || _disposed)
                    return; // Clear/disable must not resurrect old cache files.
                File.Move(temp, segment.FilePath, overwrite: true);
            }
            Touch(segment.FilePath);
            Prune();
        }
        finally
        {
            child?.Dispose();
            TryDelete(temp);
            if (script is not null) TryDelete(script);
        }
    }

    private void Prune()
    {
        try
        {
            // Partial outputs from an interrupted previous session are
            // never publishable. Don't touch another active process's job.
            foreach (var leftover in Directory.EnumerateFiles(_folder, "*.partial.mkv"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(leftover) < DateTime.UtcNow.AddDays(-1))
                        TryDelete(leftover);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            var files = new DirectoryInfo(_folder).EnumerateFiles("*.mkv")
                .Where(x => !x.Name.EndsWith(".partial.mkv", StringComparison.Ordinal))
                .OrderBy(x => x.LastAccessTimeUtc).ToArray();
            var bytes = files.Sum(x => x.Length);
            long maximum;
            lock (_gate) maximum = _limitMb * 1024L * 1024L;
            foreach (var file in files)
            {
                if (bytes <= maximum) break;
                try
                {
                    var length = file.Length;
                    file.Delete();
                    bytes -= length;
                }
                catch (IOException) { } // Active playback might hold the file.
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void NotifyChanged() => Changed?.Invoke();

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _enabled = false;
            _pending.Clear();
            _activeCancellation?.Cancel();
            _shutdown.Cancel();
            Wake();
        }
    }
}
