namespace CrypticVideo.Services;

/// <summary>
/// The native compositor owns persistent decoders, source textures and a fixed
/// ordering of HLSL stages. Only changes with identical ordered source bindings can be substituted safely
/// without reopening those resources or restarting the audio-master clock.
/// This deliberately errs on the side of a full FFmpeg fallback.
/// </summary>
internal static class GpuLivePlanCompatibility
{
    internal static bool CanSwap(GpuCompositePlan? current, GpuCompositePlan? next)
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
            if (before.IsAdjustment != after.IsAdjustment || before.ExactClock != after.ExactClock ||
                !string.Equals(current.SourcePaths[index],
                    next.SourcePaths[index], StringComparison.OrdinalIgnoreCase))
                return false;

            var left = before.Clip;
            var right = after.Clip;
            // The native ABI receives source time and active state each frame.
            // Timing edits can retain the same decoder slots; source identity,
            // stage ordering and format still cannot change.
            if (!string.Equals(left.SourcePath, right.SourcePath,
                    StringComparison.OrdinalIgnoreCase) ||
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
