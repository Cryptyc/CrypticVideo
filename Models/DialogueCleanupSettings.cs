namespace CrypticVideo.Models;

/// <summary>Non-destructive, clip-local dialogue processing. The sampled 15-band
/// noise signature is saved with the project, not as a temporary file.</summary>
public sealed record DialogueCleanupSettings(
    bool EnhanceVoice = false, double VoiceStrength = .55,
    bool RemoveHum = false, int HumFrequencyHz = 50,
    bool DeEss = false, double DeEssStrength = .5,
    bool ReduceNoise = false, double NoiseReductionDb = 12,
    double[]? NoiseBands = null,
    double LoudnessMatchGainDb = 0,
    string? NoiseSourceIdentity = null, string? LoudnessSourceIdentity = null,
    bool RemoveClicks = false, double ClickThreshold = 2,
    bool RepairClipping = false, double ClipThreshold = 10,
    bool AdaptiveNoise = false, int NoiseSmoothing = 0,
    bool ReduceRoomTail = false, double RoomTailThresholdDb = -35,
    double RoomTailReductionDb = 9, double RoomTailReleaseMs = 120)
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
            double.IsFinite(settings.ClickThreshold) && settings.ClickThreshold is >= 1 and <= 100 &&
            double.IsFinite(settings.ClipThreshold) && settings.ClipThreshold is >= 1 and <= 100 &&
            settings.NoiseSmoothing is >= 0 and <= 50 &&
            double.IsFinite(settings.RoomTailThresholdDb) && settings.RoomTailThresholdDb is >= -60 and <= -12 &&
            double.IsFinite(settings.RoomTailReductionDb) && settings.RoomTailReductionDb is >= 0 and <= 24 &&
            double.IsFinite(settings.RoomTailReleaseMs) && settings.RoomTailReleaseMs is >= 40 and <= 400 &&
            ValidIdentity(settings.NoiseSourceIdentity) && ValidIdentity(settings.LoudnessSourceIdentity) &&
            (settings.NoiseBands is null ||
             (settings.NoiseBands.Length == 15 &&
              settings.NoiseBands.All(b => double.IsFinite(b) &&
                  b is >= -100 and <= 100)));
    }

    private static bool ValidIdentity(string? value) => string.IsNullOrEmpty(value) ||
        (value.Length == 64 && value.All(Uri.IsHexDigit));

    public DialogueCleanupSettings DeepCopy() =>
        this with { NoiseBands = NoiseBands?.ToArray() };
}
