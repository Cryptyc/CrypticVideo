namespace CrypticVideo.Models;

/// <summary>Non-destructive, clip-local dialogue processing. The sampled 15-band
/// noise signature is saved with the project, not as a temporary file.</summary>
public sealed record DialogueCleanupSettings(
    bool EnhanceVoice = false, double VoiceStrength = .55,
    bool RemoveHum = false, int HumFrequencyHz = 50,
    bool DeEss = false, double DeEssStrength = .5,
    bool ReduceNoise = false, double NoiseReductionDb = 12,
    double[]? NoiseBands = null,
    double LoudnessMatchGainDb = 0)
{
    public static bool IsValid(DialogueCleanupSettings? settings)
    {
        if (settings is null) return true; // Older projects
        return double.IsFinite(settings.VoiceStrength) &&
            settings.VoiceStrength is >= 0 and <= 1 &&
            settings.HumFrequencyHz is 50 or 60 &&
            double.IsFinite(settings.DeEssStrength) &&
            settings.DeEssStrength is >= 0 and <= 1 &&
            double.IsFinite(settings.NoiseReductionDb) &&
            settings.NoiseReductionDb is >= 1 and <= 30 &&
            double.IsFinite(settings.LoudnessMatchGainDb) &&
            settings.LoudnessMatchGainDb is >= -24 and <= 24 &&
            (settings.NoiseBands is null ||
             (settings.NoiseBands.Length == 15 &&
              settings.NoiseBands.All(b => double.IsFinite(b) &&
                  b is >= -100 and <= 100)));
    }

    public DialogueCleanupSettings DeepCopy() =>
        this with { NoiseBands = NoiseBands?.ToArray() };
}
