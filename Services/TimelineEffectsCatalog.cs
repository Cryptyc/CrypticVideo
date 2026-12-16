using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal enum TimelineEffectKind
{
    VideoStyle,
    ColourLook,
    VideoAdjustment,
    VideoStabilization,
    VideoKey,
    VideoRoto,
    AudioStack,
    VideoFadeIn,
    VideoFadeOut,
    AudioFadeIn,
    AudioFadeOut
}

/// <summary>
/// Curated operations backed by persisted per-clip effects. The new video
/// and audio filters append ordered instances, including duplicates. Special
/// reset and transition commands continue to modify existing clip properties.
/// IDs are stable, whitelisted drag payloads, never FFmpeg expressions.
/// </summary>
internal sealed record TimelineEffectDefinition(
    string Id, string Name, string Category, string Description,
    TimelineEffectKind Kind, int Value = 0)
{
    public bool CreatesStackInstance =>
        Kind == TimelineEffectKind.VideoAdjustment ||
        Kind == TimelineEffectKind.AudioStack ||
        (Kind == TimelineEffectKind.VideoStyle &&
         Value != (int)ClipEffectPreset.None) ||
        (Kind == TimelineEffectKind.ColourLook &&
         Value != (int)ColorLook.Neutral);

    public bool CanApply(TimelineClip clip)
    {
        if (CreatesStackInstance &&
            clip.EffectStack.Count >= StackEffectRules.MaxPerClip)
            return false;
        return Kind switch
        {
            TimelineEffectKind.VideoStyle or TimelineEffectKind.ColourLook =>
                !clip.IsAudio && clip.Title is null,
            TimelineEffectKind.VideoAdjustment =>
                !clip.IsAudio && (clip.Title is null ||
                    (StackEffectKind)Value == StackEffectKind.DropShadow) &&
                (!clip.IsAdjustmentLayer || (StackEffectKind)Value != StackEffectKind.DropShadow),
            TimelineEffectKind.VideoRoto =>
                !clip.IsAudio && clip.Masks.Count < ClipMask.MaxPerClip,
            TimelineEffectKind.VideoKey =>
                !clip.IsAudio && clip.Title is null &&
                clip.SourceSequenceId is null && !string.IsNullOrEmpty(clip.MediaId),
            TimelineEffectKind.VideoStabilization =>
                !clip.IsAudio && clip.Title is null &&
                clip.SourceSequenceId is null &&
                !string.IsNullOrEmpty(clip.MediaId),
            TimelineEffectKind.AudioStack or TimelineEffectKind.AudioFadeIn or
                TimelineEffectKind.AudioFadeOut => clip.IsAudio,
            TimelineEffectKind.VideoFadeIn or TimelineEffectKind.VideoFadeOut =>
                !clip.IsAudio,
            _ => false
        };
    }

    /// <summary>Returns false on a no-op. Caller owns undo/history.</summary>
    public bool Apply(TimelineClip clip)
    {
        if (!CanApply(clip)) return false;
        switch (Kind)
        {
            case TimelineEffectKind.VideoStyle:
                var style = (ClipEffectPreset)Value;
                if (style == ClipEffectPreset.None)
                {
                    var changed = clip.EffectPreset != ClipEffectPreset.None;
                    clip.EffectPreset = ClipEffectPreset.None;
                    changed |= clip.EffectStack.RemoveAll(effect => effect.Kind is
                        StackEffectKind.Grayscale or StackEffectKind.Sepia or
                        StackEffectKind.Blur or StackEffectKind.Sharpen) > 0;
                    return changed;
                }
                var styleKind = style switch
                {
                    ClipEffectPreset.Grayscale => StackEffectKind.Grayscale,
                    ClipEffectPreset.Sepia => StackEffectKind.Sepia,
                    ClipEffectPreset.Blur => StackEffectKind.Blur,
                    ClipEffectPreset.Sharpen => StackEffectKind.Sharpen,
                    _ => throw new ArgumentOutOfRangeException(nameof(Value))
                };
                clip.EffectStack.Add(StackEffectRules.Create(styleKind));
                return true;

            case TimelineEffectKind.ColourLook:
                var look = (ColorLook)Value;
                if (look == ColorLook.Neutral)
                {
                    var changed = clip.Grade != new ColorGrade();
                    clip.Grade = new ColorGrade();
                    changed |= clip.EffectStack.RemoveAll(effect =>
                        effect.Kind == StackEffectKind.ColourLook) > 0;
                    return changed;
                }
                clip.EffectStack.Add(StackEffectRules.Create(
                    StackEffectKind.ColourLook, ColorGrade.FromLook(look)));
                return true;

            case TimelineEffectKind.VideoRoto:
                clip.Masks.Add(ClipMask.CreatePolygon(
                    $"Roto {clip.Masks.Count + 1}"));
                return true;

            case TimelineEffectKind.VideoKey:
                var keyMode = (VideoKeyMode)Value;
                if (clip.VideoKey.Mode == keyMode) return false;
                clip.VideoKey = clip.VideoKey with { Mode = keyMode };
                return true;

            case TimelineEffectKind.VideoStabilization:
                if (clip.Stabilization.Enabled) return false;
                clip.Stabilization = clip.Stabilization with { Enabled = true };
                return true;

            case TimelineEffectKind.VideoAdjustment:
            case TimelineEffectKind.AudioStack:
                clip.EffectStack.Add(StackEffectRules.Create(
                    (StackEffectKind)Value));
                return true;

            case TimelineEffectKind.VideoFadeIn:
            case TimelineEffectKind.VideoFadeOut:
                var videoDuration = Math.Min(0.75, clip.Duration / 2);
                if (Kind == TimelineEffectKind.VideoFadeOut)
                    videoDuration = Math.Min(videoDuration,
                        Math.Max(0, clip.Duration - clip.VideoFadeIn));
                if (videoDuration <= 0) return false;
                var videoKind = Value == 1
                    ? VideoTransitionKind.FadeThroughBlack : VideoTransitionKind.Dissolve;
                if (Kind == TimelineEffectKind.VideoFadeIn)
                {
                    if (clip.VideoFadeIn == videoDuration &&
                        clip.VideoTransition == videoKind) return false;
                    clip.VideoFadeIn = videoDuration;
                }
                else
                {
                    if (clip.VideoFadeOut == videoDuration &&
                        clip.VideoTransition == videoKind) return false;
                    clip.VideoFadeOut = videoDuration;
                }
                clip.VideoTransition = videoKind;
                clip.ClampTransitionsToDuration(clip.Duration);
                return true;

            case TimelineEffectKind.AudioFadeIn:
            case TimelineEffectKind.AudioFadeOut:
                var audioDuration = Math.Min(0.75, clip.Duration / 2);
                if (Kind == TimelineEffectKind.AudioFadeOut)
                    audioDuration = Math.Min(audioDuration,
                        Math.Max(0, clip.Duration - clip.AudioFadeIn));
                if (audioDuration <= 0) return false;
                if (Kind == TimelineEffectKind.AudioFadeIn)
                {
                    if (clip.AudioFadeIn == audioDuration &&
                        clip.AudioTransition == AudioTransitionKind.Fade) return false;
                    clip.AudioFadeIn = audioDuration;
                }
                else
                {
                    if (clip.AudioFadeOut == audioDuration &&
                        clip.AudioTransition == AudioTransitionKind.Fade) return false;
                    clip.AudioFadeOut = audioDuration;
                }
                clip.AudioTransition = AudioTransitionKind.Fade;
                clip.ClampTransitionsToDuration(clip.Duration);
                return true;

            default:
                return false;
        }
    }
}

