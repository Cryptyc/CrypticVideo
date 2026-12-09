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
        string modelPath, IProgress<string>? progress, CancellationToken token, bool wordCues = false, bool background = false, bool constrained = false)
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
            var extractionArgs = new List<string>
            {
                "-hide_banner", "-loglevel", "error", "-nostdin",
                "-ss", clip.SourceIn.ToString("0.######",
                    System.Globalization.CultureInfo.InvariantCulture),
                "-t", clip.Duration.ToString("0.######",
                    System.Globalization.CultureInfo.InvariantCulture),
                "-i", media.FilePath, "-map", "0:a:0", "-vn",
                "-ar", "16000", "-ac", "1", "-c:a", "pcm_s16le",
                "-y", wav
            };
            if (background || constrained)
            {
                extractionArgs.InsertRange(0, new[] { "-threads", "1", "-filter_threads", "1" });
                extractionArgs.InsertRange(extractionArgs.Count - 1, new[] { "-threads", "1" });
            }
            await RunAsync(FfmpegMediaService.FindTool("ffmpeg"), extractionArgs, token, background, constrained);
            progress?.Report("Transcribing locally with whisper.cpp. " +
                "This can take time on CPU-only systems…");
            var whisperArgs = new List<string> { "-m", modelPath, "-f", wav, "-osrt", "-of", outputPrefix };
            // whisper.cpp's split-on-word mode requests short timed segments.
            // The transcript importer still labels multi-word cue timing as estimated.
            if (wordCues) whisperArgs.AddRange(new[] { "-ml", "1", "-sow" });
            if (background || constrained) whisperArgs.AddRange(new[] { "-t", "1", "-ng" });
            await RunAsync(whisperExecutable, whisperArgs, token, background, constrained);
            var srt = outputPrefix + ".srt";
            if (!File.Exists(srt))
                throw new InvalidDataException(
                    "whisper.cpp completed without writing an SRT transcript. " +
                    "Use a whisper.cpp whisper-cli build that supports -osrt and -of.");
            if (new FileInfo(srt).Length > 8L * 1024 * 1024)
                throw new InvalidDataException("Transcription output exceeds 8 MiB. Transcribe a shorter source.");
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

    internal static async Task RunAsync(string executable, IEnumerable<string> args,
        CancellationToken token, bool background = false, bool constrained = false)
    {
        var info = new ProcessStartInfo
        {
            FileName = executable, UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        await using var child = await ChildProcess.StartScheduledAsync(info, Path.GetFileName(executable), token,
            background ? GlobalResourceManager.Priority.Low : GlobalResourceManager.Priority.Normal,
            cpu: background || constrained ? 1 : 2);
        token = child.ExecutionToken;
        var process = child.Process;
        // Keep stdout drained to prevent a full pipe blocking the process.
        var outputTask = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
        await process.WaitForExitAsync(token);
        var error = await child.Errors.WaitAsync(token);
        await outputTask;
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"{Path.GetFileName(executable)} exited with {process.ExitCode}: " +
                (error.Length > 1000 ? error[^1000..] : error));
    }
}
