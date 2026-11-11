using System.Diagnostics;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Optional offline speech recognition via a user-installed whisper.cpp
/// whisper-cli executable and GGML model. No network service or credentials.
/// Audio extraction uses the same bundled FFmpeg lookup as other editor tools.
/// </summary>
internal static class LocalTranscriptionService
{
    internal static async Task<IReadOnlyList<CaptionCue>> TranscribeAsync(
        TimelineClip clip, MediaAsset media, string whisperExecutable,
        string modelPath, IProgress<string>? progress, CancellationToken token)
    {
        if (clip.Title is not null || clip.SourceSequenceId is not null ||
            clip.TimeRemap.Enabled || !media.HasAudio ||
            !File.Exists(media.FilePath))
            throw new InvalidOperationException(
                "Select an ordinary audio/video clip containing sound. " +
                "Remapped and nested clips require transcription of the original source.");
        if (!File.Exists(whisperExecutable) || !File.Exists(modelPath))
            throw new FileNotFoundException(
                "Choose an installed whisper-cli executable and a compatible GGML model.");
        if (clip.Duration <= 0 || clip.Duration > 4 * 3600)
            throw new InvalidOperationException("Select a clip up to four hours long.");
        var folder = Path.Combine(Path.GetTempPath(),
            "CrypticVideo-transcription-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var wav = Path.Combine(folder, "audio.wav");
        var outputPrefix = Path.Combine(folder, "transcript");
        try
        {
            progress?.Report("Extracting 16 kHz mono PCM audio with FFmpeg…");
            await RunAsync(FfmpegMediaService.FindTool("ffmpeg"), new[]
            {
                "-hide_banner", "-loglevel", "error", "-nostdin",
                "-ss", clip.SourceIn.ToString("0.######",
                    System.Globalization.CultureInfo.InvariantCulture),
                "-t", clip.Duration.ToString("0.######",
                    System.Globalization.CultureInfo.InvariantCulture),
                "-i", media.FilePath, "-map", "0:a:0", "-vn",
                "-ar", "16000", "-ac", "1", "-c:a", "pcm_s16le",
                "-y", wav
            }, token);
            progress?.Report("Transcribing locally with whisper.cpp. " +
                "This can take time on CPU-only systems…");
            await RunAsync(whisperExecutable, new[]
            {
                "-m", modelPath, "-f", wav, "-osrt", "-of", outputPrefix
            }, token);
            var srt = outputPrefix + ".srt";
            if (!File.Exists(srt))
                throw new InvalidDataException(
                    "whisper.cpp completed without writing an SRT transcript. " +
                    "Use a whisper.cpp whisper-cli build that supports -osrt and -of.");
            var result = CaptionService.ParseSrt(await File.ReadAllTextAsync(srt, token));
            progress?.Report($"Recognized {result.Count} subtitle cues.");
            return result;
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task RunAsync(string executable, IEnumerable<string> args,
        CancellationToken token)
    {
        var info = new ProcessStartInfo
        {
            FileName = executable, UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ??
            throw new InvalidOperationException("Could not start " +
                Path.GetFileName(executable));
        using var registration = token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        var errorTask = process.StandardError.ReadToEndAsync();
        // Keep stdout drained to prevent a full pipe blocking the process.
        var outputTask = process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync(token);
        var error = await errorTask;
        await outputTask;
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"{Path.GetFileName(executable)} exited with {process.ExitCode}: " +
                (error.Length > 1000 ? error[^1000..] : error));
    }
}