internal static class TimelineEffectsCatalog
{
    public static readonly IReadOnlyList<TimelineEffectDefinition> All =
        new TimelineEffectDefinition[]
        {
            new("style.grayscale", "Black & White", "VIDEO EFFECTS",
                "Remove colour (grayscale)", TimelineEffectKind.VideoStyle,
                (int)ClipEffectPreset.Grayscale),
            new("style.sepia", "Sepia", "VIDEO EFFECTS",
                "Warm vintage monochrome", TimelineEffectKind.VideoStyle,
                (int)ClipEffectPreset.Sepia),
            new("style.blur", "Blur", "VIDEO EFFECTS",
                "Soften the picture", TimelineEffectKind.VideoStyle,
                (int)ClipEffectPreset.Blur),
            new("style.sharpen", "Sharpen", "VIDEO EFFECTS",
                "Enhance image detail", TimelineEffectKind.VideoStyle,
                (int)ClipEffectPreset.Sharpen),
            new("style.none", "Clear Style", "VIDEO EFFECTS",
                "Remove an existing style effect", TimelineEffectKind.VideoStyle,
                (int)ClipEffectPreset.None),

            new("look.cinematic", "Cinematic", "COLOUR LOOKS",
                "Contrasty cool film treatment", TimelineEffectKind.ColourLook,
                (int)ColorLook.Cinematic),
            new("look.warm", "Warm", "COLOUR LOOKS",
                "Warm skin tones and golden highlights", TimelineEffectKind.ColourLook,
                (int)ColorLook.Warm),
            new("look.cool", "Cool", "COLOUR LOOKS",
                "Cool blue colour grade", TimelineEffectKind.ColourLook,
                (int)ColorLook.Cool),
            new("look.vintage", "Vintage", "COLOUR LOOKS",
                "Muted, warm and softer contrast", TimelineEffectKind.ColourLook,
                (int)ColorLook.Vintage),
            new("look.punchy", "Punchy", "COLOUR LOOKS",
                "Strong contrast and vibrant colour", TimelineEffectKind.ColourLook,
                (int)ColorLook.Punchy),
            new("look.neutral", "Reset Grade", "COLOUR LOOKS",
                "Clear colour adjustments", TimelineEffectKind.ColourLook,
                (int)ColorLook.Neutral),

            new("roto.polygon", "Rotoscope Polygon", "KEYING & ROTOSCOPING",
                "Keyframed editable polygon matte with feather, inversion and motion tracking.",
                TimelineEffectKind.VideoRoto),
            new("key.chroma", "Chroma Key / Green Screen", "KEYING & ROTOSCOPING",
                "Remove a sampled green/blue screen, with despill and matte refinement.",
                TimelineEffectKind.VideoKey, (int)VideoKeyMode.Chroma),
            new("key.luma", "Luma Key", "KEYING & ROTOSCOPING",
                "Key transparency by luminance, threshold, tolerance and softness.",
                TimelineEffectKind.VideoKey, (int)VideoKeyMode.Luma),
            new("stabilize.video", "Video Stabilisation", "VIDEO ADJUSTMENTS",
                "Smooth camera shake with adjustable path smoothing and cropping. " +
                "Analyse in Clip Properties before export.",
                TimelineEffectKind.VideoStabilization),
            new("adjust.exposure", "Exposure", "VIDEO ADJUSTMENTS",
                "Change exposure in stops", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.Exposure),
            new("adjust.contrast", "Contrast", "VIDEO ADJUSTMENTS",
                "Boost or soften contrast", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.Contrast),
            new("adjust.saturation", "Saturation", "VIDEO ADJUSTMENTS",
                "Control colour saturation", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.Saturation),
            new("adjust.gamma", "Gamma", "VIDEO ADJUSTMENTS",
                "Adjust midtones", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.Gamma),
            new("adjust.vibrance", "Vibrance", "VIDEO ADJUSTMENTS",
                "Adjust selective colour intensity", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.Vibrance),

            new("video.directional-motion-blur", "Directional Motion Blur", "BLUR & FOCUS",
                "Simulate directional motion with adjustable angle and spatial blur length.", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.DirectionalMotionBlur),
            new("video.glow", "Soft Glow / Bloom", "LIGHT & LENS",
                "Screen a softened image over the original for luminous bloom.", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.Glow),
            new("video.film-grain", "Film Grain (Static)", "TEXTURE & DETAIL",
                "Fixed-seed spatial grain, stable when scrubbing.", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.FilmGrain),
            new("video.chromatic-aberration", "Chromatic Aberration", "LIGHT & LENS",
                "Separate red and blue channels horizontally.", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.ChromaticAberration),
            new("video.radial-blur", "Radial Zoom Blur", "BLUR & FOCUS",
                "Sample toward the image centre to simulate zoom motion.", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.RadialBlur),
            new("video.vignette", "Vignette", "LIGHT & LENS",
                "Darken the edges toward the corners.", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.Vignette),
            new("video.lens-distortion", "Lens Distortion", "LIGHT & LENS",
                "Apply barrel or pincushion distortion around the centre.", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.LensDistortion),
            new("video.noise-reduction", "Spatial Noise Reduction", "TEXTURE & DETAIL",
                "Median filtering reduces isolated pixel noise without temporal history.", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.NoiseReduction),
            new("video.pixelation", "Mosaic / Pixelation", "STYLISE & DISTORT",
                "Average neighbouring pixels into square blocks.", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.Pixelation),
            new("video.edge-detection", "Edge Detection", "STYLISE & DISTORT",
                "Extract colour-channel edges using a Sobel operator.", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.EdgeDetection),
            new("video.displacement", "Wave Displacement", "STYLISE & DISTORT",
                "Displace the image horizontally in a sinusoidal wave.", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.Displacement),
            new("video.tilt-shift", "Tilt-Shift", "BLUR & FOCUS",
                "Keep the middle horizontal band sharp and blur toward the edges.", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.TiltShift),
            new("video.halation", "Red Halation", "LIGHT & LENS",
                "Diffuse the red channel for a warm, film-inspired halo.", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.Halation),
            new("video.adaptive-sharpen", "Contrast-Adaptive Sharpen", "TEXTURE & DETAIL",
                "Sharpen edges adaptively rather than using a fixed unsharp mask.", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.AdaptiveSharpen),

            new("video.lens-flare", "Lens Flare", "LIGHT & LENS",
                "Add a controllable warm optical flare and ghost highlights.", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.LensFlare),
            new("video.drop-shadow", "Drop Shadow", "LIGHT & LENS",
                "Cast a soft black shadow from existing transparent pixels (before clip transforms).", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.DropShadow),
            new("video.animated-film-grain", "Film Grain (Animated)", "TEXTURE & DETAIL",
                "Deterministic time-varying grain, using clip-local time rather than decoder state.", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.AnimatedFilmGrain),
            new("video.motion-trails", "Motion Trails", "BLUR & FOCUS",
                "Blend the current image with four recent frames; bounded seek pre-roll.", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.MotionTrails),
            new("video.temporal-shutter-blur", "Temporal Shutter Blur", "BLUR & FOCUS",
                "Average three adjacent frames for a simulated long shutter (not optical flow).", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.TemporalShutterBlur),
            new("video.optical-flow-motion-blur", "Optical Flow Motion Blur", "BLUR & FOCUS",
                "Trailing shutter over up to two frames; native GPU or SDR motion-compensated software, with temporal fallback for HDR/unsupported sources.", TimelineEffectKind.VideoAdjustment,
                (int)StackEffectKind.OpticalFlowMotionBlur),

            new("transition.dissolve.in", "Dissolve In", "VIDEO TRANSITIONS",
                "0.75-second fade into a clip", TimelineEffectKind.VideoFadeIn),
            new("transition.dissolve.out", "Dissolve Out", "VIDEO TRANSITIONS",
                "0.75-second fade out of a clip", TimelineEffectKind.VideoFadeOut),
            new("transition.black.in", "Fade From Black", "VIDEO TRANSITIONS",
                "0.75-second fade from black", TimelineEffectKind.VideoFadeIn, 1),
            new("transition.black.out", "Fade To Black", "VIDEO TRANSITIONS",
                "0.75-second fade to black", TimelineEffectKind.VideoFadeOut, 1),

            new("audio.gain", "Gain", "AUDIO FILTERS",
                "Add or reduce audio level", TimelineEffectKind.AudioStack,
                (int)StackEffectKind.AudioGain),
            new("audio.bass", "Bass", "AUDIO FILTERS",
                "Boost or cut low frequencies", TimelineEffectKind.AudioStack,
                (int)StackEffectKind.AudioBass),
            new("audio.treble", "Treble", "AUDIO FILTERS",
                "Boost or cut high frequencies", TimelineEffectKind.AudioStack,
                (int)StackEffectKind.AudioTreble),
            new("audio.highpass", "High-pass", "AUDIO FILTERS",
                "Remove low-frequency rumble", TimelineEffectKind.AudioStack,
                (int)StackEffectKind.AudioHighPass),
            new("audio.lowpass", "Low-pass", "AUDIO FILTERS",
                "Remove high-frequency noise", TimelineEffectKind.AudioStack,
                (int)StackEffectKind.AudioLowPass),

            new("audio.fade.in", "Audio Fade In", "AUDIO EFFECTS",
                "Fade audio up over 0.75 seconds", TimelineEffectKind.AudioFadeIn),
            new("audio.fade.out", "Audio Fade Out", "AUDIO EFFECTS",
                "Fade audio down over 0.75 seconds", TimelineEffectKind.AudioFadeOut)
        };

    public static TimelineEffectDefinition? Find(string? id) =>
        All.FirstOrDefault(item => string.Equals(item.Id, id,
            StringComparison.Ordinal));
}
