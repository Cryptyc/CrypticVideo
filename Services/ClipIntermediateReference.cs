using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Session-only video substitution. The editable snapshot and audio
/// retain the original source. Slicing advances MaskLocalStart by exactly
/// the same timeline offset, including still-image clips.</summary>
internal sealed record ClipIntermediateReference(string Path, double LeadingSeconds,
    double OriginalMaskStart, string Generation)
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
            ColourInfo = new MediaColourInfo(Detected: SourceColourOverride.Rec709,
                FullRange: true, Rgb: true),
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
    internal ClipIntermediatePreview(FileStream source, string path,
        ClipIntermediateRender.Window window, RenderClip original)
    {
        _source = source;
        _baked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        Reference = new(path,
            SequenceTimecode.SecondsAt(window.LeadingFrames, window.Sequence.FrameRate),
            original.MaskLocalStart, Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        _baked.Dispose();
        _source.Dispose();
    }
}
