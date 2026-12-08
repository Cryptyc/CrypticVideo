using System.Diagnostics;
using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Offline, bounded PCM beat analysis for a timeline music clip. Estimates
/// percussive onsets, a local beat grid and tempo sections. Downbeats are
/// inferred by four-beat accent strength (not music-theory ground truth).
/// This intentionally uses the bundled FFmpeg decoder, not a cloud service.
/// </summary>
internal sealed record DetectedBeat(double SourceTime, bool Downbeat, double Bpm,
    bool TempoChange, double Confidence);

internal sealed record BeatAnalysis(IReadOnlyList<DetectedBeat> Beats,
    double AverageBpm, int TempoSections, double SecondsAnalysed);

internal static class MusicBeatDetection
{
    public const string MarkerPrefix = "BeatGrid:";
    private const int Rate = 11025;
    private const int Hop = 256;
    private const int MaxBeats = 8000;
    private const double MaxAnalyzeSeconds = 900;

    public static bool IsBeat(TimelineMarker marker) =>
        marker.Name.StartsWith(MarkerPrefix, StringComparison.Ordinal);

    public static bool IsDownbeat(TimelineMarker marker) =>
        IsBeat(marker) && marker.Name.Contains("Downbeat", StringComparison.Ordinal);

    public static bool IsTempoChange(TimelineMarker marker) =>
        IsBeat(marker) && marker.Name.Contains("Tempo", StringComparison.Ordinal);

    /// <summary>Decode mono signed PCM, read incrementally, and retain only
    /// a compact onset-energy envelope rather than the original audio.</summary>
    public static async Task<BeatAnalysis> AnalyzeAsync(
        string mediaPath, double startSeconds, double durationSeconds,
        CancellationToken token, Action<int>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(mediaPath) ||
            !double.IsFinite(startSeconds) || startSeconds < 0 ||
            !double.IsFinite(durationSeconds) || durationSeconds <= 0)
            throw new ArgumentException("Invalid music source segment.");
        durationSeconds = Math.Min(MaxAnalyzeSeconds, durationSeconds);
        var info = new ProcessStartInfo
        {
            FileName = FfmpegMediaService.FindTool("ffmpeg"),
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[]
        {
            "-hide_banner", "-loglevel", "error", "-nostdin",
            "-ss", startSeconds.ToString("0.######", CultureInfo.InvariantCulture),
            "-i", mediaPath, "-vn", "-sn", "-dn", "-t",
            durationSeconds.ToString("0.######", CultureInfo.InvariantCulture),
            "-ar", Rate.ToString(CultureInfo.InvariantCulture), "-ac", "1",
            "-acodec", "pcm_s16le", "-f", "s16le", "pipe:1"
        }) info.ArgumentList.Add(arg);

