using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal sealed record StabilizationProgress(double Fraction, string Detail);

/// <summary>
/// Two-pass, original-resolution vid.stab processing. A losslessly encoded
/// source-aligned intermediate is necessary because FFmpeg preview seeks into
/// arbitrary short input windows; vidstabtransform reads its motion vectors
/// from frame zero and therefore cannot safely run after an input seek.
///
/// The full source is analysed once per distinct recipe. Its processed video
/// is reusable across trimming, splitting, nested timelines, scrub windows
/// and export, and contains copied original audio when present. Cache files
/// are disposable and are never stored in the .crypticvideo document.
/// </summary>
internal static class VideoStabilizationService
{
    private const string RecipeVersion = "cryptic-stabilize-ffv1-source-v1";
    private const long BudgetBytes = 24L * 1024 * 1024 * 1024;
    private static readonly SemaphoreSlim WorkGate = new(1, 1);

    public static string CacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "stabilization-cache");

    private static string Key(string source, VideoStabilizationSettings settings)
    {
        var file = new FileInfo(Path.GetFullPath(source));
        if (!file.Exists)
            throw new FileNotFoundException("Source media is missing.", source);
        var identity = RecipeVersion + "\n" + file.FullName + "\n" +
            file.Length.ToString(CultureInfo.InvariantCulture) + "\n" +
            file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) + "\n" +
            settings.SmoothingFrames + "/" + settings.Shakiness + "/" +
            (int)settings.Crop + "/" +
            settings.ExtraZoomPercent.ToString("R", CultureInfo.InvariantCulture);
        return Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
    }

    public static string? ReadyPath(string source, VideoStabilizationSettings settings)
    {
        if (!settings.Enabled || !VideoStabilizationSettings.IsValid(settings))
            return null;
        try
        {
            var file = Path.Combine(CacheDirectory, Key(source, settings) + ".mkv");
            if (new FileInfo(file) is { Exists: true, Length: > 4096 })
            {
                // Touching access time would require filesystem I/O on each
                // playback capture; LRU is maintained when a clip is prepared.
                return file;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException) { }
        return null;
    }

    public static void ClearPrepared(string source, VideoStabilizationSettings settings)
    {
        try
        {
            var file = Path.Combine(CacheDirectory, Key(source, settings) + ".mkv");
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException) { }
    }

    /// <summary>
    /// Serialize preparations to prevent two unbounded vid.stab decodes from
    /// starving the interactive player. FFmpeg runs at below-normal priority;
    /// cancellation kills it and removes all incomplete artifacts.
    /// </summary>
    public static async Task<string> PrepareAsync(string source,
        VideoStabilizationSettings settings, double durationSeconds,
        IProgress<StabilizationProgress>? progress, CancellationToken token)
    {
        if (!settings.Enabled || !VideoStabilizationSettings.IsValid(settings))
            throw new ArgumentException("Select valid stabilisation settings.");
        source = Path.GetFullPath(source);
        Directory.CreateDirectory(CacheDirectory);
        var key = Key(source, settings);
        var completed = Path.Combine(CacheDirectory, key + ".mkv");
        if (ReadyPath(source, settings) is { } ready) return ready;
        await WorkGate.WaitAsync(token);
        try
        {
            if (ReadyPath(source, settings) is { } existing) return existing;
            var suffix = Guid.NewGuid().ToString("N");
            var motionName = key + "." + suffix + ".trf";
            var motionPath = Path.Combine(CacheDirectory, motionName);
            var temporary = Path.Combine(CacheDirectory,
                key + "." + suffix + ".partial.mkv");
            try
            {
                progress?.Report(new StabilizationProgress(0,
                    "Analysing source motion (pass 1 of 2)…"));
                // The transform name is deliberately relative and consists
                // only of hex/GUID characters. This avoids FFmpeg filter-arg
                // escaping of Windows drive letters and backslashes.
                var detect = new[]
                {
                    "-hide_banner", "-loglevel", "error", "-nostdin",
                    "-threads", "2", "-i", source,
                    "-map", "0:v:0",
                    "-vf", $"vidstabdetect=shakiness={settings.Shakiness}:accuracy=15:result={motionName}",
                    "-an", "-sn", "-dn", "-f", "null", "-",
                    "-progress", "pipe:1"
                };
                await RunAsync(detect, durationSeconds, 0, .5, progress, token);
                if (!File.Exists(motionPath) ||
                    new FileInfo(motionPath).Length < 32)
                    throw new InvalidOperationException(
                        "FFmpeg did not produce valid camera-motion analysis. " +
                        "Check that its build includes vidstabdetect.");

                progress?.Report(new StabilizationProgress(.5,
                    "Smoothing camera path and preparing original-resolution video (pass 2 of 2)…"));
                var optzoom = settings.Crop switch
                {
                    StabilizationCropMode.KeepBorders => 0,
                    StabilizationCropMode.AutoStatic => 1,
                    _ => 2
                };
                var crop = settings.Crop == StabilizationCropMode.KeepBorders
                    ? "keep" : "black";
                var transform =
                    $"vidstabtransform=input={motionName}" +
                    $":smoothing={settings.SmoothingFrames}" +
                    $":optzoom={optzoom}" +
                    $":zoom={settings.ExtraZoomPercent.ToString("0.###", CultureInfo.InvariantCulture)}" +
                    $":crop={crop}:interpol=bicubic";
                var render = new[]
                {
                    "-hide_banner", "-loglevel", "error", "-nostdin",
                    "-threads", "2", "-i", source,
                    "-map", "0:v:0", "-map", "0:a:0?",
                    "-vf", transform,
                    "-c:v", "ffv1", "-level", "3",
                    "-pix_fmt", "yuv422p10le", "-threads:v", "2",
                    "-fps_mode", "passthrough",
                    "-c:a", "copy", "-sn", "-dn",
                    "-f", "matroska", "-y", temporary,
                    "-progress", "pipe:1"
                };
                await RunAsync(render, durationSeconds, .5, .5, progress, token);
                token.ThrowIfCancellationRequested();
                if (new FileInfo(temporary) is not { Exists: true, Length: > 4096 })
                    throw new InvalidOperationException(
                        "FFmpeg did not produce a complete stabilised video.");

                // Files are visible to the preview/export resolver only after
                // their encoder has exited cleanly and publication is atomic.
                File.Move(temporary, completed, overwrite: true);
                progress?.Report(new StabilizationProgress(1,
                    "Stabilisation ready for preview and export."));
                _ = Task.Run(() => Prune(completed));
                return completed;
            }
            finally
            {
                TryDelete(motionPath);
                TryDelete(temporary);
            }
        }
        finally { WorkGate.Release(); }
    }

    private static async Task RunAsync(IReadOnlyList<string> arguments,
        double durationSeconds, double start, double share,
        IProgress<StabilizationProgress>? progress, CancellationToken token)
    {
        var info = new ProcessStartInfo
        {
            FileName = FfmpegMediaService.FindTool("ffmpeg"),
            WorkingDirectory = CacheDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ??
            throw new InvalidOperationException("Unable to launch FFmpeg for stabilisation.");
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
        catch (Exception ex) when (ex is InvalidOperationException
            or Win32Exception) { }
        using var cancellation = token.Register(() =>
            FfmpegMediaService.Kill(process));
        try
        {
            var errorTask = process.StandardError.ReadToEndAsync(token);
            while (await process.StandardOutput.ReadLineAsync(token) is { } line)
            {
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                    long.TryParse(line.AsSpan("out_time_us=".Length),
                        NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out var microseconds) && durationSeconds > .01)
                {
                    var portion = Math.Clamp(
                        microseconds / (durationSeconds * 1_000_000), 0, 1);
                    progress?.Report(new StabilizationProgress(
                        Math.Min(.999, start + share * portion),
                        start < .1 ? "Analysing motion…" :
                            "Applying smoothed motion and cropping…"));
                }
            }
            await process.WaitForExitAsync(token);
            var errors = await errorTask;
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new InvalidOperationException(
                    "FFmpeg stabilisation failed: " +
                    (errors.Length > 1200 ? errors[^1200..] : errors).Trim());
        }
        finally { FfmpegMediaService.Kill(process); }
    }

    private static void Prune(string keep)
    {
        try
        {
            var candidates = new DirectoryInfo(CacheDirectory)
                .EnumerateFiles("*.mkv")
                .Where(file => !file.Name.Contains(".partial.", StringComparison.Ordinal))
                .OrderBy(file => file.LastWriteTimeUtc).ToArray();
            long total = candidates.Sum(file => file.Length);
            foreach (var file in candidates)
            {
                if (total <= BudgetBytes) break;
                if (string.Equals(file.FullName, keep, StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    var bytes = file.Length;
                    file.Delete();
                    total -= bytes;
                }
                catch (IOException) { }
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
}
