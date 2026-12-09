using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal enum ProxyState { Queued, Building, Ready, Failed, Cleared }

internal sealed record ProxyUpdate(string Name, ProxyState State,
    double Fraction = 0, string? Error = null);

/// <summary>
/// Source-only, lightweight, constant-frame-rate video proxies. The audio
/// mixer and final MP4 renderer always read the original input media.
///
/// Cache filenames include canonical source path, size, last-write time,
/// and proxy recipe version. An incomplete encode is never marked ready.
/// One low-priority FFmpeg process at a time keeps editing responsive.
/// </summary>
internal sealed class ProxyMediaService : IDisposable
{
    internal const int ProxyFramesPerSecond = 30;
    private const string RecipeVersion = "mpeg4-960x540-30fps-v1";
    private const long MaxCacheBytes = 4L * 1024 * 1024 * 1024;
    private const long MinimumReadyBytes = 1024;
    private readonly record struct Job(string Key, string Source, string Destination,
        string Name, double Duration, int Epoch, string? PortableSource = null);
    private readonly object _gate = new();
    private readonly HashSet<string> _scheduled = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<Job> _channel = Channel.CreateUnbounded<Job>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly SemaphoreSlim _encoder = new(1, 1);
    private readonly CancellationTokenSource _closing = new();
    private CancellationTokenSource? _activeBatch;
    private Task? _activeBatchCancellation;
    private CancellationTokenSource _batch = new();
    private readonly Task _worker;
    private bool _enabled = true;
    private bool _disposed;
    private int _epoch;
    private int _readyRevision;
    private string? _portableProjectDirectory;

