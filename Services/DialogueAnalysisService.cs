using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Offline analysis of the underlying audio stream. A noise-only excerpt is
/// sampled by FFmpeg's own afftdn analyzer; its 15 learned spectral bands are
/// stored in the project and later used by the same filter on playback/export.
/// LUFS and true peak come from FFmpeg's EBU R128 loudnorm analysis pass.
/// </summary>
internal static class DialogueAnalysisService
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private static string N(double value) => value.ToString("0.######", Invariant);

    private static async Task<string> RunAsync(IEnumerable<string> arguments,
        CancellationToken token)
    {
        var info = new ProcessStartInfo
        {
            FileName = FfmpegMediaService.FindTool("ffmpeg"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (var arg in arguments) info.ArgumentList.Add(arg);

        // The analysis results are FFmpeg's log on standard error: keep all of it.
        await using var child = await ChildProcess.StartScheduledAsync(info, "FFmpeg dialogue analysis", token,
            GlobalResourceManager.Priority.Normal, errorLimit: int.MaxValue);
        token = child.ExecutionToken;
        var process = child.Process;
        // Drain standard output too, so a full pipe cannot block FFmpeg.
        var output = process.StandardOutput.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        var log = await child.Errors.WaitAsync(token);
        await output;
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new InvalidOperationException("FFmpeg audio analysis failed: " +
                string.Join(" ", log.Split(new[] { '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries).TakeLast(4)));
        return log;
    }

    public static async Task<double[]> CaptureNoiseAsync(string source,
        double sourceTime, double duration, CancellationToken token,
        SourceMediaSettings? sourceSettings = null)
    {
        if (!File.Exists(source) || !double.IsFinite(sourceTime) || sourceTime < 0 ||
            !double.IsFinite(duration) || duration is < .25 or > 8)
            throw new ArgumentException("Select a valid 0.25–8 second noise-only excerpt.");
        // The named filter samples the specified source excerpt. FFmpeg logs
        // "bn=<15 values>" at the STOP command. We retain those exact band
        // ratios instead of approximating a spectral profile from overall RMS.
        var command = SourceProcessingService.AudioAnalysisPrefix(sourceSettings ?? new()) +
            "asendcmd=c='" + N(duration - .04) +
            " afftdn@learn sn stop',afftdn@learn=sn=start";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        var log = await RunAsync(new[]
        {
            "-hide_banner", "-nostdin", "-loglevel", "info",
            "-ss", N(sourceTime), "-t", N(duration),
            "-i", source, "-map", "0:a:0", "-vn", "-af", command,
            "-f", "null", "-"
        }, timeout.Token);

        var profiles = Regex.Matches(log, @"\bbn=([^\r\n]+)");
        if (profiles.Count == 0)
            throw new InvalidOperationException(
                "FFmpeg did not return a noise signature. Select a longer noise-only section.");
        var parts = profiles[profiles.Count - 1].Groups[1].Value.Split(' ',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 15)
            throw new InvalidOperationException("FFmpeg returned an incomplete 15-band noise signature.");
        var values = new double[15];
        for (var i = 0; i < values.Length; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, Invariant, out values[i]) ||
                !double.IsFinite(values[i]) || values[i] is < -100 or > 100)
                throw new InvalidOperationException("FFmpeg returned an invalid noise band.");
        }
        return values;
    }

    public static async Task<(double Lufs, double TruePeakDb)> MeasureAsync(
        TimelineClip clip, MediaAsset source, CancellationToken token)
    {
        if (!source.HasAudio || !File.Exists(source.FilePath) ||
            clip.TimeRemap.Enabled || clip.Duration <= 0 ||
            clip.Title is not null || !string.IsNullOrEmpty(clip.SourceSequenceId))
            throw new InvalidOperationException(
                "Loudness matching requires an online, unremapped source with audio.");

        // Measure the actual clip-level volume/FX/cleanup chain. Exclude only
        // the previous matching gain, allowing repeated matches to converge.
        var filters = SourceProcessingService.AudioAnalysisPrefix(source.SourceSettings) +
            "volume=" + ClipEffectFilterBuilder.VolumeExpression(
                clip.GetEffects(), clip.Keyframes) + ":eval=frame" +
            StackEffectFilterBuilder.Audio(clip.EffectStack) +
            DialogueCleanupFilterBuilder.Audio(SourceProcessingService.EffectiveCleanup(clip.DialogueCleanup, source),
                includeMatchGain: false) +
            ",loudnorm=I=-18:TP=-2:LRA=11:print_format=json";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var log = await RunAsync(new[]
        {
            "-hide_banner", "-nostdin", "-loglevel", "info",
            "-ss", N(clip.SourceIn), "-t", N(clip.Duration),
            "-i", source.FilePath, "-map", "0:a:0", "-vn",
            "-af", filters, "-f", "null", "-"
        }, timeout.Token);

        var match = Regex.Match(log, @"\{\s*""input_i""\s*:.*?\}",
            RegexOptions.Singleline);
        if (!match.Success)
            throw new InvalidOperationException("FFmpeg did not produce integrated loudness data.");
        using var document = JsonDocument.Parse(match.Value);
        var json = document.RootElement;
        double Parse(string key)
        {
            var value = json.GetProperty(key).GetString();
            if (!double.TryParse(value, NumberStyles.Float, Invariant,
                out var number) || !double.IsFinite(number))
                throw new InvalidOperationException(
                    "Loudness is not measurable (the selected clip may be silent).");
            return number;
        }
        return (Parse("input_i"), Parse("input_tp"));
    }

    /// <summary>Bound the adjustment and keep the measured true peak below
    /// the requested ceiling. This is a measurement, not a hard limiter.</summary>
    public static double MatchingGain(double lufs, double truePeakDb,
        double targetLufs, double ceilingDb)
    {
        if (!double.IsFinite(lufs) || !double.IsFinite(truePeakDb) ||
            !double.IsFinite(targetLufs) || targetLufs is < -36 or > -9 ||
            !double.IsFinite(ceilingDb) || ceilingDb is < -9 or > -0.1)
            throw new ArgumentOutOfRangeException(nameof(targetLufs));
        return Math.Round(Math.Clamp(
            Math.Min(targetLufs - lufs, ceilingDb - truePeakDb),
            -24, 24), 2);
    }
}
