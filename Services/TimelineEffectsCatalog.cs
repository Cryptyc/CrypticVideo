using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal enum TimelineEffectKind
{
    VideoStyle,
    ColourLook,
    VideoFadeIn,
    VideoFadeOut,
    AudioFadeIn,
    AudioFadeOut
}

/// <summary>
/// Curated operations backed by existing persisted clip effects. Ids are
/// stable drag payloads, never executable user data or FFmpeg expressions.
/// A clip supports one style plus one independently adjustable colour grade.
/// </summary>
internal sealed record TimelineEffectDefinition(
    string Id, string Name, string Category, string Description,
    TimelineEffectKind Kind, int Value = 0)
{
    public bool CanApply(TimelineClip clip) => Kind switch
    {
        TimelineEffectKind.VideoStyle or TimelineEffectKind.ColourLook =>
            !clip.IsAudio && clip.Title is null,
        TimelineEffectKind.VideoFadeIn or TimelineEffectKind.VideoFadeOut =>
            !clip.IsAudio,
        TimelineEffectKind.AudioFadeIn or TimelineEffectKind.AudioFadeOut =>
            clip.IsAudio,
        _ => false
    };

    /// <summary>Returns false on a no-op. Caller owns undo/history.</summary>
    public bool Apply(TimelineClip clip)
    {
        if (!CanApply(clip)) return false;
        switch (Kind)
        {
            case TimelineEffectKind.VideoStyle:
                var style = (ClipEffectPreset)Value;
                if (clip.EffectPreset == style) return false;
                clip.EffectPreset = style;
                return true;

            case TimelineEffectKind.ColourLook:
                var grade = ColorGrade.FromLook((ColorLook)Value);
                if (clip.Grade == grade) return false;
                clip.Grade = grade;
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

            new("transition.dissolve.in", "Dissolve In", "VIDEO TRANSITIONS",
                "0.75-second fade into a clip", TimelineEffectKind.VideoFadeIn),
            new("transition.dissolve.out", "Dissolve Out", "VIDEO TRANSITIONS",
                "0.75-second fade out of a clip", TimelineEffectKind.VideoFadeOut),
            new("transition.black.in", "Fade From Black", "VIDEO TRANSITIONS",
                "0.75-second fade from black", TimelineEffectKind.VideoFadeIn, 1),
            new("transition.black.out", "Fade To Black", "VIDEO TRANSITIONS",
                "0.75-second fade to black", TimelineEffectKind.VideoFadeOut, 1),

            new("audio.fade.in", "Audio Fade In", "AUDIO EFFECTS",
                "Fade audio up over 0.75 seconds", TimelineEffectKind.AudioFadeIn),
            new("audio.fade.out", "Audio Fade Out", "AUDIO EFFECTS",
                "Fade audio down over 0.75 seconds", TimelineEffectKind.AudioFadeOut)
        };

    public static TimelineEffectDefinition? Find(string? id) =>
        All.FirstOrDefault(item => string.Equals(item.Id, id,
            StringComparison.Ordinal));
}
