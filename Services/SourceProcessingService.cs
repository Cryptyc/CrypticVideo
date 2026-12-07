using System.Security.Cryptography;
using System.Text;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Canonical source filters shared by rendering and source-aware analysis.
/// The comma conventions match the FFmpeg clip graph: video and audio FX are
/// suffixes, mapping is a prefix, normalization is a complete chain prefix.</summary>
internal static class SourceProcessingService
{
    public const string AudioNormalization = "aresample=48000,aformat=channel_layouts=stereo,";

    /// <summary>Isolated draft image through the production composite graph,
    /// with the current sequence canvas/working space and no timeline FX.
    /// Never assign the draft to the project or its caches.</summary>
    public static RenderSequence PreviewSequence(MediaAsset asset, SourceMediaSettings draft,
        SequenceSettings canvas, ColourManagementSettings colour, double time)
    {
        if (!asset.HasVideo || !double.IsFinite(time) ||
            !SourceMediaSettings.IsValid(draft, asset.DurationSeconds, asset.HasVideo,
                asset.HasAudio, asset.AudioChannelLayout))
            throw new ArgumentException("Invalid source preview settings.");
        var frame = 1d / canvas.FrameRate.Value;
        var at = asset.IsStillImage ? 0 : Math.Clamp(time, 0, Math.Max(0, asset.DurationSeconds - frame));
        var clip = new RenderClip(asset.Name, asset.FilePath, 0, 0, frame, at,
            new ClipEffects(), false, false, "", Array.Empty<ClipKeyframe>(),
            VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0,
            IsStillImage: asset.IsStillImage, ColourInfo: asset.ColourInfo,
            Fit: CanvasFit.Fit, SourceCorrection: draft.Correction,
            SourceEffects: draft.EffectList.ToArray());
        return new RenderSequence(new[] { clip }, frame, canvas, ColourSettings: colour);
    }

    public static string Video(SourceCorrection? correction, IEnumerable<StackEffect>? effects) =>
        ClipEffectFilterBuilder.ColourGrade(correction?.ToGrade()) +
        StackEffectFilterBuilder.Video(effects?.Where(e => !StackEffectRules.IsAudio(e.Kind)));

    public static string AudioMapping(SourceAudioMapping mapping) =>
        SourceMediaSettings.AudioFilter(mapping);

    public static string AudioEffects(IEnumerable<StackEffect>? effects) =>
        StackEffectFilterBuilder.Audio(effects);

    public static string AudioAfterTiming(IEnumerable<StackEffect>? effects)
    {
        var filters = AudioEffects(effects);
        return AudioNormalization + (filters.Length == 0 ? "" : "anull" + filters + ",");
    }

    public static string AudioAnalysisPrefix(SourceMediaSettings settings) =>
        AudioMapping(settings.AudioMapping) + AudioAfterTiming(settings.EffectList);

    // Path-independent so save-as, archive and relink to the same recording
    // retain analysis. Physical replacement is separately guarded by the UI.
    public static string AudioIdentity(MediaAsset asset) =>
        AudioIdentity(asset.Id, asset.SourceSettings);

    internal static string AudioIdentity(string id, SourceMediaSettings settings) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            "source-audio-v1\n" + id + "\n" + AudioAnalysisPrefix(settings))));

    public static bool SameAudioProcessing(SourceMediaSettings a, SourceMediaSettings b) =>
        AudioAnalysisPrefix(a) == AudioAnalysisPrefix(b);

    private static bool Matches(string? stamp, MediaAsset asset)
    {
        // Pre-v23 analysis sampled the original signal; only neutral source
        // routing/FX can safely use a legacy untagged result.
        if (string.IsNullOrEmpty(stamp))
            return SameAudioProcessing(asset.SourceSettings, new SourceMediaSettings());
        return string.Equals(stamp, AudioIdentity(asset), StringComparison.Ordinal);
    }

    public static DialogueCleanupSettings EffectiveCleanup(DialogueCleanupSettings settings, MediaAsset asset)
    {
        var result = settings;
        if (settings.NoiseBands is not null && !Matches(settings.NoiseSourceIdentity, asset))
            result = result with { NoiseBands = null, ReduceNoise = false, NoiseSourceIdentity = null };
        if (settings.LoudnessMatchGainDb != 0 && !Matches(settings.LoudnessSourceIdentity, asset))
            result = result with { LoudnessMatchGainDb = 0, LoudnessSourceIdentity = null };
        return result;
    }

    // Used before changing settings, then applied across all sequences.
    // Render capture independently checks the stored signature so an older
    // timeline undo/clipboard snapshot cannot silently reactivate stale analysis.
    public static bool HasSampledAnalysis(DialogueCleanupSettings settings) =>
        settings.NoiseBands is not null || settings.LoudnessMatchGainDb != 0;

    public static DialogueCleanupSettings ClearSampledAnalysis(DialogueCleanupSettings settings) =>
        settings with
        {
            NoiseBands = null,
            ReduceNoise = settings.NoiseBands is null && settings.ReduceNoise,
            NoiseSourceIdentity = null,
            LoudnessMatchGainDb = 0,
            LoudnessSourceIdentity = null
        };
}
