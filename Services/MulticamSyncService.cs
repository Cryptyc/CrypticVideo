using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal sealed record MulticamSyncProgress(int Completed, int Total, string Message);

/// <summary>
/// Aligns imported camera recordings using embedded camera timecodes,
/// audio-envelope cross-correlation, or explicit source offsets. All methods
/// produce offsets into each ORIGINAL media source at multicam time zero.
/// </summary>
internal static class MulticamSyncService
{
    private const int AudioRate = 8000;
    private const int EnvelopeHz = 20;
    private const int SamplesPerBin = AudioRate / EnvelopeHz;
    private const double AudioProbeSeconds = 180;

    public static async Task<IReadOnlyList<MulticamAngle>> SynchronizeAsync(
        IReadOnlyList<MediaAsset> sources, MulticamSyncMethod method,
        IReadOnlyList<double>? manual,
        IProgress<MulticamSyncProgress>? progress, CancellationToken token)
    {
        if (sources.Count is < 2 or > 8 ||
            sources.Any(s => !s.HasVideo || s.IsStillImage || s.IsMissing) ||
            sources.Select(s => s.Id).Distinct(StringComparer.Ordinal).Count() != sources.Count)
            throw new InvalidOperationException(
                "Choose 2–8 different, online video recordings for a multicam group.");
        var offsets = new double[sources.Count];
        if (method == MulticamSyncMethod.Manual)
        {
            if (manual is null || manual.Count != sources.Count ||
                manual.Any(t => !double.IsFinite(t) || t < 0))
                throw new ArgumentException("Enter valid non-negative source offsets.");
            for (var i = 0; i < sources.Count; i++)
                offsets[i] = manual[i];
        }
        else if (method == MulticamSyncMethod.EmbeddedTimecode)
        {
            var stamps = new double[sources.Count];
            for (var i = 0; i < sources.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                progress?.Report(new MulticamSyncProgress(i, sources.Count,
                    "Reading embedded camera timecodes…"));
                stamps[i] = await ReadTimecodeAsync(sources[i], token);
            }
            // Resolve a midnight rollover close to the first recording.
            for (var i = 1; i < stamps.Length; i++)
            {
                while (stamps[i] - stamps[0] > 43200) stamps[i] -= 86400;
                while (stamps[0] - stamps[i] > 43200) stamps[i] += 86400;
            }
            var latest = stamps.Max();
            for (var i = 0; i < stamps.Length; i++)
                offsets[i] = latest - stamps[i];
        }
        else if (method == MulticamSyncMethod.AudioWaveform)
        {
            if (sources.Any(source => !source.HasAudio))
                throw new InvalidOperationException(
                    "Every selected angle needs an audio track for waveform sync. " +
                    "Use embedded timecode or manual offsets for silent cameras.");
            var reference = await ReadEnvelopeAsync(sources[0], token);
            var shifts = new double[sources.Count];
            for (var i = 1; i < sources.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                progress?.Report(new MulticamSyncProgress(i, sources.Count,
                    $"Matching audio: {sources[i].Name}…"));
                var other = await ReadEnvelopeAsync(sources[i], token);
                var (lag, confidence) = CrossCorrelate(reference, other);
                if (confidence < .28)
                    throw new InvalidOperationException(
                        $"Cannot confidently synchronise {sources[i].Name} " +
                        $"(correlation {confidence:0.00}). " +
                        "Choose a common loud event, embedded timecode or manual offsets.");
                shifts[i] = lag / (double)EnvelopeHz;
            }
            var earliest = shifts.Min();
            for (var i = 0; i < shifts.Length; i++)
                offsets[i] = shifts[i] - earliest;
        }
        else throw new ArgumentOutOfRangeException(nameof(method));

        for (var i = 0; i < sources.Count; i++)
            if (offsets[i] > sources[i].DurationSeconds - .1)
                throw new InvalidOperationException(
                    $"No overlapping recording time remains for {sources[i].Name}. " +
                    "Review source offsets or choose another synchronisation method.");
        progress?.Report(new MulticamSyncProgress(sources.Count, sources.Count,
            "Camera angles synchronised."));
        return sources.Select((source, i) =>
            new MulticamAngle(Guid.NewGuid().ToString("N"), source.Id,
                Math.Max(0, Math.Round(offsets[i], 5)))).ToArray();
    }

