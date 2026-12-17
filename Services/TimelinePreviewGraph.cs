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

    /// <summary>
    /// Restrict each FFmpeg subprocess to the media inputs its output stream
    /// actually consumes. Previously the video worker opened every A1/A2
    /// input, and the audio worker opened muted, video-only and already
    /// linked/suppressed inputs. Removing them before building the graph
    /// preserves the graph's local 0-based input numbering.
    /// </summary>
    public static RenderSequence ForVideo(RenderSequence sequence)
    {
        sequence = TemporalVideoHistory.PrepareClock(sequence);
        // Slice retains the immutable pre-slice source only for timelines
        // with finite-history filters. Expand video inputs, but keep the
        // requested output duration so frame-pipe and cache contracts hold.
        if (sequence.VideoPrerollFrames == 0 && sequence.VideoHistoryOrigin is { } origin)
        {
            var available = (int)Math.Min(int.MaxValue,
                Math.Floor(sequence.VideoHistoryOffset * sequence.FramesPerSecond + 1e-5));
            var frames = Math.Min(available, TemporalVideoHistory.Frames(origin, sequence.VideoHistoryOffset,
                sequence.DurationSeconds));
            if (frames > 0)
            {
                var lead = frames / sequence.FramesPerSecond;
                var expanded = Slice(origin, sequence.VideoHistoryOffset - lead,
                    sequence.DurationSeconds + lead);
                sequence = expanded with
                {
                    DurationSeconds = sequence.DurationSeconds,
                    VideoHistoryOrigin = origin,
                    VideoHistoryOffset = sequence.VideoHistoryOffset,
                    VideoPrerollFrames = frames
                };
            }
        }
        return sequence with
        {
            Clips = sequence.Clips
                .Where(clip => !clip.IsAudio &&
                    (sequence.Tracks is null ||
                     clip.TrackIndex < 0 ||
                     clip.TrackIndex >= sequence.Tracks.Count ||
                     sequence.Tracks[clip.TrackIndex].Visible))
                .Select(clip => clip.NestedSequence is null
                    ? ClipIntermediateReference.ForVideo(clip)
                    : clip with { NestedSequence = ForVideo(clip.NestedSequence) })
                .ToArray()
        };
    }

    public static RenderSequence ForAudio(RenderSequence sequence)
    {
        // Restore the original audio window, not the padded video child or
        // its earlier source trim. Video-only edits must not alter audio timing.
        if (sequence.VideoHistoryOrigin is { } origin)
            sequence = Slice(origin, sequence.VideoHistoryOffset, sequence.DurationSeconds,
                videoClock: false);
        AudioTrackSettings Strip(int index) =>
            sequence.AudioTracks is { } tracks && index >= 0 &&
            index < tracks.Count ? tracks[index] : new AudioTrackSettings();

        var solo = Enumerable.Range(0, sequence.AudioTracks?.Count ?? 5)
            .Any(track => Strip(track).Solo);
        // The full slice is used for link suppression BEFORE inputs are
        // removed. Otherwise an A1/A2 companion could inadvertently cause
        // the embedded audio from the corresponding V1–V3 clip to play twice.
        var audible = sequence.Clips.Where(clip =>
            clip.HasAudio &&
            !Strip(clip.TrackIndex).Mute &&
            (!solo || Strip(clip.TrackIndex).Solo) &&
            (clip.IsAudio || string.IsNullOrEmpty(clip.LinkGroupId) ||
             !sequence.Clips.Any(other => other.IsAudio &&
                 other.LinkGroupId == clip.LinkGroupId)));
        return sequence with
        {
            VideoHistoryOrigin = null, VideoHistoryOffset = 0, VideoPrerollFrames = 0,
            Clips = audible.Select(clip => clip with
                { StableVideoClock = false, NestedSequence = clip.NestedSequence is { } child
                    ? ForAudio(child) : null })
                .ToArray()
        };
    }

    /// <summary>
    /// A sixty-second graph with many edits, overlays or nested effects
    /// creates dozens of active FFmpeg inputs. Favor smaller, bounded
    /// windows as graph complexity increases. A long simple clip retains
    /// sixty-second windows to avoid unnecessary process startups.
    ///
    /// When possible end a window at an actual clip boundary, eliminating
    /// sources that the next graph would never need to open. Avoid windows
    /// shorter than three seconds for tiny cuts to prevent launch churn.
    /// Audio retains its independent 60-second windows and continuous clock.
    /// Simple video sources can keep one FFmpeg decoder open for 120 seconds.
    /// </summary>
    public static double VideoWindowSeconds(RenderSequence sequence, double position)
    {
        const double minimum = 5.0;
        // Keep a simple source decoder alive for as much as two minutes,
        // avoiding a costly FFmpeg process/filter launch every 60 seconds.
        // Crowded timelines still use short windows to prune unused inputs.
        const double persistentWindow = 120.0;
        var fps = Math.Max(1, sequence.FramesPerSecond);
        var visible = sequence.Clips.Where(clip => !clip.IsAudio &&
            clip.Start < position + persistentWindow &&
            clip.Start + clip.Duration > position).ToArray();

        // Large black gaps need no source decoders. End the cheap colour-
        // generator window just before the next clip, rather than
        // opening all future media or restarting every 10 seconds.
        if (!visible.Any(clip => clip.Start <= position + 1.0 / fps &&
            clip.Start + clip.Duration > position))
        {
            var next = visible.Where(clip => clip.Start > position + minimum)
                .Select(clip => clip.Start).DefaultIfEmpty(double.PositiveInfinity).Min();
            if (double.IsFinite(next))
                return Math.Max(1.0 / fps,
                    Math.Floor(Math.Min(WindowSeconds, next - position) * fps +
                        1e-6) / fps);
        }

        double Cost(RenderClip clip) =>
            1 + Math.Min(12, AdaptivePreviewPolicy.EffectiveVideoEffects(clip) * .4) +
            (clip.NestedSequence is { } child
                ? Math.Min(12, child.Clips.Count * .75 + AdaptivePreviewPolicy.EffectiveVideoEffects(child) * .4) : 0);

        bool HasReverse(RenderClip clip)=>TimeRemapFilterBuilder.NeedsOpticalReverse(clip) || OpticalReversePreparation.NeedsHighPrecision(clip) ||
            clip.NestedSequence is {} child && child.Clips.Any(HasReverse);
        // Avoid staging an entire 120-second reverse preview before the
        // first interactive frame. Long export uses the disk-backed spool.
        if(visible.Any(HasReverse))return Math.Max(1,Math.Floor(fps))/fps;
        var complexity = visible.Sum(Cost);
        var ceiling = complexity switch
        {
            >= 14 => 12.0,
            >= 8 => 20.0,
            >= 4 => 30.0,
            >= 2.5 => WindowSeconds,
            _ => persistentWindow
        };

        // A boundary is worth restarting only when a significant amount of
        // work will disappear from the next window, not for each tiny cut.
        var boundary = visible.SelectMany(clip =>
            new[] { clip.Start, clip.Start + clip.Duration })
            .Where(time => time > position + minimum &&
                time < position + ceiling - 1.0 / fps)
            .DefaultIfEmpty(double.PositiveInfinity).Min();
        var atBoundary = double.IsFinite(boundary) && complexity >= 4;
        if (atBoundary)
            ceiling = Math.Min(ceiling, boundary - position);

        // Snap DOWN at an edit point. Rounding up could pull the first
        // frames of the next clip into this process and defeat pruning.
        var frames = Math.Max(1, (int)(atBoundary
            ? Math.Floor(ceiling * fps + 1e-6)
            : Math.Round(ceiling * fps)));
        return Math.Min(persistentWindow, frames / (double)fps);
    }

    public static RenderSequence Slice(RenderSequence sequence, double position,
        double windowSeconds = WindowSeconds, bool videoClock = true)
    {
        if (videoClock) sequence = TemporalVideoHistory.PrepareClock(sequence);
        var frame = 1.0 / sequence.FramesPerSecond;
        if (!double.IsFinite(position) || position < 0 ||
            !double.IsFinite(windowSeconds) || windowSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(position));
        if (sequence.VideoPrerollFrames > 0 && sequence.VideoHistoryOrigin is { } expandedOrigin)
            return Slice(expandedOrigin, sequence.VideoHistoryOffset + position,
                Math.Min(windowSeconds, sequence.DurationSeconds - position), videoClock);

        var start = Math.Max(0, Math.Round(position * sequence.FramesPerSecond) /
            sequence.FramesPerSecond);
        var duration = Math.Min(windowSeconds, sequence.DurationSeconds - start);
        if (duration <= 0 || !videoClock && duration < frame * .25)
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
            // Seek each nested sequence to its visible source window rather
            // than compositing the entire child timeline for one preview.
            RenderSequence? nested = null;
            var nestedSourceIn = 0d;
            if (original.NestedSequence is { } child)
            {
                var desired = original.SourceIn + skipped;
                if (videoClock && original.StableVideoClock && !original.IsAudio)
                {
                    // Preserve the child's frame phase across a parent
                    // rate conversion. Retain two neighbouring child
                    // frames on either side, snapped to the child's grid.
                    var childFps = child.FramesPerSecond;
                    var firstFrame = Math.Max(0, Math.Floor(desired * childFps + 1e-7) - 2);
                    var lead = firstFrame / childFps;
                    nested = Slice(child, lead,
                        Math.Min(child.DurationSeconds - lead, desired - lead + length + 2 / childFps));
                    nestedSourceIn = desired - lead;
                }
                else nested = Slice(child, desired, length, videoClock);
            }
            clips.Add(original with
            {
                Start = begin - start,
                StableVideoClock = videoClock && original.StableVideoClock,
                SourceIn = nested is not null ? nestedSourceIn : original.IsStillImage
                    ? 0 : original.TimeRemap.SourceAt(original.SourceIn, skipped),
                Remap = original.TimeRemap.Slice(skipped).DeepCopy(),
                Effects = original.Effects with
                {
                    EffectStack = original.Effects.EffectStack?.Select(e =>
                        StackEffectAutomation.Rebase(e, skipped, length,
                            sequence.FramesPerSecond)).ToArray()
                },
                // Keep the exact original software automation endpoints.
                // Rebased keys remain available to native/audio consumers.
                SoftwareEffectStack = original.SoftwareEffectStack ?? original.Effects.EffectStack,
                SoftwareEffectTimeOffset = original.SoftwareEffectTimeOffset + skipped,
                NestedSequence = nested,
                Duration = length,
                HasAudio = audioFromVideo,
                Keyframes = frames,
                MaskLocalStart = original.MaskLocalStart + skipped,
                MaskTimelineDuration = original.FullMaskDuration,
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

        var historyOrigin = videoClock ? sequence.VideoHistoryOrigin ??
            (TemporalVideoHistory.HasClockEffects(sequence) ? sequence : null) : null;
        return new RenderSequence(clips, duration, sequence.Settings,
            sequence.AudioTracks, sequence.MasterAudio,
            sequence.AudioAutomationStart + start, sequence.Tracks,
            sequence.ColourSettings, historyOrigin,
            historyOrigin is null ? 0 : sequence.VideoHistoryOffset + start) with { OriginalAudioStripCount = sequence.OriginalAudioStripCount, RoutingTap = sequence.RoutingTap,
                RoutingTapPostFader = sequence.RoutingTapPostFader, RoutingTrackTap = sequence.RoutingTrackTap,
                PreparedBusTracks = sequence.PreparedBusTracks, TransparentComposition = sequence.TransparentComposition };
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
        // Keep the keyframe before and after the visible interval. Recreating
        // just endpoint values would restart EaseIn/EaseOut easing and change
        // the preview when seeking into the middle of a curved segment.
        // Negative/out-of-window times here are transient render coordinates,
        // never written into a saved .crypticvideo project.
        var result = new List<ClipKeyframe>();
        var end = skipped + length;
        foreach (var property in Enum.GetValues<ClipKeyframeProperty>())
        {
            var points = clip.Keyframes.Where(k => k.Property == property)
                .OrderBy(k => k.Time).ToArray();
            var before = points.LastOrDefault(k => k.Time < skipped);
            if (before is not null)
                result.Add(before with { Time = before.Time - skipped });
            result.AddRange(points.Where(k => k.Time >= skipped && k.Time <= end)
                .Select(k => k with { Time = k.Time - skipped }));
            var after = points.FirstOrDefault(k => k.Time > end);
            if (after is not null)
                result.Add(after with { Time = after.Time - skipped });
        }
        return result.ToArray();
    }

    public static string VideoFilter(RenderSequence slice,
        bool hardwareDecoding = false, bool cudaCompositing = false,
        int renderWidth = PreviewWidth, int renderHeight = PreviewHeight,
        int outputWidth = PreviewWidth, int outputHeight = PreviewHeight)
    {
        using var timing = RendererProfiler.Measure("Preview graph build");
        // Realtime callers retain the fixed BGRA pipe size. A separate
        // paused still-render path can request full output resolution without
        // altering any playback queue, cache frame size or export settings.
        if (renderWidth is < 320 or > HighFidelityPreviewPolicy.MaximumWidth ||
            renderHeight is < 180 or > HighFidelityPreviewPolicy.MaximumHeight ||
            renderWidth * 9 != renderHeight * 16 ||
            outputWidth is < 320 or > HighFidelityPreviewPolicy.MaximumWidth ||
            outputHeight is < 180 or > HighFidelityPreviewPolicy.MaximumHeight ||
            outputWidth * 9 != outputHeight * 16)
            throw new ArgumentOutOfRangeException(nameof(renderWidth),
                "Preview render size must be 16:9 and at least 320x180.");
        var settings = new ExportSettings("preview.mp4", "mpeg4",
            renderWidth, renderHeight, 1000,
            OutputColour: slice.ColourSettings?.WorkingSpace ??
                VideoColourSpace.Rec709,
            SdrPreview: true);
        // The final conversion belongs to the video graph, rather than the
        // output flags, so the rawvideo pipe receives tightly packed BGRA.
        var graph = TimelineRenderService.BuildFilterGraph(slice, settings,
            includeAudio: false, hardwareVideo: hardwareDecoding,
            cudaCompositing: cudaCompositing);
        // CUDA hwdownload must first negotiate a supported software pixel
        // format; the subsequent CPU conversion yields Avalonia's packed BGRA.
        var result = cudaCompositing
            ? graph.Replace("hwdownload,format=yuv420p[vout]",
                "hwdownload,format=yuv420p,format=bgra[vout]",
                StringComparison.Ordinal)
            : graph.Replace("format=yuv420p[vout]", "format=bgra[vout]",
                StringComparison.Ordinal);
        if (renderWidth == outputWidth && renderHeight == outputHeight)
            return result;
        // The full graph must end in packed BGRA. Keep exactly one named
        // output pad [vout] so existing FFmpeg -map and player strides work.
        const string output = "format=bgra[vout]";
        if (!result.Contains(output, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "Unexpected FFmpeg preview output format during scaling.");
        return result.Replace(output,
            $"format=bgra,scale={outputWidth}:{outputHeight}:flags=fast_bilinear,format=bgra[vout]",
            StringComparison.Ordinal);
    }

    public static string AudioFilter(RenderSequence slice, bool surround = false)
    {
        using var timing = RendererProfiler.Measure("Audio graph build");
        var settings = new ExportSettings("preview.mp4", "mpeg4",
            PreviewWidth, PreviewHeight, 1000, AudioLayout: surround
                ? AudioDeliveryLayout.Surround51 : AudioDeliveryLayout.Stereo);
        // Always yield an audio clock, including black gaps, audio-only
        // projects and windows containing no audible clips.
        return TimelineRenderService.BuildFilterGraph(slice, settings,
            includeVideo: false, padAudio: true);
    }
}
