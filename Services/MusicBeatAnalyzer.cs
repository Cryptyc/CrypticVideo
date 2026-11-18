using System.Diagnostics;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Music-beat analysis from actual decoded PCM. 8 kHz mono analysis and a
/// 512-point Hann FFT produce spectral-flux onset candidates. Windowed onset
/// autocorrelation estimates changing tempo; phase matching fits pulse grids
/// to the onsets. Downbeats are approximate accented groups of four.
/// No network service, ML model, or source-media modifications are involved.
/// </summary>
internal static class MusicBeatAnalyzer
{
    private const int SampleRate = 8000;
    private const int FftSize = 512;
    private const int Hop = 256;
    private const double SecondsPerHop = Hop / (double)SampleRate;
    public const int MaxAnalyzeSeconds = 600;
    private const int MaxRawBytes = MaxAnalyzeSeconds * SampleRate * 2 + 8192;

    private readonly record struct Onset(double Time, double Strength);
    private readonly record struct TempoWindow(double Start, double Bpm, double Confidence);

    public static bool CanAnalyze(TimelineClip? clip, MediaAsset? asset) =>
        clip is { IsAudio: true, TimeRemap.Enabled: false } &&
        asset is { HasAudio: true, IsMissing: false } &&
        clip.MediaId == asset.Id &&
        clip.Duration >= 3 && clip.SourceIn >= 0 &&
        clip.SourceIn + Math.Min(clip.Duration, MaxAnalyzeSeconds)
            <= asset.DurationSeconds + .2 &&
        !string.IsNullOrWhiteSpace(asset.FilePath);

    public static async Task<MusicBeatGrid> AnalyzeAsync(TimelineClip clip,
        MediaAsset asset, Action<string>? progress, CancellationToken token)
    {
        if (!CanAnalyze(clip, asset))
            throw new InvalidOperationException("Select a playable, unretimed audio clip at least 3 seconds long.");
        token.ThrowIfCancellationRequested();
        var analyzeSeconds = Math.Min(clip.Duration, MaxAnalyzeSeconds);
        progress?.Invoke("Decoding mono audio for rhythmic analysis…");

        var info = new ProcessStartInfo
        {
            FileName = FfmpegMediaService.FindTool("ffmpeg"),
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[]
        {
            "-hide_banner", "-loglevel", "error", "-nostdin",
            "-ss", clip.SourceIn.ToString("0.######",
                System.Globalization.CultureInfo.InvariantCulture),
            "-i", asset.FilePath,
            "-vn", "-sn", "-dn",
            "-t", analyzeSeconds.ToString("0.######",
                System.Globalization.CultureInfo.InvariantCulture),
            "-ac", "1", "-ar", SampleRate.ToString(),
            "-f", "s16le", "pipe:1"
        })
            info.ArgumentList.Add(arg);
        byte[] audio;
        using (var child = ChildProcess.Start(info, "music beat analyzer", token))
        {
            using var data = new MemoryStream();
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var read = await child.Process.StandardOutput.BaseStream
                    .ReadAsync(buffer, token);
                if (read == 0) break;
                if (data.Length + read > MaxRawBytes)
                    throw new InvalidDataException(
                        "The decoded audio exceeded the 10-minute analysis limit.");
                data.Write(buffer, 0, read);
            }
            await child.WaitForSuccessAsync("Unable to decode the music track", token);
            audio = data.ToArray();
        }

