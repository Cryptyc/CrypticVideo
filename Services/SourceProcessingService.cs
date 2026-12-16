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
        // Seek with pre-roll and decode a bounded source-aware window; a
        // single 60fps output interval may contain no 24fps input sample.
        var rate = canvas.FrameRate.Value;
        var sourceFps = asset.FramesPerSecond is > 0 and <= 240 ? asset.FramesPerSecond : 24;
        var targetFrame = Math.Max(0L, (long)Math.Floor(Math.Clamp(time, 0,
            Math.Max(0, asset.DurationSeconds - 1 / rate)) * rate + 1e-7));
        var padding = Math.Clamp((long)Math.Ceiling(rate * Math.Max(.25, 3 / sourceFps)), 1, (long)(8 * rate));
        var firstFrame = asset.IsStillImage ? 0 : Math.Max(0, targetFrame - padding);
        var at = firstFrame / rate;
        var duration = asset.IsStillImage ? 1 / rate : Math.Max(1 / rate,
            Math.Min(asset.DurationSeconds - at, (targetFrame - firstFrame + padding + 1) / rate));
        var clip = new RenderClip(asset.Name, asset.FilePath, 0, 0, duration, at,
            new ClipEffects(), false, false, "", Array.Empty<ClipKeyframe>(),
            VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0,
            IsStillImage: asset.IsStillImage, ColourInfo: asset.ColourInfo,
            Fit: CanvasFit.Fit, SourceCorrection: draft.Correction,
            SourceEffects: draft.EffectList.ToArray());
        return new RenderSequence(new[] { clip }, duration, canvas, ColourSettings: colour);
    }

    internal static int PreviewFrame(RenderSequence window, double time)
    {
        if (window.Clips[0].IsStillImage) return 0;
        var rate = window.FramesPerSecond;
        var frame = (int)Math.Floor((time - window.Clips[0].SourceIn) * rate + 1e-7);
        return Math.Clamp(frame, 0, Math.Max(0, (int)Math.Floor(window.DurationSeconds * rate + 1e-7) - 1));
    }

    public static string Video(SourceCorrection? correction, IEnumerable<StackEffect>? effects, int layer = 0, int bitDepth = 8, double pixelScale = 1) =>
        ClipEffectFilterBuilder.ColourGrade(correction?.ToGrade(), bitDepth) +
        StackEffectFilterBuilder.Video(effects?.Where(e => !StackEffectRules.IsAudio(e.Kind)),
            layer, labelPrefix: "source", bitDepth: bitDepth, pixelScale: pixelScale);

    public static string AudioMapping(SourceAudioMapping mapping) =>
        SourceMediaSettings.AudioFilter(mapping);

    public static string AudioEffects(IEnumerable<StackEffect>? effects) =>
        StackEffectFilterBuilder.Audio(effects);

    public static string AudioAfterTiming(IEnumerable<StackEffect>? effects, string? normalization = null)
    {
        var filters = AudioEffects(effects);
        return (normalization ?? AudioNormalization) + (filters.Length == 0 ? "" : "anull" + filters + ",");
    }

    public static string AudioAnalysisPrefix(SourceMediaSettings settings) =>
        AudioMapping(settings.AudioMapping) + AudioAfterTiming(settings.EffectList);

    internal static bool ValidGeneration(string? generation) =>
        string.IsNullOrEmpty(generation) || Guid.TryParseExact(generation, "N", out _);

    // Path-independent for save-as and verified byte-identical copies; a
    // different recording with the same stable media ID gets a new generation.
    public static string AudioIdentity(MediaAsset asset) =>
        AudioIdentity(asset.Id, asset.SourceSettings, asset.SourceGeneration);

    internal static string AudioIdentity(string id, SourceMediaSettings settings, string generation = "") =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            (generation.Length == 0 ? "source-audio-v1\n" + id + "\n" :
                "source-audio-v2\n" + id + "\n" + generation + "\n") + AudioAnalysisPrefix(settings))));

    public static bool SameAudioProcessing(SourceMediaSettings a, SourceMediaSettings b) =>
        AudioAnalysisPrefix(a) == AudioAnalysisPrefix(b);

    private static bool Matches(string? stamp, MediaAsset asset)
    {
        // Pre-v23 analysis sampled the original signal; only neutral source
        // routing/FX can safely use a legacy untagged result.
        if (string.IsNullOrEmpty(stamp))
            return asset.SourceGeneration.Length == 0 &&
                SameAudioProcessing(asset.SourceSettings, new SourceMediaSettings());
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
