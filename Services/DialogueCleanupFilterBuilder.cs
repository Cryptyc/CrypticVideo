using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Build the same clip-local FFmpeg dialogue filters in preview and export.
/// Avoid model files and user-authored filter expressions; all settings are
/// strongly typed and validated before producing filter syntax.
/// </summary>
internal static class DialogueCleanupFilterBuilder
{
    // These effects retain analysis or envelope state. Bounce each full
    // edited clip before preview slicing; never independently restart them.
    internal static bool RequiresContinuousHistory(DialogueCleanupSettings? settings) =>
        settings is { } s && (s.RepairClipping || s.RemoveClicks || s.ReduceNoise ||
            (s.ReduceRoomTail && s.RoomTailReductionDb > 0) || s.EnhanceVoice ||
            (s.DeEss && s.DeEssStrength > 0) || s.RemoveHum);

    private static string N(double value) => ClipEffectFilterBuilder.Number(value);

    /// <summary>Returns a comma-prefixed chain, or empty string.</summary>
    public static string Audio(DialogueCleanupSettings? settings,
        bool includeMatchGain = true)
    {
        if (!DialogueCleanupSettings.IsValid(settings))
            throw new ArgumentException("Invalid dialogue cleanup settings.");
        var s = settings ?? new DialogueCleanupSettings();
        var filters = new List<string>();

        // Overlap-add repair filters preserve the programme sample count;
        // timestamps remain unchanged. Repair before noise profiling/EQ.
        if (s.RepairClipping)
            filters.Add("adeclip=w=20:o=75:t=" + N(s.ClipThreshold));
        if (s.RemoveClicks)
            filters.Add("adeclick=w=20:o=75:t=" + N(s.ClickThreshold));

        if (s.RemoveHum)
        {
            // Narrow fundamental + harmonic notches. Hz-width rather than Q
            // keeps 50/60 Hz mains rejection narrow across sampling rates.
            for (var harmonic = 1; harmonic <= 3; harmonic++)
                filters.Add("bandreject=f=" + (s.HumFrequencyHz * harmonic) +
                    ":t=h:w=" + (8 + harmonic * 3));
        }

        if (s.ReduceNoise)
        {
            var denoise = "afftdn=nr=" + N(s.NoiseReductionDb) +
                ":nf=-50";
            if (s.NoiseBands is { Length: 15 } bands)
                denoise += ":nt=c:bn='" + string.Join(" ",
                    bands.Select(N)) + "'";
            if (s.AdaptiveNoise) denoise += ":tn=1";
            if (s.NoiseSmoothing != 0) denoise += ":gs=" + s.NoiseSmoothing;
            filters.Add(AudioMixerFilterBuilder.CompensatedDenoise(denoise));
        }

        // Downward expansion attenuates low-level late room tails between
        // words. It cannot separate reflections overlapping direct speech.
        if (s.ReduceRoomTail && s.RoomTailReductionDb > 0)
            filters.Add("agate=mode=downward:threshold=" + N(Math.Pow(10, s.RoomTailThresholdDb / 20)) +
                ":range=" + N(Math.Pow(10, -s.RoomTailReductionDb / 20)) +
                ":ratio=3:attack=5:release=" + N(s.RoomTailReleaseMs) + ":knee=2:detection=rms:link=maximum");

        if (s.EnhanceVoice)
        {
            filters.Add("highpass=f=75");
            filters.Add("equalizer=f=2600:width_type=o:width=1:g=" +
                N(1 + s.VoiceStrength * 3.5));
            filters.Add("acompressor=threshold=0.09:ratio=" +
                N(1.5 + s.VoiceStrength * 1.5) +
                ":attack=18:release=180:makeup=1");
        }

        if (s.DeEss && s.DeEssStrength > 0)
            filters.Add("deesser=i=" + N(s.DeEssStrength) +
                ":m=" + N(.3 + s.DeEssStrength * .55) + ":f=0.5:s=o");

        if (includeMatchGain && Math.Abs(s.LoudnessMatchGainDb) > .00001)
            filters.Add("volume=" + N(s.LoudnessMatchGainDb) + "dB");

        return filters.Count == 0 ? "" : "," + string.Join(",", filters);
    }
}