        token.ThrowIfCancellationRequested();
        progress?.Invoke("Detecting transients, tempo regions and downbeats…");
        return await Task.Run(() => AnalyzePcm(audio, clip, token), token);
    }

    /// <summary>Separate from decoding so tests can exercise the rhythm
    /// estimator with deterministic synthetic PCM.</summary>
    internal static MusicBeatGrid AnalyzePcm(
        byte[] pcm, TimelineClip clip, CancellationToken token = default)
    {
        var samples = pcm.Length / 2;
        if (samples < SampleRate * 3)
            throw new InvalidOperationException("The music clip is too short to establish a tempo.");
        var frames = (samples - FftSize) / Hop + 1;
        if (frames < 50)
            throw new InvalidOperationException("Insufficient audio frames for beat analysis.");

        var hann = new double[FftSize];
        for (var i = 0; i < FftSize; i++)
            hann[i] = .5 - .5 * Math.Cos(2 * Math.PI * i / (FftSize - 1));

        var real = new double[FftSize];
        var imag = new double[FftSize];
        var previousSpectrum = new double[FftSize / 2];
        var novelty = new double[frames];
        var previousEnergy = 0.0;

        for (var frame = 0; frame < frames; frame++)
        {
            if ((frame & 127) == 0) token.ThrowIfCancellationRequested();
            var offset = frame * Hop;
            var rms = 0.0;
            for (var i = 0; i < FftSize; i++)
            {
                var index = (offset + i) * 2;
                var sample = (short)(pcm[index] | pcm[index + 1] << 8) / 32768.0;
                rms += sample * sample;
                real[i] = sample * hann[i];
                imag[i] = 0;
            }
            Fft(real, imag);
            var flux = 0.0;
            var weights = 0.0;
            for (var bin = 2; bin < FftSize / 2; bin++)
            {
                var level = Math.Log(1 + Math.Sqrt(
                    real[bin] * real[bin] + imag[bin] * imag[bin]));
                var diff = Math.Max(0, level - previousSpectrum[bin]);
                var weight = bin < 16 ? 2.4 : bin < 64 ? 1.5 : 1;
                flux += weight * diff;
                weights += weight;
                previousSpectrum[bin] = level;
            }
            rms = Math.Sqrt(rms / FftSize);
            var energyChange = Math.Max(0, rms - previousEnergy);
            previousEnergy = rms;
            novelty[frame] = flux / Math.Max(1, weights) +
                energyChange * .15;
        }

        // Adapt threshold to the local soundscape, rather than a single
        // global loudness. This also works when the track becomes quiet.
        var onsets = new List<Onset>();
        var radius = Math.Max(6, (int)(.7 / SecondsPerHop));
        var prefix = new double[frames + 1];
        var prefixSquares = new double[frames + 1];
        for (var i = 0; i < frames; i++)
        {
            prefix[i + 1] = prefix[i] + novelty[i];
            prefixSquares[i + 1] = prefixSquares[i] + novelty[i] * novelty[i];
        }
        for (var i = 3; i < frames - 3; i++)
        {
            var left = Math.Max(0, i - radius);
            var right = Math.Min(frames, i + radius + 1);
            var mean = (prefix[right] - prefix[left]) / (right - left);
            var variance = Math.Max(0,
                (prefixSquares[right] - prefixSquares[left]) /
                (right - left) - mean * mean);
            var standard = Math.Sqrt(variance);
            if (novelty[i] < mean + .65 * standard ||
                novelty[i] < .0007 ||
                novelty[i] < novelty[i - 1] ||
                novelty[i] < novelty[i + 1]) continue;
            var strength = Math.Clamp((novelty[i] - mean) /
                Math.Max(.0002, standard), 0, 8);
            var time = (i * Hop + FftSize * .5) / SampleRate;
            if (onsets.Count > 0 && time - onsets[^1].Time < .125)
            {
                if (strength > onsets[^1].Strength)
                    onsets[^1] = new Onset(time, strength);
            }
            else onsets.Add(new Onset(time, strength));
        }

        if (onsets.Count < 8)
            throw new InvalidOperationException(
                "Not enough rhythmic transients were detected (the track may be silent or ambient).");

        var duration = Math.Min(clip.Duration, samples / (double)SampleRate);
        var windows = EstimateTempoWindows(onsets, duration, token);
        if (windows.Count == 0)
            throw new InvalidOperationException(
                "No sufficiently consistent beat tempo was detected. Try clearer rhythmic music.");

        // A new tempo requires two consecutive windows agreeing on the new
        // tempo. This prevents brief percussion fills from flickering BPM.
        var first = windows[0];
        var changes = new List<MusicTempoChange>
        {
            new(0, Math.Round(first.Bpm, 1), first.Confidence)
        };
        var currentBpm = first.Bpm;
        for (var i = 1; i + 1 < windows.Count; i++)
        {
            var a = windows[i];
            var b = windows[i + 1];
            if (Math.Abs(a.Bpm - currentBpm) < 8 ||
                Math.Abs(a.Bpm - b.Bpm) > 6 ||
                a.Start - changes[^1].Offset < 12) continue;
            var time = Math.Clamp(a.Start + 6, 0, duration - .001);
            if (time <= changes[^1].Offset + 1) continue;
            var bpm = (a.Bpm + b.Bpm) * .5;
            changes.Add(new MusicTempoChange(time,
                Math.Round(bpm, 1), Math.Min(a.Confidence, b.Confidence)));
            currentBpm = bpm;
        }

        var beats = new List<MusicBeat>();
        for (var region = 0; region < changes.Count; region++)
        {
            token.ThrowIfCancellationRequested();
            var from = changes[region].Offset;
            var to = region + 1 < changes.Count
                ? changes[region + 1].Offset : duration;
            var period = 60 / changes[region].Bpm;
            if (to - from < period) continue;
            var localOnsets = onsets.Where(o => o.Time >= from &&
                o.Time < to).ToArray();
            var bestPhase = 0.0;
            var bestScore = -1.0;
            for (var phase = 0.0; phase < period; phase += SecondsPerHop)
            {
                var score = 0.0;
                foreach (var onset in localOnsets)
                {
                    var distance = Math.Abs((onset.Time - from - phase + period * 50.5)
                        % period - period * .5);
                    score += onset.Strength *
                        Math.Exp(-.5 * Math.Pow(distance / .075, 2));
                }
                if (score > bestScore) { bestScore = score; bestPhase = phase; }
            }
            var localBeats = new List<(double Time, double Accent)>();
            for (var t = from + bestPhase; t < to - .0001; t += period)
            {
                var accent = localOnsets
                    .Where(o => Math.Abs(o.Time - t) <= .095)
                    .Sum(o => o.Strength);
                localBeats.Add((t, Math.Clamp(accent / 5, 0, 1)));
            }
            if (localBeats.Count == 0) continue;
            var phaseAccent = new double[4];
            for (var i = 0; i < localBeats.Count; i++)
                phaseAccent[i % 4] += localBeats[i].Accent;
            var downbeatPhase = Array.IndexOf(phaseAccent, phaseAccent.Max());
            for (var i = 0; i < localBeats.Count; i++)
            {
                var point = localBeats[i];
                if (beats.Count > 0 && point.Time - beats[^1].Offset < .16)
                    continue;
                if (beats.Count >= MusicBeatGrid.MaxBeats) break;
                beats.Add(new MusicBeat(Math.Round(point.Time, 5),
                    i % 4 == downbeatPhase, point.Accent));
            }
        }
        if (beats.Count < 2)
            throw new InvalidOperationException("No usable beat grid was resolved for the music.");
        var grid = new MusicBeatGrid(clip.Id, clip.MediaId,
            clip.SourceIn, clip.Duration, beats.ToArray(), changes.ToArray());
        if (!MusicBeatGrid.IsValid(grid))
            throw new InvalidOperationException("Detected beats could not be validated.");
        return grid;
    }

    private static List<TempoWindow> EstimateTempoWindows(
        List<Onset> onsets, double duration, CancellationToken token)
    {
        const double windowDuration = 24;
        const double stride = 12;
        var windows = new List<TempoWindow>();
        for (double start = 0; start < duration - 2; start += stride)
        {
            token.ThrowIfCancellationRequested();
            var end = Math.Min(duration, start + windowDuration);
            var local = onsets.Where(o => o.Time >= start && o.Time < end).ToArray();
            if (local.Length < 6) continue;
            var bins = Math.Max(1, (int)Math.Ceiling((end - start) / SecondsPerHop));
            var strengths = new double[bins];
            foreach (var point in local)
            {
                var index = (int)((point.Time - start) / SecondsPerHop);
                if (index >= 0 && index < bins)
                    strengths[index] = Math.Max(strengths[index], point.Strength);
            }
            var best = 0.0;
            var bestLag = -1;
            var strengthsSquared = strengths.Sum(v => v * v);
            for (var lag = (int)Math.Floor(60 / (180 * SecondsPerHop));
                 lag <= (int)Math.Ceiling(60 / (60 * SecondsPerHop)); lag++)
            {
                var match = 0.0;
                for (var i = lag; i < bins; i++)
                    match += strengths[i] * strengths[i - lag];
                // Lower/higher half-tempo ambiguity is unavoidable in
                // rhythmic material; prefer the best self-consistent pulse.
                var score = match / Math.Max(.0001, strengthsSquared);
                if (score > best) { best = score; bestLag = lag; }
            }
            if (bestLag < 0 || best < .055) continue;
            var coarseBpm = Math.Clamp(60 / (bestLag * SecondsPerHop), 60, 180);
            // An FFT hop is 32 ms, and rounding a 120 BPM period to 16
            // hops gives 117.19 BPM: after a long montage that drifts
            // seconds away from real music. Refine BPM at 0.1 precision
            // using continuous onset phase coherence over the whole window.
            var refinedBpm = coarseBpm;
            var bestPhaseStrength = -1.0;
            var mass = Math.Max(.001, local.Sum(o => o.Strength));
            var low = Math.Max(60, coarseBpm - 9);
            var high = Math.Min(180, coarseBpm + 9);
            for (var candidate = low; candidate <= high; candidate += .1)
            {
                var r = 0.0;
                var im = 0.0;
                var angularFrequency = 2 * Math.PI * candidate / 60;
                foreach (var onset in local)
                {
                    var angle = (onset.Time - start) * angularFrequency;
                    r += onset.Strength * Math.Cos(angle);
                    im += onset.Strength * Math.Sin(angle);
                }
                var coherence = Math.Sqrt(r * r + im * im) / mass;
                if (coherence > bestPhaseStrength)
                {
                    bestPhaseStrength = coherence;
                    refinedBpm = candidate;
                }
            }
            windows.Add(new TempoWindow(start, Math.Round(refinedBpm, 2),
                Math.Clamp(Math.Max(best * 1.6, bestPhaseStrength * .7), 0, 1)));
        }
        return windows;
    }

    private static void Fft(double[] real, double[] imag)
    {
        var length = real.Length;
        for (var i = 1, j = 0; i < length; i++)
        {
            var bit = length >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i >= j) continue;
            (real[i], real[j]) = (real[j], real[i]);
            (imag[i], imag[j]) = (imag[j], imag[i]);
        }
        for (var size = 2; size <= length; size *= 2)
        {
            var angle = -2 * Math.PI / size;
            var stepCos = Math.Cos(angle);
            var stepSin = Math.Sin(angle);
            for (var first = 0; first < length; first += size)
            {
                var c = 1.0;
                var s = 0.0;
                for (var j = 0; j < size / 2; j++)
                {
                    var a = first + j;
                    var b = a + size / 2;
                    var r = c * real[b] - s * imag[b];
                    var im = c * imag[b] + s * real[b];
                    real[b] = real[a] - r;
                    imag[b] = imag[a] - im;
                    real[a] += r;
                    imag[a] += im;
                    var nextC = c * stepCos - s * stepSin;
                    s = c * stepSin + s * stepCos;
                    c = nextC;
                }
            }
        }
    }
}
