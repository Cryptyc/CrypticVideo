using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// The professional transitions share the existing overlay compositor.
/// Wipes alter the incoming/outgoing clip alpha (preserving existing masks
/// and transparency); slides and zooms animate the clip's motion relative
/// to the underlying picture. No external shaders, downloaded assets,
/// arbitrary FFmpeg scripts, or additional input streams are required.
///
/// Clock expressions use clip-local time and the accumulated original
/// clip offset. Repeated preview slicing cannot reset an active transition.
/// </summary>
internal static class ProfessionalTransitionFilterBuilder
{
    private static string N(double value) => ClipEffectFilterBuilder.Number(value);

    private static string Clamp(string value) =>
        $"max(0\\,min(1\\,({value})))";

    private static string Ease(string value, KeyframeEasing easing) =>
        easing switch
        {
            KeyframeEasing.EaseIn => $"({value})*({value})",
            KeyframeEasing.EaseOut =>
                $"1-(1-({value}))*(1-({value}))",
            KeyframeEasing.EaseInOut =>
                $"({value})*({value})*(3-2*({value}))",
            KeyframeEasing.Hold =>
                $"if(gte({value}\\,1)\\,1\\,0)",
            _ => value
        };

    /// <summary>Incoming progress is 0→1; outgoing progress is 0→1.
    /// Absence of the corresponding handle gives a fully visible clip.</summary>
    private static string Progress(RenderClip clip, bool incoming, string localClock)
    {
        var length = incoming ? clip.VideoFadeIn : clip.VideoFadeOut;
        if (length <= 1e-6)
            return incoming ? "1" : "0";
        var originalLength = clip.TransitionFullDuration > 0
            ? clip.TransitionFullDuration : clip.Duration;
        var start = incoming ? 0 : originalLength - length;
        var amount = Clamp(
            $"({localClock}+{N(clip.MaskLocalStart)}-{N(start)})/{N(length)}");
        return Ease(amount, clip.VideoTransitionEasing);
    }

    private static string Reveal(string coordinate, string progress,
        double feather)
    {
        // Use a one-pixel fallback for a sharp wipe. Explicit endpoint
        // guards ensure zero/complete coverage at progress 0/1, including
        // at the image edges. Feather is a fraction of image dimensions.
        var span = N(Math.Max(.0001, feather));
        var gradient = Clamp($"(({progress})-({coordinate})+{N(Math.Max(.0001, feather) / 2)})/{span}");
        return $"if(lte({progress}\\,0)\\,0\\,if(gte({progress}\\,1)\\,1\\,{gradient}))";
    }

