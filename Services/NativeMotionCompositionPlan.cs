using CrypticVideo.Models;

namespace CrypticVideo.Services;

// Bounded experimental native route. Source-over is associative only for a
// neutral, normal-blend parent in the same working colour space. Never
// flatten an actual group effect, non-normal blend, HDR conversion or trim.
internal static class NativeMotionCompositionPlan
{
    internal const string OptInVariable = "CRYPTICVIDEO_EXPERIMENTAL_NATIVE_MOTION_COMPOSITION";
    internal static bool Enabled => Environment.GetEnvironmentVariable(OptInVariable) == "1";

    internal static RenderSequence Flatten(RenderSequence sequence, bool requireOptIn = true, bool allowHdrSingleLayer = false)
    {
        if (!sequence.Clips.Any(c => c.NestedSequence?.TransparentComposition == true)) return sequence;
        var hdr = VideoColourManagement.Hdr(sequence.ColourSettings?.WorkingSpace ?? VideoColourSpace.Rec709);
        if ((requireOptIn && !Enabled) || sequence.TransparentComposition ||
            sequence.VideoPrerollFrames != 0 || hdr && !allowHdrSingleLayer)
            throw new NotSupportedException("Grouped motion graphics use transparent software composition.");
        var stages = new List<(RenderClip Clip, TimelineTrack Track)>();
        TimelineTrack Track(int index) => sequence.Tracks is { } tracks && index >= 0 && index < tracks.Count
            ? tracks[index] : new TimelineTrack("motion-default-" + index, "Video", TimelineTrackKind.Video);
        foreach (var parent in sequence.Clips.Select((clip, i) => (clip, i))
            .Where(p => !p.clip.IsAudio && Track(p.clip.TrackIndex).Visible)
            .OrderByDescending(p => p.clip.TrackIndex).ThenBy(p => p.clip.IsAdjustmentLayer ? 1 : 0)
            .ThenBy(p => p.clip.Start).ThenBy(p => p.i).Select(p => p.clip))
        {
            var track = Track(parent.TrackIndex);
            if (parent.NestedSequence is not { TransparentComposition: true } child)
            {
                stages.Add((parent, track));
                continue;
            }
            if (parent.IsAdjustmentLayer || parent.HasAudio || parent.Effects.HasVideoTransform ||
                parent.Keyframes.Count != 0 || parent.TimeRemap.Enabled || parent.Fit != CanvasFit.Fit ||
                parent.BlendMode != ClipBlendMode.Normal || parent.VideoTransition != VideoTransitionKind.None ||
                parent.VideoFadeIn != 0 || parent.VideoFadeOut != 0 || Math.Abs(track.Opacity - 1) > 1e-8 ||
                parent.SourceCorrection is not null || parent.SourceEffects?.Count > 0 ||
                parent.SoftwareEffectStack is not null || parent.SoftwareEffectTimeOffset != 0 ||
                parent.PreviewIntermediate is not null || parent.PreviewVideoPath is not null ||
                parent.SourceIn != 0 || Math.Abs(parent.Duration - child.DurationSeconds) > 1e-8 ||
                !Equals(sequence.Settings, child.Settings) || child.VideoPrerollFrames != 0 ||
                (hdr && child.Clips.Count != 1) ||
                (child.ColourSettings?.WorkingSpace ?? VideoColourSpace.Rec709) != VideoColourSpace.Rec709 ||
                child.Clips.Any(c => c.IsAudio || c.HasAudio || !c.IsStillImage ||
                    c.IsAdjustmentLayer || c.NestedSequence is not null || c.BlendMode != ClipBlendMode.Normal))
                throw new NotSupportedException("This motion group requires isolated alpha compositing.");
            foreach (var layer in child.Clips.OrderByDescending(c => c.TrackIndex).ThenBy(c => c.Start))
                stages.Add((layer with { Start = parent.Start + layer.Start }, track));
        }
        if (stages.Count == 0 || stages.Count > 12)
            throw new NotSupportedException("Motion group exceeds the native stage budget.");
        // Allocate synthetic render-only tracks to preserve exact back-to-front
        // order even when child starts differ or several parents share a track.
        var tracksOut = new TimelineTrack[stages.Count];
        var clips = new List<RenderClip>(stages.Count);
        for (var i = 0; i < stages.Count; i++)
        {
            var index = stages.Count - 1 - i;
            var stage = stages[i];
            tracksOut[index] = stage.Track with { Id = "motion-native-" + index };
            clips.Add(stage.Clip with { TrackIndex = index });
        }
        return sequence with { Clips = clips.ToArray(), Tracks = tracksOut };
    }
}
