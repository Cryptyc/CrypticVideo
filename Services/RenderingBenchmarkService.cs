using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Deterministic, fixed-frame-count benchmark of the *real* CrypticVideo
/// preview graph and raw-BGRA FFmpeg output. Runs are sequential and always
/// reread the same timeline slice; caches and the Avalonia display are not
/// part of this benchmark. Live diagnostics measure the latter separately.
/// </summary>
internal static class RenderingBenchmarkService
{
    internal enum Backend { Software, D3D11Va, CudaComposite }

    internal sealed record Options(double PositionSeconds, int FrameCount,
        int Repeats, Backend DecoderBackend, int Width, int Height);

    internal sealed record RunResult(
        int Run, int Frames, double WallMs, double FirstFrameMs,
        double FramesPerSecond, double ReadP50Ms, double ReadP95Ms,
        double FfmpegCpuSeconds, long FfmpegPeakWorkingSetBytes,
        ulong FrameSampleDigest, double? GpuActivityPercent,
        long? GpuDedicatedBytes, string GpuCounterCoverage);

    internal sealed record Report(
        int SchemaVersion, DateTimeOffset CreatedUtc, string Application,
        string OsVersion, int LogicalProcessors,
        string DotNet, string FfmpegVersion, string FfmpegSha256,
        Options Settings, double SourceFramesPerSecond, int ActiveVideoClips,
        int LeafVideoSources, string InputFingerprintSha256,
        string PreviewGraphSha256, bool WarmUpExcluded,
        IReadOnlyList<RunResult> Runs, double MedianFramesPerSecond,
        double P95FrameReadMs, double MedianFirstFrameMs,
        string Interpretations);

    internal static void Validate(Options options)
    {
        if (!double.IsFinite(options.PositionSeconds) ||
            options.PositionSeconds < 0 || options.FrameCount is < 30 or > 600 ||
            options.Repeats is < 1 or > 7 ||
            options.Width is < 320 or > 960 ||
            options.Height is < 180 or > 540 ||
            options.Width * 9 != options.Height * 16 ||
            !Enum.IsDefined(options.DecoderBackend))
            throw new ArgumentOutOfRangeException(nameof(options),
                "Benchmark settings must use a 16:9 preview, 30–600 frames and 1–7 runs.");
    }