    public string CacheDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "ProxyCache");
    public event Action<ProxyUpdate>? Changed;
    public bool Enabled { get { lock (_gate) return _enabled; } }
    public int Revision => Volatile.Read(ref _readyRevision);
    internal int RetiringGenerationCount
    {
        get { lock (_gate) return _activeBatchCancellation is null ? 0 : 1; }
    }

    public ProxyMediaService()
    {
        _worker = Task.Run(async () =>
        {
            TrimOldCache();
            await RunQueueAsync();
        });
    }

    /// <summary>
    /// HD and UHD assets benefit most. Audio-only files are never proxied.
    /// Source aspect ratio is preserved; black padding would break overlays.
    /// </summary>
    public static bool IsEligible(MediaAsset asset) =>
        asset.HasVideo && !asset.IsStillImage &&
        (long)asset.Width * asset.Height >= 1920L * 1080 &&
        !string.IsNullOrWhiteSpace(asset.FilePath) && !asset.IsMissing;

    public void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_enabled == enabled || _disposed) return;
            _enabled = enabled;
            if (!enabled) CancelPendingLocked();
        }
        Interlocked.Increment(ref _readyRevision);
    }

    /// <summary>Ready proxy lookup independent of the UI playback toggle,
    /// used when collecting existing proxies into a portable archive.</summary>
    internal static string? ReadyProxyForFile(string source)
    {
        var key = Fingerprint(source);
        if (key is null) return null;
        var cache = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CrypticVideo", "ProxyCache", key + ".mp4");
        return IsReady(cache) ? cache : null;
    }

    /// <summary>Portable proxies live beside Project.crypticvideo, and are
    /// opportunistically imported into the normal fingerprinted cache in the
    /// background when media is queued. Existing cached versions win.</summary>
    internal void SetPortableProjectDirectory(string? projectPath)
    {
        lock (_gate)
        {
            _portableProjectDirectory = projectPath is null ? null :
                Path.GetDirectoryName(Path.GetFullPath(projectPath));
        }
    }

    internal void ResetProject()
    {
        lock (_gate)
        {
            if (!_disposed) CancelPendingLocked();
        }
    }

    public string? GetReadyProxy(MediaAsset media)
    {
        if (!Enabled || !IsEligible(media)) return null;
        var key = Fingerprint(media.FilePath);
        if (key is null) return null;
        var path = Path.Combine(CacheDirectory, key + ".mp4");
        return IsReady(path) ? path : null;
    }

    public void Queue(IEnumerable<MediaAsset> assets)
    {
        if (!Enabled) return;
        foreach (var media in assets)
        {
            if (!IsEligible(media)) continue;
            var key = Fingerprint(media.FilePath);
            if (key is null) continue;
            var target = Path.Combine(CacheDirectory, key + ".mp4");
            if (IsReady(target)) continue;
            Job job;
            lock (_gate)
            {
                if (_disposed || !_enabled || !_scheduled.Add(key)) continue;
                var portable = _portableProjectDirectory is null ? null :
                    Path.Combine(_portableProjectDirectory, "Proxies",
                        ProjectArchiveService.ArchiveIdToken(media.Id) + ".mp4");
                if (portable is not null && !IsReady(portable))
                    portable = null;
                job = new Job(key, Path.GetFullPath(media.FilePath), target,
                    media.Name, media.DurationSeconds, _epoch, portable);
            }
            _channel.Writer.TryWrite(job);
            Notify(new ProxyUpdate(media.Name, ProxyState.Queued));
        }
    }

    /// <summary>Cancel pending and active encoding, then clear only our own cache.</summary>
    public async Task ClearAsync(CancellationToken token = default)
    {
        bool restore;
        lock (_gate)
        {
            restore = _enabled;
            _enabled = false;
            CancelPendingLocked();
        }
        try
        {
            // The encoder slot is returned after canceled FFmpeg exits
            // and its temporary file has been removed.
            await _encoder.WaitAsync(token);
            try
            {
                if (Directory.Exists(CacheDirectory))
                {
                    foreach (var file in Directory.EnumerateFiles(CacheDirectory))
                    {
                        if (file.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                            TryDelete(file);
                    }
                }
                Interlocked.Increment(ref _readyRevision);
            }
            finally { _encoder.Release(); }
        }
        finally
        {
            lock (_gate)
            {
                if (!_disposed) _enabled = restore;
            }
            Notify(new ProxyUpdate("Cache", ProxyState.Cleared));
        }
    }

    private void CancelPendingLocked()
    {
        ++_epoch;
        _scheduled.Clear();
        var old = _batch;
        _batch = new CancellationTokenSource();
        if (ReferenceEquals(old, _activeBatch))
            _activeBatchCancellation = old.CancelAsync();
        else
            old.Dispose(); // No worker can register against this generation.
    }

    private async Task RunQueueAsync()
    {
        try
        {
            await foreach (var job in _channel.Reader.ReadAllAsync(_closing.Token))
            {
                CancellationTokenSource batch, linked;
                lock (_gate)
                {
                    if (_disposed || !_enabled || job.Epoch != _epoch)
                        continue;
                    batch = _batch;
                    linked = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token, batch.Token);
                    _activeBatch = batch;
                }
                var batchToken = linked.Token;
                try
                {
                    await _encoder.WaitAsync(batchToken);
                    try
                    {
                        while (!linked.IsCancellationRequested)
                        {
                            // Retain the same job and scheduled key on
                            // preemption. A user clear/disable cancels the
                            // batch and cannot resurrect this generation.
                            using var admission = await GpuWorkloadAdmission.Shared.AcquireAsync(
                                GpuWorkloadAdmission.Work.Proxy, linked.Token);
                            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(
                                linked.Token, admission.Preemption);
                            try
                            {
                                await BuildAsync(job, attempt.Token);
                                break;
                            }
                            catch (Exception ex) when (
                                attempt.IsCancellationRequested &&
                                (ex is OperationCanceledException or IOException or InvalidOperationException) &&
                                admission.Preemption.IsCancellationRequested &&
                                !linked.IsCancellationRequested)
                            {
                                if (!linked.IsCancellationRequested)
                                    Notify(new ProxyUpdate(job.Name, ProxyState.Queued));
                                RendererProfiler.Observe("Proxy preempted", 1);
                            }
                        }
                    }
                    finally { _encoder.Release(); }
                }
                catch (OperationCanceledException) when (batchToken.IsCancellationRequested) { }
                catch (OperationCanceledException)
                {
                    Notify(new ProxyUpdate(job.Name, ProxyState.Failed, Error: "Proxy job cancelled."));
                }
                catch (Exception ex)
                {
                    if (!batchToken.IsCancellationRequested && !_closing.IsCancellationRequested)
                        Notify(new ProxyUpdate(job.Name, ProxyState.Failed, Error: ex.Message));
                }
                finally
                {
                    linked.Dispose();
                    Task? retired;
                    lock (_gate)
                    {
                        // A Clear/Rebuild may have queued a new generation
                        // of the same source while this old job was ending.
                        if (job.Epoch == _epoch) _scheduled.Remove(job.Key);
                        retired = _activeBatchCancellation;
                        _activeBatchCancellation = null;
                        _activeBatch = null;
                    }
                    if (retired is not null)
                    {
                        try { await retired.ConfigureAwait(false); }
                        catch (Exception ex) { DiagnosticsLog.LogIgnored("Proxy batch cancellation", ex); }
                        finally { batch.Dispose(); }
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task BuildAsync(Job job, CancellationToken token)
    {
        if (IsReady(job.Destination)) return;
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(CacheDirectory);
        var staging = Path.Combine(CacheDirectory,
            "." + job.Key + "-" + Guid.NewGuid().ToString("N") + ".tmp.mp4");

        ChildProcess? child = null;
        Task? progressDrain = null;
        try
        {
            if (job.PortableSource is { } portable && IsReady(portable))
            {
                using (var copy = await GlobalResourceManager.Shared.AcquireAsync(
                    GlobalResourceManager.Priority.Low, 1, 2, token, "Import portable proxy"))
                {
                    await using var input = File.OpenRead(portable);
                    await using var output = new FileStream(staging, FileMode.CreateNew,
                        FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous);
                    await input.CopyToAsync(output, copy.Token);
                    copy.Token.ThrowIfCancellationRequested();
                }
                token.ThrowIfCancellationRequested();
                if (!string.Equals(Fingerprint(job.Source), job.Key,
                        StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Media changed while importing its portable proxy.");
                var compatible = false;
                if (IsReady(staging))
                {
                    try
                    {
                        var probe = await FfmpegMediaService.ProbeAsync(staging, token);
                        compatible = probe.HasVideo &&
                            probe.DurationSeconds >= job.Duration - 1.0 &&
                            probe.DurationSeconds <= job.Duration + 1.0;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) when (ex is IOException or InvalidDataException
                        or InvalidOperationException or System.Text.Json.JsonException)
                    {
                        // A copied proxy may have been modified after archive
                        // creation. Fall back to the normal encoder.
                        compatible = false;
                    }
                }
                if (compatible)
                {
                    PublishReady(job, staging, token);
                    Notify(new ProxyUpdate(job.Name, ProxyState.Ready, 1));
                    return;
                }
                TryDelete(staging);
                // Invalid portable cache is never used for playback; create
                // a fresh proxy from the authoritative bundled source.
            }
            var start = new ProcessStartInfo
            {
                FileName = FfmpegMediaService.FindTool("ffmpeg"),
                CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in new[]
            {
                "-hide_banner", "-loglevel", "error", "-nostdin",
                "-stats_period", "1", "-progress", "pipe:1",
                "-threads", "2", "-i", job.Source,
                "-map", "0:v:0", "-an", "-sn", "-dn",
                "-vf", $"fps={ProxyFramesPerSecond},scale=960:540:force_original_aspect_ratio=decrease:force_divisible_by=2,setsar=1",
                "-c:v", "mpeg4", "-q:v", "5", "-g", "30", "-bf", "0",
                "-pix_fmt", "yuv420p", "-threads", "2",
                "-movflags", "+faststart", "-y", staging
            })
                start.ArgumentList.Add(arg);

            child = await ChildProcess.StartScheduledAsync(start, "the FFmpeg proxy encoder", token,
                GlobalResourceManager.Priority.Low, cpu: 2, disk: 2);
            var process = child.Process;
            var execution = child.ExecutionToken;
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Keep going if Windows refuses to lower process priority.
            }
            Notify(new ProxyUpdate(job.Name, ProxyState.Building));
            var errors = child.Errors;
            var progress = progressDrain = ReadProgressAsync(process.StandardOutput, job, execution);

            await process.WaitForExitAsync(execution);
            await Task.WhenAll(errors, progress).WaitAsync(execution);
            execution.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new InvalidOperationException(
                    $"Proxy encoding failed ({process.ExitCode}): {await errors}");
            if (!IsReady(staging))
                throw new InvalidDataException("Proxy encoder produced an empty or invalid video.");

            // The source may have changed during an hour-long conversion.
            if (!string.Equals(Fingerprint(job.Source), job.Key,
                    StringComparison.OrdinalIgnoreCase))
                throw new IOException("Source media changed during proxy generation.");

            PublishReady(job, staging, token);
            Notify(new ProxyUpdate(job.Name, ProxyState.Ready, 1));
        }
        finally
        {
            try
            {
                if (child is not null)
                {
                    // Keep the admission lease until the old process has
                    // exited and both pipes are drained. No overlapping
                    // attempts and no deletion of an open temporary file.
                    await ChildProcess.StopAndWaitAsync(child.Process);
                    try { await child.Errors.WaitAsync(TimeSpan.FromSeconds(5)); }
                    catch (Exception ex) { DiagnosticsLog.LogIgnored("Proxy stderr drain", ex); }
                    if (progressDrain is not null)
                    {
                        try { await progressDrain.WaitAsync(TimeSpan.FromSeconds(5)); }
                        catch (OperationCanceledException) { }
                        catch (Exception ex) { DiagnosticsLog.LogIgnored("Proxy progress drain", ex); }
                    }
                }
            }
            finally
            {
                if (child is not null) await child.DisposeAsync();
                TryDelete(staging);
            }
        }
    }

    private void PublishReady(Job job, string staging, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_disposed || !_enabled || job.Epoch != _epoch)
                throw new OperationCanceledException(token);
            File.Move(staging, job.Destination, overwrite: true);
            Interlocked.Increment(ref _readyRevision);
        }
    }

    private async Task ReadProgressAsync(StreamReader stream, Job job,
        CancellationToken token)
    {
        string? line;
        while ((line = await stream.ReadLineAsync(token)) is not null)
        {
            if (!line.StartsWith("out_time=", StringComparison.Ordinal)) continue;
            if (!TimeSpan.TryParse(line[9..], CultureInfo.InvariantCulture, out var time))
                continue;
            var percent = job.Duration > 0
                ? Math.Clamp(time.TotalSeconds / job.Duration, 0, .99) : 0;
            Notify(new ProxyUpdate(job.Name, ProxyState.Building, percent));
        }
    }

    private static string? Fingerprint(string source)
    {
        try
        {
            var info = new FileInfo(Path.GetFullPath(source));
            if (!info.Exists) return null;
            var value = $"{RecipeVersion}|{info.FullName.ToUpperInvariant()}|" +
                        $"{info.Length}|{info.LastWriteTimeUtc.Ticks}";
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
            return Convert.ToHexString(hash)[..32].ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsReady(string path)
    {
        try
        {
            return File.Exists(path) && new FileInfo(path).Length >= MinimumReadyBytes;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private void TrimOldCache()
    {
        try
        {
            if (!Directory.Exists(CacheDirectory)) return;
            // Startup-only cleanup avoids deleting proxy files opened by the
            // active preview decoder. The user can clear the cache explicitly.
            var files = new DirectoryInfo(CacheDirectory)
                .EnumerateFiles("*.mp4", SearchOption.TopDirectoryOnly).ToArray();
            var total = files.Sum(file => file.Length);
            foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc))
            {
                if (total <= MaxCacheBytes &&
                    file.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-45)) break;
                total -= file.Length;
                TryDelete(file.FullName);
            }
            foreach (var temp in Directory.EnumerateFiles(CacheDirectory, "*.tmp.mp4"))
            {
                // Another editor process may currently be encoding into a
                // temporary proxy. Delete only truly abandoned partials.
                if (File.GetLastWriteTimeUtc(temp) < DateTime.UtcNow.AddDays(-1))
                    TryDelete(temp);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Non-critical cache clean-up must not prevent launching the editor.
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Notify(ProxyUpdate status)
    {
        try { Changed?.Invoke(status); }
        catch (Exception ex) { DiagnosticsLog.LogIgnored("Proxy status notification", ex); /* UI notifications must never crash the worker. */ }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _enabled = false;
            CancelPendingLocked();
        }
        _closing.Cancel();
        _channel.Writer.TryComplete();
        // The worker owns its FFmpeg process and temporary file until it
        // observes cancellation; Dispose does not block Avalonia shutdown.
        _ = _worker.ContinueWith(_ =>
        {
            _batch.Dispose();
            _closing.Dispose();
            _encoder.Dispose();
        }, TaskScheduler.Default);
    }
}
