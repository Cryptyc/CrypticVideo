using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Stereo track-bus effects and master processing, shared by live preview and
/// file export. All numeric expressions are invariant-culture FFmpeg values.
/// Zero/disabled parameters intentionally emit no filter to avoid coloration.
/// </summary>
internal static class AudioMixerFilterBuilder
{
    private static string N(double value) => ClipEffectFilterBuilder.Number(value);
    private static string Linear(double decibels) => N(Math.Pow(10, decibels / 20));

    // Commas in FFmpeg expressions must be escaped for the filtergraph
    // parser even when the expression is nested inside a named option.
    private static string Envelope(IReadOnlyList<AudioAutomationPoint> keys,
        double sequenceOffset)
    {
        var time = sequenceOffset == 0 ? "t" :
            "(t+" + N(sequenceOffset) + ")";
        if (keys.Count == 1) return N(keys[0].Value);
        // FFmpeg has a finite recursive expression parser. A linear
        // if/else chain fails on roughly a hundred automation knots.
        // Search the piecewise-linear intervals in a balanced tree.
        string Branch(int first, int last)
        {
            if (last == first + 1)
            {
                var a = keys[first];
                var b = keys[last];
                return N(a.Value) + "+(" + N(b.Value - a.Value) +
                    ")*(" + time + "-" + N(a.Time) + ")/" + N(b.Time - a.Time);
            }
            var middle = first + (last - first) / 2;
            return "if(lt(" + time + "\\," + N(keys[middle].Time) + ")\\," +
                Branch(first, middle) + "\\," + Branch(middle, last) + ")";
        }
        return "if(lt(" + time + "\\," + N(keys[0].Time) + ")\\," +
            N(keys[0].Value) + "\\,if(lt(" + time + "\\," + N(keys[^1].Time) +
            ")\\," + Branch(0, keys.Count - 1) + "\\," + N(keys[^1].Value) + "))";
    }

    // afftdn's 25 ms analysis hop at 48 kHz delays the signal by 1,200
    // samples. Feed the tail with zeros and remove precisely that leading
    // delay before subsequent automation/summing. Both preview and export
    // consume the same time-aligned strip, including short clips.
    internal static string CompensatedDenoise(string filter) =>
        "aresample=48000,apad=pad_len=1200," + filter +
        ",atrim=start_sample=1200,asetpts=PTS-STARTPTS";

    public static string TrackFilters(AudioTrackSettings strip, double sequenceOffset = 0) =>
        TrackInserts(strip) is var inserts && inserts != "anull"
            ? inserts + "," + TrackFader(strip, sequenceOffset)
            : TrackFader(strip, sequenceOffset);

    internal static string TrackInserts(AudioTrackSettings strip)
    {
        var filters = new List<string>();
        if (strip.NoiseReductionEnabled)
            filters.Add(CompensatedDenoise($"afftdn=nr={N(Math.Max(.1, strip.NoiseReductionDb))}"));
        if (strip.EqLowDb != 0)
            filters.Add($"bass=g={N(strip.EqLowDb)}:f=120");
        if (strip.EqMidDb != 0)
            filters.Add($"equalizer=f=1000:width_type=o:width=1:g={N(strip.EqMidDb)}");
        if (strip.EqHighDb != 0)
            filters.Add($"treble=g={N(strip.EqHighDb)}:f=6000");
        if (strip.CompressorEnabled)
            filters.Add($"acompressor=threshold={Linear(strip.CompressorThresholdDb)}:" +
                $"ratio={N(strip.CompressorRatio)}:attack=20:release=250:makeup=1");

        return filters.Count == 0 ? "anull" : string.Join(",", filters);
    }

    internal static string TrackFader(AudioTrackSettings strip, double sequenceOffset = 0, int channels = 2)
    {
        var filters = new List<string>();
        if (strip.GainAutomation is { Count: > 0 } gain)
        {
            // volume:eval=frame steps once per decoder block. Evaluate each
            // sample instead, matching managed preview's timeline envelope.
            var expression = "pow(10\\,(" + Envelope(gain, sequenceOffset) + ")/20)";
            filters.Add("aeval=exprs='" + string.Join("|", Enumerable.Range(0, channels).Select(c => $"val({c})*" + expression)) + "'" + (channels == 6 ? ":channel_layout=5.1" : ""));
        }
        else if (strip.GainDb != 0)
            filters.Add($"volume={Linear(strip.GainDb)}");

        if (strip.PanAutomation is { Count: > 0 } pan)
        {
            // FFmpeg's static pan filter has no timeline clock. aeval
            // supports t (sample time in seconds) and allows true live
            // left/right pan curves with no additional decoder.
            var expression = Envelope(pan, sequenceOffset);
            string Pan(int c)
            {
                if (channels == 6 && c is 2 or 3) return $"val({c})";
                var right = c is 1 or 5;
                return $"val({c})*cos(max(0\\," + (right ? "-" : "") + "(" + expression + "))*PI/2)";
            }
            filters.Add("aeval=exprs='" + string.Join("|", Enumerable.Range(0, channels).Select(Pan)) +
                "'" + (channels == 6 ? ":channel_layout=5.1" : ""));
        }
        else if (strip.Pan != 0)
        {
            // Stereo balance: centre preserves both source channels.
            var left = strip.Pan > 0 ? Math.Cos(strip.Pan * Math.PI / 2) : 1;
            var right = strip.Pan < 0 ? Math.Cos(-strip.Pan * Math.PI / 2) : 1;
            filters.Add(channels == 6
                ? $"pan=5.1|FL={N(left)}*FL|FR={N(right)}*FR|FC=FC|LFE=LFE|BL={N(left)}*BL|BR={N(right)}*BR"
                : $"pan=stereo|c0={N(left)}*c0|c1={N(right)}*c1");
        }

        filters.Add("anull");
        return string.Join(",", filters);
    }

    public static string DuckingFilter(AudioTrackSettings music)
    {
        // A2 is the programme/music target; A1 is the dialogue trigger.
        // Ratio is a compressor ratio, not a promised fixed dB reduction.
        return "sidechaincompress=threshold=" + Linear(music.DuckThresholdDb) +
            ":ratio=" + N(music.DuckRatio) +
            ":attack=" + N(music.DuckAttackMs) +
            ":release=" + N(music.DuckReleaseMs) +
            ":makeup=1:mix=1:detection=rms";
    }

    public static string MasterFilters(MasterAudioSettings master)
    {
        var filters = new List<string>();
        if (master.GainDb != 0) filters.Add($"volume={Linear(master.GainDb)}");
        if (master.LoudnessNormalizeEnabled)
        {
            // Single-pass EBU R128 dynamic normalization works in both
            // realtime preview windows and full-sequence export. Because
            // realtime windows are measured independently, exact final
            // integrated LUFS must be judged from the whole export.
            filters.Add("loudnorm=I=" + N(master.TargetLufs) +
                ":LRA=11:TP=" + N(master.TruePeakDb) +
                ":linear=false");
            // loudnorm can internally oversample to 192 kHz.
            filters.Add("aresample=48000");
        }
        if (master.LimiterEnabled)
            filters.Add($"alimiter=limit={Linear(master.LimiterCeilingDb)}:level=0:latency=1");
        filters.Add("anull");
        return string.Join(",", filters) + ",";
    }
}