    private static string Hash(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)))
            .ToLowerInvariant();

    private static string FfmpegBuild(string path)
    {
        try
        {
            var v = FileVersionInfo.GetVersionInfo(path);
            return v.ProductVersion ?? v.FileVersion ?? "Unknown FFmpeg version";
        }
        catch (Exception ex) when (ex is IOException or
            System.ComponentModel.Win32Exception or ArgumentException) { return "Unknown"; }
    }

    private static string FileHash(string path)
    {
        // FFmpeg binary hash makes comparisons reproducible across machines
        // and detects silently updated bundled FFmpeg builds.
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
    }

    private static string InputsFingerprint(RenderSequence sequence)
    {
        var lines = TimelineNestedGraph.LeafInputs(sequence).Select(clip =>
        {
            var path = clip.PreviewVideoPath is { Length: > 0 } && !clip.IsAudio
                ? clip.PreviewVideoPath : clip.SourcePath;
            var file = new FileInfo(path);
            return string.Join("|",
                path.ToUpperInvariant(), file.Length,
                file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture),
                clip.SourceIn.ToString("R", CultureInfo.InvariantCulture),
                clip.Duration.ToString("R", CultureInfo.InvariantCulture));
        });
        // The resulting hash is shareable: do not export the private file paths.
        return Hash(string.Join("\n", lines));
    }

    private static double Percentile(IEnumerable<double> samples, double q)
    {
        var sorted = samples.OrderBy(x => x).ToArray();
        if (sorted.Length == 0) return 0;
        var index = (int)Math.Clamp(Math.Ceiling(sorted.Length * q) - 1, 0, sorted.Length - 1);
        return sorted[index];
    }

    private static ulong DigestFrame(ulong hash, byte[] pixels, int length)
    {
        // Small deterministic sample rather than hashing 2 MiB/frame on the
        // UI's CPU, which would perturb throughput being measured.
        const ulong prime = 1099511628211;
        for (var i = 0; i < 64; i++)
        {
            var offset = (int)((long)i * (length - 1) / 63);
            hash = (hash ^ pixels[offset]) * prime;
        }
        return hash;
    }

    internal static async Task<Report> RunAsync(
        RenderSequence sequence, Options options,
        IProgress<string>? progress, CancellationToken token)
    {
        Validate(options);
        var position = Math.Round(options.PositionSeconds * sequence.FramesPerSecond) /
            sequence.FramesPerSecond;
        var count = Math.Min(options.FrameCount,
            (int)Math.Floor((sequence.DurationSeconds - position) *
                sequence.FramesPerSecond + .00001));
        if (count < 30)
            throw new InvalidOperationException(
                "Not enough timeline footage after the benchmark start. Move the playhead earlier.");
        if (options.DecoderBackend == Backend.D3D11Va &&
            (!OperatingSystem.IsWindows() ||
             TimelineNestedGraph.LeafInputs(sequence).Any(c =>
                 !c.IsAudio && (c.IsStillImage || c.PreviewVideoPath is not null))))
            throw new InvalidOperationException(
                "D3D11VA benchmark requires Windows and video-only media sources without proxies/stills.");
        if (options.DecoderBackend == Backend.CudaComposite &&
            !GpuCompositingSupport.CanTry(sequence))
            throw new InvalidOperationException(
                "CUDA compositing is unavailable for this timeline. Use Software or D3D11VA.");

        var frameRate = sequence.FramesPerSecond;
        var slice = TimelinePreviewGraph.ForVideo(
            TimelinePreviewGraph.Slice(sequence, position, count / frameRate));
        var useD3d = options.DecoderBackend == Backend.D3D11Va;
        var useCuda = options.DecoderBackend == Backend.CudaComposite;
        var graph = TimelinePreviewGraph.VideoFilter(
            slice, useD3d, useCuda, options.Width, options.Height);
        var path = FfmpegMediaService.FindTool("ffmpeg");
        var sourceHash = InputsFingerprint(slice);
        var script = Path.Combine(Path.GetTempPath(),
            "crypticvideo-benchmark-" + Guid.NewGuid().ToString("N") + ".txt");
        var results = new List<RunResult>();
        try
        {
            await File.WriteAllTextAsync(script, graph, token);
            // Run 0 warms codec and OS disk caches, but is excluded from all
            // reported statistics. Every measured run receives a new process.
            for (var run = 0; run <= options.Repeats; run++)
            {
                token.ThrowIfCancellationRequested();
                progress?.Report(run == 0
                    ? "Warm-up (excluded from results)…"
                    : $"Benchmark pass {run} of {options.Repeats}…");
                var result = await OneRunAsync(slice, script, count,
                    useD3d, useCuda, run, token);
                if (run > 0) results.Add(result);
            }
            return new Report(
                1, DateTimeOffset.UtcNow, "CrypticVideo Phase 0",
                Environment.OSVersion.VersionString,
                Environment.ProcessorCount,
                Environment.Version.ToString(),
                FfmpegBuild(path), FileHash(path),
                options with { FrameCount = count, PositionSeconds = position },
                frameRate, slice.Clips.Count(c => !c.IsAudio),
                TimelineNestedGraph.LeafInputs(slice).Count(c => !c.IsAudio),
                sourceHash, Hash(graph), true, results,
                Percentile(results.Select(r => r.FramesPerSecond), .5),
                Percentile(results.Select(r => r.ReadP95Ms), .95),
                Percentile(results.Select(r => r.FirstFrameMs), .5),
                "Frame-read timing includes FFmpeg decoding, filters, BGRA " +
                "conversion, IPC buffering and blocking pipe reads. It is not GPU " +
                "execution time. App UI present/upload time and audio are measured " +
                "separately by live diagnostics. GPU counters are best-effort PDH " +
                "per-process activity/memory samples and are not kernel timestamps.");
        }
        finally
        {
            try { File.Delete(script); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<RunResult> OneRunAsync(
        RenderSequence slice, string script, int frames,
        bool useD3d, bool useCuda, int run, CancellationToken token)
    {
        var times = new List<double>(frames);
        long start = 0;
        await using var child = await ChildProcess.StartScheduledTrackedAsync(() =>
        {
            start = Stopwatch.GetTimestamp();
            return FfmpegTimelinePreviewPlayer.StartProcess(slice, script,
                video: true, hardware: useD3d, maxFrames: frames, cudaCompositing: useCuda);
        }, "Rendering benchmark", token, GlobalResourceManager.Priority.Normal,
            cpu: 2, disk: 2, drainErrors: false, executionLimit: TimeSpan.FromMinutes(10));
        token = child.ExecutionToken;
        var process = child.Process;
        var stderr = process.StandardError.ReadToEndAsync(token);
        var firstFrame = 0.0;
        ulong digest = 14695981039346656037;
        var buffer = ArrayPool<byte>.Shared.Rent(FfmpegMediaService.FrameByteCount);
        WindowsGpuCounters.Sample? gpu = null;
        using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            // GPU counters are optional; the benchmark remains valid without
            // them. Sample in parallel, not in the frame-reading loop.
            var gpuTask = Task.Run(() => WindowsGpuCounters.Read(
                new[] { Environment.ProcessId, process.Id }));
            for (var index = 0; index < frames; index++)
            {
                token.ThrowIfCancellationRequested();
                var readStart = Stopwatch.GetTimestamp();
                readDeadline.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    await process.StandardOutput.BaseStream.ReadExactlyAsync(
                        buffer.AsMemory(0, FfmpegMediaService.FrameByteCount),
                        readDeadline.Token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        "FFmpeg benchmark stalled for 30 seconds on one frame.");
                }
                readDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
                var readMs = Stopwatch.GetElapsedTime(readStart).TotalMilliseconds;
                times.Add(readMs);
                if (index == 0)
                    firstFrame = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                digest = DigestFrame(digest, buffer, FfmpegMediaService.FrameByteCount);
            }
            await process.WaitForExitAsync(token);
            var wall = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (process.ExitCode != 0)
                throw new InvalidOperationException(
                    "FFmpeg benchmark failed: " + (await stderr).Trim());
            if (gpuTask.IsCompletedSuccessfully) gpu = gpuTask.Result;
            return new RunResult(run, frames, wall, firstFrame,
                frames / Math.Max(wall / 1000, .00001),
                Percentile(times, .5), Percentile(times, .95),
                process.TotalProcessorTime.TotalSeconds,
                process.PeakWorkingSet64, digest,
                gpu?.EngineActivity, gpu?.DedicatedBytes,
                gpu?.Coverage ?? "GPU counters not sampled during short run");
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidOperationException(
                "Benchmark compositor produced fewer frames than requested. " +
                (await stderr).Trim(), ex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            // Awaited child disposal owns termination and resource release.
        }
    }

    public static string ToJson(Report report) =>
        JsonSerializer.Serialize(report,
            new JsonSerializerOptions { WriteIndented = true });

    internal static string Format(Report report)
    {
        var lines = new List<string>
        {
            "Render graph: " + report.PreviewGraphSha256[..16] +
            "    Sources: " + report.InputFingerprintSha256[..16],
            $"FFmpeg {report.FfmpegVersion} · {report.SourceFramesPerSecond:0.###} fps " +
            $"· {report.Settings.Width}×{report.Settings.Height} internal preview",
            $"Backend: {report.Settings.DecoderBackend} · {report.Settings.FrameCount} frames" +
            $" · warmup + {report.Runs.Count} measured runs",
            "",
            "Run     FPS      First frame    Read p50    Read p95     FFmpeg CPU     Peak RAM"
        };
        foreach (var r in report.Runs)
            lines.Add($"{r.Run,3} {r.FramesPerSecond,9:0.0} " +
                $"{r.FirstFrameMs,12:0.0}ms {r.ReadP50Ms,9:0.0}ms " +
                $"{r.ReadP95Ms,9:0.0}ms {r.FfmpegCpuSeconds,12:0.00}s " +
                $"{r.FfmpegPeakWorkingSetBytes / 1048576.0,9:0.0}MiB");
        lines.Add("");
        lines.Add($"Median throughput: {report.MedianFramesPerSecond:0.0} FPS");
        lines.Add($"Median first frame: {report.MedianFirstFrameMs:0.0} ms");
        lines.Add($"Across-run p95 of per-run read p95: {report.P95FrameReadMs:0.0} ms");
        foreach (var r in report.Runs)
            lines.Add($"GPU PDH pass {r.Run}: engine activity " +
                (r.GpuActivityPercent is { } gpu ? gpu.ToString("0.0",
                    CultureInfo.InvariantCulture) + "%" : "N/A") +
                " · dedicated process VRAM " +
                (r.GpuDedicatedBytes is { } gpuBytes
                    ? (gpuBytes / 1048576.0).ToString("0.0",
                        CultureInfo.InvariantCulture) + " MiB" : "N/A"));
        lines.Add("GPU kernel execution timing: N/A (no native GPU timestamp instrumentation yet).");
        lines.Add("CPU read timings include filtering and possible hardware download.");
        return string.Join("\n", lines);
    }
}
