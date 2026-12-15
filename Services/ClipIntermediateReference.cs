using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Session-only video substitution. The editable snapshot and audio
/// retain the original source. Slicing advances MaskLocalStart by exactly
/// the same timeline offset, including still-image clips.</summary>
internal sealed record ClipIntermediateReference(string Path, double LeadingSeconds,
    double OriginalMaskStart, string Generation, VideoColourSpace Profile=VideoColourSpace.Rec709)
{
    internal static RenderClip ForVideo(RenderClip clip)
    {
        if (clip.PreviewIntermediate is not { } baked) return clip;
        var skipped = Math.Max(0, clip.MaskLocalStart - baked.OriginalMaskStart);
        return clip with
        {
            SourcePath = baked.Path, SourceIn = baked.LeadingSeconds + skipped,
            SourceGeneration = baked.Generation,
            Effects = new ClipEffects(), Keyframes = Array.Empty<ClipKeyframe>(),
            HasAudio = false, IsStillImage = false, PreviewVideoPath = null,
            VideoTransition = VideoTransitionKind.None, VideoFadeIn = 0,
            VideoFadeOut = 0, VideoFadeLead = 0, VideoFadeOutAt = null,
            VideoTransitionSoftness = 0, TransitionFullDuration = 0,
            MaskLocalStart = 0, MaskTimelineDuration = clip.Duration,
            MaskSourceAspect = 16d / 9d, Fit = CanvasFit.Stretch,
            BlendMode = ClipBlendMode.Normal,
            Remap = null, StableVideoClock = false,
            ColourInfo = baked.Profile==VideoColourSpace.Rec709
                ? new MediaColourInfo(Detected:SourceColourOverride.Rec709,FullRange:true,Rgb:true)
                : new MediaColourInfo(Detected:baked.Profile==VideoColourSpace.Rec2020Pq?
                    SourceColourOverride.Rec2020Pq:SourceColourOverride.Rec2020Hlg,BitDepth:10),
            SourceCorrection = null, SourceEffects = null,
            SoftwareEffectStack = null, SoftwareEffectTimeOffset = 0,
            PreviewIntermediate = null
        };
    }
}

/// <summary>Read leases keep both the original and baked file unchanged
/// until preview substitution is withdrawn. No project or media asset is
/// modified, and explicit restoration never deletes the user's output.</summary>
internal sealed class ClipIntermediatePreview : IDisposable
{
    private readonly FileStream _source, _baked;
    internal ClipIntermediateReference Reference { get; }
    private readonly RenderClip _original;
    private readonly SequenceSettings _settings;
    private readonly ColourManagementSettings? _colour;
    private readonly double _sourceStart, _sourceEnd;
    private readonly string? _staticIdentity;
    private readonly string _exactIdentity;
    private readonly IntermediateDependencies? _dependencies;

    // Reuse only genuinely source-local static effects. The original full
    // body/handle file is immutable; a changed interval maps to a new offset.
    // Avoid time-dependent effects and external LUT inputs conservatively.
    internal static string? StaticIdentity(RenderClip clip)
    {
        if (clip.IsAudio || clip.IsStillImage || clip.IsAdjustmentLayer ||
            clip.NestedSequence is not null || clip.CaptionText is not null ||
            clip.StableVideoClock || clip.TimeRemap.Enabled ||
            clip.BlendMode != ClipBlendMode.Normal || clip.Keyframes.Count != 0 ||
            clip.VideoTransition != VideoTransitionKind.None ||
            clip.VideoFadeIn != 0 || clip.VideoFadeOut != 0 || clip.VideoFadeLead != 0 ||
            clip.Effects.Masks?.Any(m => m.Enabled) == true ||
            clip.SoftwareEffectStack is not null ||
            Math.Abs(clip.SoftwareEffectTimeOffset) > 1e-8 ||
            !string.IsNullOrEmpty(clip.Effects.Grade?.CubeLutPath))
            return null;
        bool Unsafe(IEnumerable<StackEffect>? stack) => stack?.Any(e => e.Enabled &&
            (StackEffectRules.HasParameterKeys(e) || StackEffectRules.IsTemporal(e.Kind) ||
             e.Kind is StackEffectKind.FilmGrain or StackEffectKind.AnimatedFilmGrain ||
             !string.IsNullOrEmpty(e.Grade?.CubeLutPath))) == true;
        if (Unsafe(clip.Effects.EffectStack) || Unsafe(clip.SourceEffects) ||
            clip.SourceCorrection is { IsNeutral: false })
            return null;
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            clip.SourcePath, clip.SourceGeneration, clip.ColourInfo, clip.Fit,
            clip.MaskSourceAspect, clip.Effects, clip.SourceEffects, clip.SourceCorrection
        });
    }

    private static string ExactIdentity(RenderClip clip) =>
        System.Text.Json.JsonSerializer.Serialize(clip with
        {
            PreviewVideoPath = null, PreviewIntermediate = null,
            Start = 0, TrackIndex = 0, Name = "", HasAudio = false, LinkGroupId = ""
        });

    internal bool TryMap(RenderSequence sequence, RenderClip clip,
        out ClipIntermediateReference? reference)
    {
        reference = null;
        if (clip.ClipId != _original.ClipId || sequence.Settings != _settings ||
            sequence.ColourSettings != _colour)
            return false;
        if (ExactIdentity(clip) == _exactIdentity) { reference = Reference; return true; }
        if (_staticIdentity is null || StaticIdentity(clip) != _staticIdentity ||
            !NativeGpuExportService.IsFrameAligned(clip.SourceIn, sequence.FrameRate) ||
            !NativeGpuExportService.IsFrameAligned(clip.Duration, sequence.FrameRate) ||
            !double.IsFinite(clip.SourceIn) || !double.IsFinite(clip.Duration) || clip.Duration <= 0 ||
            clip.SourceIn < _sourceStart - 1e-7 ||
            clip.SourceIn + clip.Duration > _sourceEnd + 1e-7)
            return false;
        reference = Reference with
        {
            LeadingSeconds = Math.Max(0, clip.SourceIn - _sourceStart),
            OriginalMaskStart = clip.MaskLocalStart
        };
        return true;
    }
    internal ClipIntermediatePreview(FileStream source, string path,
        ClipIntermediateRender.Window window, RenderClip original, IntermediateDependencies? dependencies = null)
    {
        _source = source;
        _original = original;
        _settings = window.Sequence.Settings;
        _colour = window.Sequence.ColourSettings;
        _sourceStart = window.Sequence.Clips.Single().SourceIn;
        _sourceEnd = _sourceStart + window.Sequence.DurationSeconds;
        _staticIdentity = StaticIdentity(original);
        _exactIdentity = ExactIdentity(original);
        _dependencies = dependencies;
        _baked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        Reference = new(path,
            SequenceTimecode.SecondsAt(window.LeadingFrames, window.Sequence.FrameRate),
            original.MaskLocalStart, Guid.NewGuid().ToString("N"),
            _colour?.WorkingSpace ?? VideoColourSpace.Rec709);
    }

    public void Dispose()
    {
        _baked.Dispose();
        _source.Dispose();
        _dependencies?.Dispose();
    }
}
