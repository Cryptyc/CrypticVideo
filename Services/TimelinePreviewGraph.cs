using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Slice a potentially long sequence into bounded playback windows. Each
/// input is seeked directly to the required source time, so playback at a
/// two-hour timeline position never decodes the preceding two hours.
/// </summary>
internal static class TimelinePreviewGraph
{
    public const double WindowSeconds = 60;
    public const int PreviewWidth = FfmpegMediaService.PreviewWidth;
    public const int PreviewHeight = FfmpegMediaService.PreviewHeight;

    public static RenderSequence Slice(RenderSequence sequence, double position,
        double windowSeconds = WindowSeconds)
    {
        var frame = 1.0 / sequence.FramesPerSecond;
        if (!double.IsFinite(position) || position < 0 ||
            !double.IsFinite(windowSeconds) || windowSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(position));

        var start = Math.Max(0, Math.Round(position * sequence.FramesPerSecond) /
            sequence.FramesPerSecond);
        var duration = Math.Min(windowSeconds, sequence.DurationSeconds - start);
        if (duration < frame * .25)
            throw new InvalidOperationException("Playback is already at the end of the timeline.");

        var end = start + duration;
        var clips = new List<RenderClip>();
        foreach (var original in sequence.Clips)
        {
            var sourceEnd = original.Start + original.Duration;
            var begin = Math.Max(start, original.Start);
            var stop = Math.Min(end, sourceEnd);
            if (stop - begin <= frame * .01) continue;

            var skipped = begin - original.Start;
            var length = stop - begin;
            var frames = SliceFrames(original, skipped, length);
            var videoFade = FadeWindow(original.VideoTransition != VideoTransitionKind.None,
                original.Duration, original.VideoFadeIn, original.VideoFadeOut,
                skipped, length);
            var audioFade = FadeWindow(original.AudioTransition != AudioTransitionKind.None,
                original.Duration, original.AudioFadeIn, original.AudioFadeOut,
                skipped, length);
            // A linked A1/A2 clip suppresses embedded video audio for the
            // entire original sequence. Otherwise a window that excludes
            // the linked audio could unexpectedly play the video's copy.
            var audioFromVideo = original.HasAudio &&
                (original.IsAudio || string.IsNullOrEmpty(original.LinkGroupId) ||
                 !sequence.Clips.Any(c => c.IsAudio &&
                    c.LinkGroupId == original.LinkGroupId));
            clips.Add(original with
            {
                Start = begin - start,
                SourceIn = original.SourceIn + skipped,
                Duration = length,
                HasAudio = audioFromVideo,
                Keyframes = frames,
                VideoFadeIn = videoFade.In,
                VideoFadeOut = videoFade.Out,
                VideoFadeLead = videoFade.Lead,
                VideoFadeOutAt = videoFade.OutAt,
                AudioFadeIn = audioFade.In,
                AudioFadeOut = audioFade.Out,
                AudioFadeLead = audioFade.Lead,
                AudioFadeOutAt = audioFade.OutAt
            });
        }

        return new RenderSequence(clips, duration, sequence.FramesPerSecond);
    }

    private static (double In, double Out, double Lead, double? OutAt)
        FadeWindow(bool enabled, double fullLength, double fadeIn,
            double fadeOut, double skip, double duration)
    {
        if (!enabled) return (0, 0, 0, null);
        fadeIn = Math.Max(0, fadeIn);
        fadeOut = Math.Max(0, fadeOut);
        var fadeOutStart = fullLength - fadeOut;
        var end = skip + duration;

        // Clone at most the first 3 seconds of a cropped fade; after the
        // clone padding is trimmed, its visible starting transparency is
        // identical to that at the original source timeline position.
        var activeIn = fadeIn > 0 && skip < fadeIn;
        var activeOut = fadeOut > 0 && end > fadeOutStart;
        var lead = activeIn ? skip :
            activeOut && skip > fadeOutStart ? skip - fadeOutStart : 0;
        var incoming = activeIn ? fadeIn : 0;
        var outgoing = activeOut ? fadeOut : 0;
        var outAt = activeOut
            ? Math.Max(0, fadeOutStart - skip + lead) : (double?)null;
        return (incoming, outgoing, lead, outAt);
    }

    private static ClipKeyframe[] SliceFrames(RenderClip clip, double skipped, double length)
    {
        var result = new List<ClipKeyframe>();
        foreach (var property in Enum.GetValues<ClipKeyframeProperty>())
        {
            var points = clip.Keyframes
                .Where(key => key.Property == property)
                .OrderBy(key => key.Time).ToArray();
            if (points.Length == 0) continue;
            result.Add(new ClipKeyframe(property, 0,
                ValueAt(ClipEffectFilterBuilder.BaseValue(clip.Effects, property),
                    points, skipped)));
            foreach (var point in points)
            {
                if (point.Time > skipped + 1e-6 &&
                    point.Time < skipped + length - 1e-6)
                    result.Add(point with { Time = point.Time - skipped });
            }
            result.Add(new ClipKeyframe(property, length,
                ValueAt(ClipEffectFilterBuilder.BaseValue(clip.Effects, property),
                    points, skipped + length)));
        }
        return result.ToArray();
    }

    private static double ValueAt(double original, ClipKeyframe[] points, double time)
    {
        if (points.Length == 0) return original;
        if (time <= points[0].Time) return points[0].Value;
        for (var i = 1; i < points.Length; i++)
        {
            if (time > points[i].Time) continue;
            var span = points[i].Time - points[i - 1].Time;
            var fraction = span < 1e-8 ? 1 :
                Math.Clamp((time - points[i - 1].Time) / span, 0, 1);
            return points[i - 1].Value +
                (points[i].Value - points[i - 1].Value) * fraction;
        }
        return points[^1].Value;
    }

    public static string VideoFilter(RenderSequence slice, bool hardwareDecoding = false)
    {
        var settings = new ExportSettings("preview.mp4", "mpeg4",
            PreviewWidth, PreviewHeight, 1000);
        // The final conversion belongs to the video graph, rather than the
        // output flags, so the rawvideo pipe receives tightly packed BGRA.
        return TimelineRenderService.BuildFilterGraph(slice, settings,
            includeAudio: false, hardwareVideo: hardwareDecoding)
            .Replace("format=yuv420p[vout]", "format=bgra[vout]",
                StringComparison.Ordinal);
    }

    public static string AudioFilter(RenderSequence slice)
    {
        var settings = new ExportSettings("preview.mp4", "mpeg4",
            PreviewWidth, PreviewHeight, 1000);
        // Always yield an audio clock, including black gaps, audio-only
        // projects and windows containing no audible clips.
        return TimelineRenderService.BuildFilterGraph(slice, settings,
            includeVideo: false, padAudio: true);
    }
}