    private static async Task<double> ReadTimecodeAsync(
        MediaAsset source, CancellationToken token)
    {
        var info = StartInfo("ffprobe");
        foreach (var arg in new[]
        {
            "-v", "error", "-show_entries",
            "format_tags=timecode:stream_tags=timecode",
            "-of", "json", source.FilePath
        }) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ??
            throw new InvalidOperationException("Could not read media timecodes.");
        using var cancel = token.Register(() => FfmpegMediaService.Kill(process));
        try
        {
            var errors = process.StandardError.ReadToEndAsync(token);
            var output = await process.StandardOutput.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0)
                throw new InvalidOperationException("ffprobe timecode read failed: " +
                    (await errors).Trim());
            using var document = JsonDocument.Parse(output);
            static string? FindTag(JsonElement obj)
            {
                if (obj.ValueKind != JsonValueKind.Object ||
                    !obj.TryGetProperty("tags", out var tags) ||
                    tags.ValueKind != JsonValueKind.Object) return null;
                foreach (var tag in tags.EnumerateObject())
                    if (tag.Name.Equals("timecode", StringComparison.OrdinalIgnoreCase) &&
                        tag.Value.ValueKind == JsonValueKind.String)
                        return tag.Value.GetString();
                return null;
            }
            string? code = null;
            var root = document.RootElement;
            if (root.TryGetProperty("streams", out var streams) &&
                streams.ValueKind == JsonValueKind.Array)
                foreach (var stream in streams.EnumerateArray())
                    if ((code = FindTag(stream)) is not null) break;
            if (code is null && root.TryGetProperty("format", out var format))
                code = FindTag(format);
            if (code is null)
                throw new InvalidOperationException(
                    $"No embedded timecode was found in {source.Name}. " +
                    "Choose audio waveform or manual synchronisation.");
            return ParseTimecode(code, source.FramesPerSecond);
        }
        finally { FfmpegMediaService.Kill(process); }
    }

    internal static double ParseTimecode(string value, double fps)
    {
        var m = Regex.Match(value.Trim(),
            @"^(\d{2}):(\d{2}):(\d{2})([:;])(\d{2})$",
            RegexOptions.CultureInvariant);
        if (!m.Success)
            throw new InvalidOperationException($"Unrecognised camera timecode '{value}'.");
        var hours = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        var mins = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        var secs = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        var frames = int.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture);
        var nominal = (int)Math.Round(fps);
        if (nominal <= 0 || hours > 23 || mins > 59 || secs > 59 ||
            frames >= nominal)
            throw new InvalidOperationException($"Invalid timecode '{value}'.");
        // SMPTE drop-frame timecode skips labels (not actual video frames)
        // at the start of most minutes. Account for the omitted labels.
        var totalMins = hours * 60 + mins;
        var drop = m.Groups[4].Value == ";" && nominal is 30 or 60
            ? (nominal == 30 ? 2 : 4) *
                (totalMins - totalMins / 10) : 0;
        var frameNumber = ((hours * 3600 + mins * 60 + secs) * nominal
            + frames - drop);
        return frameNumber / (fps > 0 ? fps : nominal);
    }

    private static async Task<double[]> ReadEnvelopeAsync(
        MediaAsset source, CancellationToken token)
    {
        var seconds = Math.Min(AudioProbeSeconds, source.DurationSeconds);
        if (seconds < 20)
            throw new InvalidOperationException(
                "Audio waveform sync needs at least 20 seconds of common sound.");
        var info = StartInfo("ffmpeg");
        foreach (var arg in new[]
        {
            "-hide_banner", "-loglevel", "error", "-nostdin",
            "-i", source.FilePath, "-map", "0:a:0", "-vn",
            "-t", seconds.ToString("0.###", CultureInfo.InvariantCulture),
            "-af", "highpass=f=100,lowpass=f=2800",
            "-ac", "1", "-ar", AudioRate.ToString(CultureInfo.InvariantCulture),
            "-c:a", "pcm_f32le", "-f", "f32le", "pipe:1"
        }) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ??
            throw new InvalidOperationException("Unable to decode synchronisation audio.");
        using var canceled = token.Register(() => FfmpegMediaService.Kill(process));
        try
        {
            var errors = process.StandardError.ReadToEndAsync(token);
            using var raw = new MemoryStream();
            await process.StandardOutput.BaseStream.CopyToAsync(raw, token);
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0)
                throw new InvalidOperationException(
                    $"FFmpeg audio sync failed for {source.Name}: {(await errors).Trim()}");
            var bytes = raw.ToArray();
            var bins = bytes.Length / (SamplesPerBin * sizeof(float));
            if (bins < 400) throw new InvalidOperationException(
                "Not enough decoded audio for synchronisation.");
            var output = new double[bins];
            for (var i = 0; i < bins; i++)
            {
                double energy = 0;
                var offset = i * SamplesPerBin * sizeof(float);
                for (var s = 0; s < SamplesPerBin; s++)
                {
                    var sample = BitConverter.ToSingle(bytes,
                        offset + s * sizeof(float));
                    energy += sample * sample;
                }
                output[i] = Math.Log(1e-5 + Math.Sqrt(energy / SamplesPerBin));
            }
            return output;
        }
        finally { FfmpegMediaService.Kill(process); }
    }

    /// <summary>Relative shift in 50ms bins and correlation coefficient.
    /// A positive shift means the other camera's matching event is later.</summary>
    internal static (int Lag, double Confidence) CrossCorrelate(
        IReadOnlyList<double> reference, IReadOnlyList<double> other)
    {
        var search = Math.Min(60 * EnvelopeHz,
            Math.Min(reference.Count, other.Count) - 300);
        if (search < 0) return (0, 0);
        (int lag, double score) best = (0, -2);
        double Score(int lag)
        {
            var begin = Math.Max(0, -lag);
            var end = Math.Min(reference.Count, other.Count - lag);
            if (end - begin < 300) return -2;
            double sumX = 0, sumY = 0, sumXX = 0, sumYY = 0, sumXY = 0;
            for (var i = begin; i < end; i += 2)
            {
                var x = reference[i];
                var y = other[i + lag];
                sumX += x; sumY += y;
                sumXX += x * x; sumYY += y * y; sumXY += x * y;
            }
            var n = (end - begin + 1) / 2.0;
            var denominator = Math.Sqrt(
                Math.Max(0, n * sumXX - sumX * sumX) *
                Math.Max(0, n * sumYY - sumY * sumY));
            return denominator < 1e-7 ? -2 :
                (n * sumXY - sumX * sumY) / denominator;
        }
        for (var lag = -search; lag <= search; lag += 5)
        {
            var score = Score(lag);
            if (score > best.score) best = (lag, score);
        }
        var coarse = best.lag;
        for (var lag = Math.Max(-search, coarse - 6);
             lag <= Math.Min(search, coarse + 6); lag++)
        {
            var score = Score(lag);
            if (score > best.score) best = (lag, score);
        }
        return (best.lag, Math.Clamp(best.score, 0, 1));
    }

    private static ProcessStartInfo StartInfo(string tool) => new()
    {
        FileName = FfmpegMediaService.FindTool(tool),
        UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardOutput = true, RedirectStandardError = true
    };
}
