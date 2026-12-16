namespace CrypticVideo.Services;

/// <summary>
/// The native compositor owns persistent decoders, source textures and a fixed
/// ordering of HLSL stages. Only changes with identical ordered source bindings can be substituted safely
/// without reopening those resources or restarting the audio-master clock.
/// This deliberately errs on the side of a full FFmpeg fallback.
/// </summary>
internal static class GpuLivePlanCompatibility
{
    internal static bool CanSwap(GpuCompositePlan? current, GpuCompositePlan? next,
        bool allowStillRebinding = false)
    {
        if (current is null || next is null ||
            current.PreparedByFfmpeg || next.PreparedByFfmpeg ||
            current.NativeHdrProfile != next.NativeHdrProfile ||
            current.Layers.Count != next.Layers.Count ||
            current.SourcePaths.Count != next.SourcePaths.Count ||
            current.VideoOutputNode != next.VideoOutputNode ||
            current.Graph.Request != next.Graph.Request ||
            RenderNodeContext.From(current.Graph.Snapshot) != RenderNodeContext.From(next.Graph.Snapshot))
            return false;

        if ((current.HasResidentMotion || next.HasResidentMotion) &&
            (!current.HasResidentMotion || !next.HasResidentMotion ||
             !current.SourcePaths.SequenceEqual(next.SourcePaths, StringComparer.OrdinalIgnoreCase))) return false;
        // Timing reuse requires an unambiguous captured identity in both
        // snapshots, not merely a nonempty string on a layer.
        static HashSet<string> UniqueIds(RenderSequence sequence) => sequence.Clips
            .Where(c => !string.IsNullOrEmpty(c.ClipId))
            .GroupBy(c => c.ClipId, StringComparer.Ordinal)
            .Where(g => g.Count() == 1).Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);
        var currentIds = UniqueIds(current.Graph.Snapshot);
        var nextIds = UniqueIds(next.Graph.Snapshot);

        for (var index = 0; index < current.Layers.Count; index++)
        {
            var before = current.Layers[index];
            var after = next.Layers[index];
            if (before.MotionRole != after.MotionRole ||
                before.IsAdjustment != after.IsAdjustment || before.ExactClock != after.ExactClock)
                return false;

            var left = before.Clip;
            var right = after.Clip;
            var sameBinding = string.Equals(current.SourcePaths[index],
                next.SourcePaths[index], StringComparison.OrdinalIgnoreCase);
            // A new immutable title raster is a source change, not a shader
            // edit. Only an unambiguous, existing SDR PNG stage can be rebound.
            // Older native DLLs deliberately retain the original swap policy.
            var rebind = !sameBinding && allowStillRebinding &&
                current.NativeHdrProfile == CrypticVideo.Models.VideoColourSpace.Rec709 &&
                !before.IsAdjustment && left.IsStillImage && right.IsStillImage &&
                !left.IsAudio && !right.IsAudio && !left.HasAudio && !right.HasAudio &&
                left.ClipId == right.ClipId && currentIds.Contains(left.ClipId) &&
                nextIds.Contains(right.ClipId) &&
                current.SourcePaths[index].EndsWith(".png", StringComparison.OrdinalIgnoreCase) &&
                next.SourcePaths[index].EndsWith(".png", StringComparison.OrdinalIgnoreCase);
            if (!sameBinding && !rebind) return false;
            // The native ABI receives source time and active state each frame.
            // Timing edits can retain the same decoder slots; source identity,
            // stage ordering and format still cannot change.
            if ((!rebind && !string.Equals(left.SourcePath, right.SourcePath,
                    StringComparison.OrdinalIgnoreCase)) ||
                left.ClipId != right.ClipId ||
                left.SourceGeneration != right.SourceGeneration ||
                ((!currentIds.Contains(left.ClipId) || !nextIds.Contains(right.ClipId)) && (left.TrackIndex != right.TrackIndex ||
                    left.Start != right.Start || left.Duration != right.Duration ||
                    left.SourceIn != right.SourceIn)) ||
                left.IsStillImage != right.IsStillImage ||
                left.IsAdjustmentLayer != right.IsAdjustmentLayer ||
                left.IsAudio != right.IsAudio ||
                left.HasAudio != right.HasAudio ||
                left.PreviewVideoPath != right.PreviewVideoPath ||
                left.NestedSequence is not null || right.NestedSequence is not null ||
                left.TimeRemap.Enabled || right.TimeRemap.Enabled ||
                GpuOpticalFlowTiming.HasShutter(left) || GpuOpticalFlowTiming.HasShutter(right) ||
                left.Fit != right.Fit ||
                left.VideoTransition != right.VideoTransition ||
                left.VideoFadeIn != right.VideoFadeIn ||
                left.VideoFadeOut != right.VideoFadeOut ||
                left.VideoFadeLead != right.VideoFadeLead ||
                left.VideoFadeOutAt != right.VideoFadeOutAt ||
                left.AudioTransition != right.AudioTransition ||
                left.AudioFadeIn != right.AudioFadeIn ||
                left.AudioFadeOut != right.AudioFadeOut ||
                left.AudioFadeLead != right.AudioFadeLead ||
                left.AudioFadeOutAt != right.AudioFadeOutAt ||
                left.MaskLocalStart != right.MaskLocalStart ||
                left.CaptionText != right.CaptionText ||
                (left.VideoTransition != CrypticVideo.Models.VideoTransitionKind.None &&
                    left.TransitionFullDuration != right.TransitionFullDuration) ||
                left.LinkGroupId != right.LinkGroupId ||
                !Equals(left.ColourInfo, right.ColourInfo))
                return false;
        }
        // Allowed: per-stage transforms, opacity, grade, supported effect
        // constants, masks, keyframes, blend/transition shader settings and
        // track opacity. GpuCompositePlan.Build already validates each new
        // effect against the native subset.
        return true;
    }
}
