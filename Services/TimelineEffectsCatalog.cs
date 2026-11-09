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
            TimelineEffectKind.VideoStyle or TimelineEffectKind.ColourLook or
                TimelineEffectKind.VideoAdjustment =>
                !clip.IsAudio && clip.Title is null,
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
