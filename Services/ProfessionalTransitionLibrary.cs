using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Built-in transition catalogue. Each entry maps to a whitelisted renderer
/// operation; user projects never supply raw FFmpeg filter text.
/// Existing enum values 0..2 retain their serialized meaning.
/// </summary>
internal sealed record ProfessionalTransitionDefinition(
    VideoTransitionKind Kind, string Name, string Category, string Description,
    bool SupportsSoftness = false, bool UsesMotion = false);

internal static class ProfessionalTransitionLibrary
{
    public static readonly IReadOnlyList<ProfessionalTransitionDefinition> All =
    new[]
    {
        new ProfessionalTransitionDefinition(VideoTransitionKind.None,
            "None", "Essentials", "No transition"),
        new ProfessionalTransitionDefinition(VideoTransitionKind.Dissolve,
            "Cross dissolve", "Essentials",
            "Fade the overlay to reveal the picture on lower tracks"),
        new ProfessionalTransitionDefinition(VideoTransitionKind.FadeThroughBlack,
            "Fade through black", "Essentials",
            "Fade the source picture to or from black"),
        new ProfessionalTransitionDefinition(VideoTransitionKind.WipeLeft,
            "Wipe → (left to right)", "Directional wipes",
            "Reveal progressively across the screen toward the right", true),
        new ProfessionalTransitionDefinition(VideoTransitionKind.WipeRight,
            "Wipe ← (right to left)", "Directional wipes",
            "Reveal progressively across the screen toward the left", true),
        new ProfessionalTransitionDefinition(VideoTransitionKind.WipeUp,
            "Wipe ↓ (top to bottom)", "Directional wipes",
            "Reveal downward across the picture", true),
        new ProfessionalTransitionDefinition(VideoTransitionKind.WipeDown,
            "Wipe ↑ (bottom to top)", "Directional wipes",
            "Reveal upward across the picture", true),
        new ProfessionalTransitionDefinition(VideoTransitionKind.WipeDiagonal,
            "Diagonal wipe ↘", "Directional wipes",
            "Reveal diagonally from the top-left corner", true),
        new ProfessionalTransitionDefinition(VideoTransitionKind.WipeDiagonalReverse,
            "Diagonal wipe ↖", "Directional wipes",
            "Reveal diagonally from the bottom-right corner", true),
        new ProfessionalTransitionDefinition(VideoTransitionKind.IrisOpen,
            "Circle iris (centre out)", "Shape reveals",
            "Expand a circular reveal from the centre", true),
        new ProfessionalTransitionDefinition(VideoTransitionKind.IrisClose,
            "Circle iris (edges in)", "Shape reveals",
            "Reveal from the outer edges into the centre", true),
        new ProfessionalTransitionDefinition(VideoTransitionKind.Clockwise,
            "Clock sweep ↻", "Shape reveals",
            "Sweep around the picture in a clockwise radial arc", true),
        new ProfessionalTransitionDefinition(VideoTransitionKind.SlideLeft,
            "Slide ←", "Motion",
            "Incoming picture travels from the right, outgoing picture exits left",
            UsesMotion: true),
        new ProfessionalTransitionDefinition(VideoTransitionKind.SlideRight,
            "Slide →", "Motion",
            "Incoming picture travels from the left, outgoing picture exits right",
            UsesMotion: true),
        new ProfessionalTransitionDefinition(VideoTransitionKind.SlideUp,
            "Slide ↑", "Motion",
            "Incoming picture travels from below, outgoing picture exits above",
            UsesMotion: true),
        new ProfessionalTransitionDefinition(VideoTransitionKind.SlideDown,
            "Slide ↓", "Motion",
            "Incoming picture travels from above, outgoing picture exits below",
            UsesMotion: true),
        new ProfessionalTransitionDefinition(VideoTransitionKind.ZoomIn,
            "Zoom reveal in", "Motion",
            "Scale the incoming image up to size and zoom the outgoing image out",
            UsesMotion: true),
        new ProfessionalTransitionDefinition(VideoTransitionKind.ZoomOut,
            "Zoom reveal out", "Motion",
            "Bring the incoming image down to size and shrink the outgoing image",
            UsesMotion: true),
        new ProfessionalTransitionDefinition(VideoTransitionKind.WhipLeft,
            "Whip pan ←", "Motion",
            "Fast directional travel with accelerated curve and responsive snap",
            UsesMotion: true),
        new ProfessionalTransitionDefinition(VideoTransitionKind.WhipRight,
            "Whip pan →", "Motion",
            "Fast directional travel with accelerated curve and responsive snap",
            UsesMotion: true)
    };