        await using var process = await ChildProcess.StartScheduledAsync(info, "music beat analysis", token,
            GlobalResourceManager.Priority.Normal);
        token = process.ExecutionToken;
        var novelty = new List<double>(Math.Min(50000,
            (int)(durationSeconds * Rate / Hop) + 5));
        var windowCount = 0;
        var energy = 0.0;
        var highEnergy = 0.0;
        var previous = 0.0;
        var previousEnergy = 0.0;
        var previousHigh = 0.0;
        var envelopeBytes = new byte[8192];
        int dangling = -1;
        long samples = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var read = await process.Process.StandardOutput.BaseStream.ReadAsync(
                envelopeBytes, token);
            if (read == 0) break;
            for (var offset = 0; offset < read; offset++)
            {
                if (dangling < 0)
                {
                    dangling = envelopeBytes[offset];
                    continue;
                }
                var pcm = (short)(dangling | envelopeBytes[offset] << 8);
                dangling = -1;
                var value = pcm / 32768.0;
                energy += value * value;
                var change = value - previous;
                highEnergy += change * change;
                previous = value;
                samples++;
                if (++windowCount == Hop)
                {
                    var low = Math.Sqrt(energy / Hop);
                    var high = Math.Sqrt(highEnergy / Hop);
                    // Positive power changes catch percussion while the
                    // differentiated waveform supports high-frequency attacks.
                    var flux = Math.Max(0, low - previousEnergy) +
                        .55 * Math.Max(0, high - previousHigh);
                    novelty.Add(flux);
                    previousEnergy = low;
                    previousHigh = high;
                    energy = highEnergy = 0;
                    windowCount = 0;
                }
            }
            progress?.Invoke(Math.Clamp(
                (int)(100 * samples / (durationSeconds * Rate)), 0, 99));
        }
        await process.WaitForSuccessAsync("Music beat decoding failed", token);
        token.ThrowIfCancellationRequested();
        progress?.Invoke(100);
        return AnalyzeEnvelope(novelty, startSeconds, samples / (double)Rate);
    }

    public static BeatAnalysis AnalyzeEnvelope(IReadOnlyList<double> envelope,
        double sourceStart, double seconds)
    {
        if (envelope.Count < 80)
            throw new InvalidOperationException("At least two seconds of music are required.");
        // Adaptive local median-like mean detects transients even when
        // overall dynamics change. Keep candidate count bounded.
        var strengths = new double[envelope.Count];
        var prefix = new double[envelope.Count + 1];
        for (var i = 0; i < envelope.Count; i++)
            prefix[i + 1] = prefix[i] + Math.Max(0, envelope[i]);
        var peaks = new List<(int Frame, double Strength)>();
        var lastPeak = -1000;
        for (var i = 3; i < envelope.Count - 3; i++)
        {
            var left = Math.Max(0, i - 22);
            var right = Math.Min(envelope.Count, i + 23);
            var mean = (prefix[right] - prefix[left]) / (right - left);
            var value = Math.Max(0, envelope[i] - mean * 1.3);
            strengths[i] = value;
            if (value <= Math.Max(.0005, mean * .7) ||
                value <= strengths[i - 1] || value < envelope[i + 1] - mean * 1.3 ||
                i - lastPeak < 5)
                continue;
            peaks.Add((i, value));
            lastPeak = i;
        }
        if (peaks.Count < 5)
            throw new InvalidOperationException(
                "No reliable rhythmic transients were found in this music.");
        var frameSeconds = Hop / (double)Rate;
        // Determine a tempo separately for 16-second windows; a new
        // section requires a material, persistent BPM difference.
        var sections = new List<(double Start, double Bpm)>();
        var window = 16.0;
        for (double from = 0; from < seconds; from += window)
        {
            var windowPeaks = peaks.Where(p =>
                p.Frame * frameSeconds >= from - 1 &&
                p.Frame * frameSeconds < Math.Min(seconds, from + window + 1)).ToArray();
            if (windowPeaks.Length < 5) continue;
            var weights = new double[201];
            for (var i = 0; i < windowPeaks.Length; i++)
            for (var j = i + 1; j < Math.Min(i + 9, windowPeaks.Length); j++)
            {
                var delta = (windowPeaks[j].Frame - windowPeaks[i].Frame) * frameSeconds;
                for (var multiple = 1; multiple <= 4; multiple++)
                {
                    var bpm = (int)Math.Round(60 * multiple / delta);
                    if (bpm is < 65 or > 190) continue;
                    weights[bpm] += Math.Sqrt(windowPeaks[i].Strength *
                        windowPeaks[j].Strength) / Math.Sqrt(multiple);
                }
            }
            var best = Enumerable.Range(65, 126)
                .OrderByDescending(i => weights[i]).First();
            if (weights[best] < .0001) continue;
            // Avoid announcing tiny tempo fluctuations as a new section.
            if (sections.Count == 0 || Math.Abs(best - sections[^1].Bpm) > 6)
                sections.Add((from, best));
        }
        if (sections.Count == 0)
            throw new InvalidOperationException("Unable to establish a useful tempo.");
        var beats = new List<DetectedBeat>();
        for (var section = 0; section < sections.Count; section++)
        {
            var from = sections[section].Start;
            var to = section + 1 < sections.Count
                ? sections[section + 1].Start : seconds;
            var bpm = sections[section].Bpm;
            var interval = 60 / bpm;
            var segmentPeaks = peaks.Where(p =>
                p.Frame * frameSeconds >= from &&
                p.Frame * frameSeconds < to).ToArray();
            if (segmentPeaks.Length == 0) continue;
            // Select a phase that maximises attack energy near its predicted
            // beat positions. Refine grid anchors only modestly afterwards.
            var bestPhase = segmentPeaks[0].Frame * frameSeconds;
            var bestWeight = double.NegativeInfinity;
            foreach (var candidate in segmentPeaks.Take(120))
            {
                var phase = candidate.Frame * frameSeconds;
                var weight = segmentPeaks.Sum(p =>
                {
                    var displacement = (p.Frame * frameSeconds - phase) / interval;
                    var nearest = Math.Abs(displacement - Math.Round(displacement));
                    return nearest < .12 ? p.Strength * (1 - nearest / .12) : 0;
                });
                if (weight > bestWeight) { bestWeight = weight; bestPhase = phase; }
            }
            while (bestPhase - interval >= from) bestPhase -= interval;
            while (bestPhase < from - .06) bestPhase += interval;
            var localBeats = new List<(double Time, double Accent)>();
            for (var time = bestPhase; time < to && beats.Count + localBeats.Count < MaxBeats;
                time += interval)
            {
                if (time < 0) continue;
                var nearest = segmentPeaks.Where(p =>
                    Math.Abs(p.Frame * frameSeconds - time) < interval * .18)
                    .OrderBy(p => Math.Abs(p.Frame * frameSeconds - time))
                    .FirstOrDefault();
                var accent = nearest.Strength;
                var aligned = nearest.Strength > 0
                    ? Math.Clamp(nearest.Frame * frameSeconds,
                        time - interval * .12, time + interval * .12) : time;
                localBeats.Add((aligned, accent));
            }
            var phaseScore = new double[4];
            for (var i = 0; i < localBeats.Count; i++)
                phaseScore[i % 4] += localBeats[i].Accent;
            var downbeatOffset = Array.IndexOf(phaseScore, phaseScore.Max());
            for (var i = 0; i < localBeats.Count; i++)
            {
                var beat = localBeats[i];
                var timestamp = sourceStart + beat.Time;
                if (beats.Count > 0 &&
                    timestamp - beats[^1].SourceTime < interval * .35) continue;
                beats.Add(new DetectedBeat(timestamp, i % 4 == downbeatOffset,
                    bpm, i == 0 && section > 0,
                    Math.Clamp(beat.Accent / .06, 0, 1)));
            }
        }
        if (beats.Count < 4)
            throw new InvalidOperationException("Too few confidently aligned beats.");
        return new BeatAnalysis(beats, sections.Average(s => s.Bpm),
            sections.Count, seconds);
    }

    /// <summary>
    /// Convert source-relative beat times into sequence coordinates for
    /// ordinary speed/reverse/ramped clips by searching the clip clock.
    /// A quantised-frame collision only produces one marker.
    /// </summary>
    public static IReadOnlyList<TimelineMarker> ProjectMarkers(
        EditorProject project, TimelineClip source, BeatAnalysis analysis)
    {
        var markers = new List<TimelineMarker>();
        var seen = new HashSet<long>();
        var fps = project.FrameRate;
        foreach (var beat in analysis.Beats)
        {
            // Binary mapping is safe for normal/fixed speed. Variable
            // remaps and reverse may be non-monotonic, so use a bounded
            // search for the nearest source timestamp.
            const int samples = 64;
            var local = 0d;
            var closest = double.MaxValue;
            for (var i = 0; i <= samples; i++)
            {
                var t = source.Duration * i / samples;
                var error = Math.Abs(source.SourceAt(t) - beat.SourceTime);
                if (error < closest) { closest = error; local = t; }
            }
            var radius = source.Duration / samples;
            for (var pass = 0; pass < 18; pass++)
            {
                radius *= .5;
                foreach (var t in new[] { local - radius, local + radius })
                {
                    if (t < 0 || t > source.Duration) continue;
                    var error = Math.Abs(source.SourceAt(t) - beat.SourceTime);
                    if (error < closest) { closest = error; local = t; }
                }
            }
            if (closest > Math.Max(.035, 1.5 / fps) ||
                local < 0 || local >= source.Duration ||
                source.Start + local > 24 * 3600) continue;
            var time = source.Start + local;
            var frame = (long)Math.Round(time * fps);
            if (!seen.Add(frame)) continue;
            var name = MarkerPrefix + (beat.TempoChange ? "Tempo " +
                Math.Round(beat.Bpm) + " BPM · " : "") +
                (beat.Downbeat ? "Downbeat" : "Beat") +
                " · " + Math.Round(beat.Bpm) + " BPM";
            markers.Add(new TimelineMarker(Guid.NewGuid().ToString("N"),
                frame / fps, name));
        }
        return markers.OrderBy(m => m.Time).Take(MaxBeats).ToArray();
    }
}