    /// <summary>Wipe shape in normalised coordinates <paramref name="u"/>/<paramref name="v"/>
    /// (0-1 across the visible picture).</summary>
    private static string Coordinate(VideoTransitionKind kind, string u, string v) => kind switch
    {
        VideoTransitionKind.WipeLeft => u,
        VideoTransitionKind.WipeRight => $"(1-{u})",
        VideoTransitionKind.WipeUp => v,
        VideoTransitionKind.WipeDown => $"(1-{v})",
        VideoTransitionKind.WipeDiagonal => $"(({u}+{v})/2)",
        VideoTransitionKind.WipeDiagonalReverse =>
            $"(1-({u}+{v})/2)",
        VideoTransitionKind.IrisOpen =>
            $"(sqrt(pow({u}-.5\\,2)+pow({v}-.5\\,2))*1.41421356237)",
        VideoTransitionKind.IrisClose =>
            $"(1-sqrt(pow({u}-.5\\,2)+pow({v}-.5\\,2))*1.41421356237)",
        VideoTransitionKind.Clockwise =>
            $"(mod(atan2({v}-.5\\,{u}-.5)+6.28318530718\\,6.28318530718)/6.28318530718)",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    /// <summary>
    /// Normalise one geq axis over the part of the clip inside the canvas.
    /// A clip wholly inside the canvas gives plain X/W (or Y/H). A Fill or
    /// zoomed clip that overflows the canvas wipes across what is visible,
    /// instead of spending most of the transition on cropped-off picture.
    /// </summary>
    private static string VisibleAxis(string pixel, string size, int canvas, double offset)
    {
        var left = $"(({canvas}-{size})/2+{N(offset)})";
        var first = $"max(0\\,-{left})";
        var last = $"min({size}\\,{canvas}-{left})";
        return $"(({pixel}-{first})/max(1\\,{last}-{first}))";
    }

    /// <summary>Clip position (canvas pixels) at the middle of a transition.
    /// Constant per transition: per-pixel keyframe curves would make geq far slower.</summary>
    private static (double X, double Y) PositionAt(RenderClip clip, double originalTime,
        double positionScale)
    {
        var local = originalTime - clip.MaskLocalStart;
        return (ClipKeyframeMath.Evaluate(clip.Effects, clip.Keyframes,
                    ClipKeyframeProperty.PositionX, local) * positionScale,
                ClipKeyframeMath.Evaluate(clip.Effects, clip.Keyframes,
                    ClipKeyframeProperty.PositionY, local) * positionScale);
    }

    /// <summary>Additional clip-local filters applied after ordinary
    /// effects/transforms and before overlay PTS offset. Separate YUV/HDR
    /// and GBR/SDR paths preserve 10-bit working colour where possible.</summary>
    public static string VideoAlpha(RenderClip clip, bool hdr,
        int canvasWidth = 0, int canvasHeight = 0, double positionScale = 1)
    {
        if (!ProfessionalTransitionLibrary.IsWipe(clip.VideoTransition))
            return "";

        if (clip.VideoFadeIn <= 1e-6 && clip.VideoFadeOut <= 1e-6)
            return "";

        var incoming = Progress(clip, true, "T");
        var outgoing = Progress(clip, false, "T");
        var originalLength = clip.TransitionFullDuration > 0
            ? clip.TransitionFullDuration : clip.Duration;
        string CoordinateAt(double originalTime)
        {
            if (canvasWidth <= 0 || canvasHeight <= 0)
                return Coordinate(clip.VideoTransition, "X/W", "Y/H");
            var (x, y) = PositionAt(clip, originalTime, positionScale);
            return Coordinate(clip.VideoTransition,
                VisibleAxis("X", "W", canvasWidth, x),
                VisibleAxis("Y", "H", canvasHeight, y));
        }
        var mask = $"({Reveal(CoordinateAt(clip.VideoFadeIn / 2), incoming, clip.VideoTransitionSoftness)})*" +
                   $"({Reveal(CoordinateAt(originalLength - clip.VideoFadeOut / 2), $"(1-({outgoing}))", clip.VideoTransitionSoftness)})";

        // Existing clip masks and keys multiply with the transition alpha,
        // never replace it. YUV planar geq retains 10-bit PQ/HLG precision
        // instead of passing all footage through an 8-bit RGBA conversion.
        return hdr
            ? ",format=yuva444p10le,geq=" +
              "lum='lum(X,Y)':cb='cb(X,Y)':cr='cr(X,Y)':" +
              $"a='alpha(X,Y)*({mask})',format=yuva444p10le"
            : ",format=gbrap,geq=" +
              "r='r(X,Y)':g='g(X,Y)':b='b(X,Y)':" +
              $"a='alpha(X,Y)*({mask})',format=rgba";
    }

    /// <summary>Zoom transitions operate on the clip, not on a regenerated
    /// composite. The scale filter evaluates the clip-relative frame clock
    /// and preserves the current rotation/transform and existing masks.</summary>
    public static string Zoom(RenderClip clip)
    {
        if (!ProfessionalTransitionLibrary.IsZoom(clip.VideoTransition) ||
            clip.VideoFadeIn <= 1e-6 && clip.VideoFadeOut <= 1e-6)
            return "";

        var incoming = Progress(clip, true, "t");
        var outgoing = Progress(clip, false, "t");
        var amount = clip.VideoTransition == VideoTransitionKind.ZoomIn
            ? $"((0.82+0.18*({incoming}))*(1+0.18*({outgoing})))"
            : $"((1.22-0.22*({incoming}))*(1-0.20*({outgoing})))";
        return $",scale=w='trunc(iw*({amount})/2)*2':" +
            $"h='trunc(ih*({amount})/2)*2':eval=frame";
    }

    /// <summary>Motion is evaluated in sequence time by FFmpeg overlay.
    /// Slide clips move completely outside the canvas at the endpoints,
    /// exposing the already composited lower tracks rather than fading
    /// to black. Whip pan uses a stronger accelerating displacement curve.</summary>
    public static (string X, string Y) MotionOffset(RenderClip clip)
    {
        if (!ProfessionalTransitionLibrary.IsSlide(clip.VideoTransition))
            return ("0", "0");

        var clock = $"(t-{N(clip.Start)})";
        var incoming = Progress(clip, true, clock);
        var outgoing = Progress(clip, false, clock);
        var whip = clip.VideoTransition is VideoTransitionKind.WhipLeft or
            VideoTransitionKind.WhipRight;

        var enter = whip ? $"pow(1-({incoming})\\,3)" :
            $"(1-({incoming}))";
        var exit = whip ? $"pow(({outgoing})\\,3)" : outgoing;
        var offset = $"(({enter})-({exit}))";
        return clip.VideoTransition switch
        {
            VideoTransitionKind.SlideLeft or VideoTransitionKind.WhipLeft =>
                ($"(W)*({offset})", "0"),
            VideoTransitionKind.SlideRight or VideoTransitionKind.WhipRight =>
                ($"-(W)*({offset})", "0"),
            VideoTransitionKind.SlideUp =>
                ("0", $"(H)*({offset})"),
            VideoTransitionKind.SlideDown =>
                ("0", $"-(H)*({offset})"),
            _ => ("0", "0")
        };
    }
}