    public static bool IsWipe(VideoTransitionKind kind) =>
        kind >= VideoTransitionKind.WipeLeft &&
        kind <= VideoTransitionKind.Clockwise;

    public static bool IsSlide(VideoTransitionKind kind) =>
        kind is VideoTransitionKind.SlideLeft or VideoTransitionKind.SlideRight or
            VideoTransitionKind.SlideUp or VideoTransitionKind.SlideDown or
            VideoTransitionKind.WhipLeft or VideoTransitionKind.WhipRight;

    public static bool IsZoom(VideoTransitionKind kind) =>
        kind is VideoTransitionKind.ZoomIn or VideoTransitionKind.ZoomOut;

    public static bool IsProfessional(VideoTransitionKind kind) =>
        IsWipe(kind) || IsSlide(kind) || IsZoom(kind);

    public static bool AllowedOnAdjustmentLayer(VideoTransitionKind kind) =>
        kind is VideoTransitionKind.None or VideoTransitionKind.Dissolve or
            VideoTransitionKind.FadeThroughBlack;

    public static string Label(VideoTransitionKind kind) =>
        All.FirstOrDefault(d => d.Kind == kind)?.Name ?? "Unknown transition";

    /// <summary>A split creates new interior cut edges. Do not repeat the
    /// original entrance/exit animation on the new seam. Only the former
    /// outer edges retain their authored motion transition.</summary>
    public static void PreserveOuterEdgesAfterSplit(
        TimelineClip left, TimelineClip right)
    {
        if (!IsProfessional(left.VideoTransition)) return;
        left.VideoFadeOut = 0;
        right.VideoFadeIn = 0;
    }

    public static void Apply(TimelineClip clip, VideoTransitionKind kind,
        double seconds, bool incoming, bool outgoing,
        KeyframeEasing easing, double softness)
    {
        if (clip.IsAudio || (clip.IsAdjustmentLayer &&
            !AllowedOnAdjustmentLayer(kind)) || !Enum.IsDefined(kind) ||
            !Enum.IsDefined(easing) || easing==KeyframeEasing.Bezier || !double.IsFinite(seconds) ||
            !double.IsFinite(softness) || softness < 0 || softness > .25)
            throw new ArgumentException(
                "Select an ordinary video or title clip for directional and motion transitions.");
        if (seconds < 0 || seconds > clip.Duration)
            throw new ArgumentOutOfRangeException(nameof(seconds));
        clip.VideoTransition = kind;
        clip.VideoTransitionSoftness = softness;
        clip.VideoTransitionEasing = easing;
        if (kind == VideoTransitionKind.None)
        {
            clip.VideoFadeIn = 0;
            clip.VideoFadeOut = 0;
        }
        else
        {
            // Applying only one edge must not silently shorten the
            // opposite edge. Both edges share the available clip duration.
            if (incoming && outgoing)
            {
                clip.VideoFadeIn = Math.Min(seconds, clip.Duration / 2);
                clip.VideoFadeOut = Math.Min(seconds, clip.Duration - clip.VideoFadeIn);
            }
            else if (incoming)
                clip.VideoFadeIn = Math.Min(seconds,
                    Math.Max(0, clip.Duration - clip.VideoFadeOut));
            else if (outgoing)
                clip.VideoFadeOut = Math.Min(seconds,
                    Math.Max(0, clip.Duration - clip.VideoFadeIn));
            clip.ClampTransitionsToDuration(clip.Duration);
        }
    }
}
