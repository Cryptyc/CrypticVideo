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

    public static string TrackFilters(AudioTrackSettings strip)
    {
        var filters = new List<string>();
        if (strip.NoiseReductionEnabled)
            filters.Add($"afftdn=nr={N(Math.Max(.1, strip.NoiseReductionDb))}");
        if (strip.EqLowDb != 0)
            filters.Add($"bass=g={N(strip.EqLowDb)}:f=120");
        if (strip.EqMidDb != 0)
            filters.Add($"equalizer=f=1000:width_type=o:width=1:g={N(strip.EqMidDb)}");
        if (strip.EqHighDb != 0)
            filters.Add($"treble=g={N(strip.EqHighDb)}:f=6000");
        if (strip.CompressorEnabled)
            filters.Add($"acompressor=threshold={Linear(strip.CompressorThresholdDb)}:" +
                $"ratio={N(strip.CompressorRatio)}:attack=20:release=250:makeup=1");
        if (strip.GainDb != 0)
            filters.Add($"volume={Linear(strip.GainDb)}");
        if (strip.Pan != 0)
        {
            // Stereo balance: at centre both original channels are unchanged.
            // The opposite channel attenuates smoothly toward either edge.
            var left = strip.Pan > 0 ? Math.Cos(strip.Pan * Math.PI / 2) : 1;
            var right = strip.Pan < 0 ? Math.Cos(-strip.Pan * Math.PI / 2) : 1;
            filters.Add($"pan=stereo|c0={N(left)}*c0|c1={N(right)}*c1");
        }
        filters.Add("anull");
        return string.Join(",", filters);
    }

    public static string MasterFilters(MasterAudioSettings master)
    {
        var filters = new List<string>();
        if (master.GainDb != 0) filters.Add($"volume={Linear(master.GainDb)}");
        if (master.LimiterEnabled)
            filters.Add($"alimiter=limit={Linear(master.LimiterCeilingDb)}:level=0:latency=1");
        filters.Add("anull");
        return string.Join(",", filters) + ",";
    }
}
