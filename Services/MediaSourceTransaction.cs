using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Common commit-time invariants for every active media switch.
/// Workflow-specific policies (CFR conform versus physical replacement)
/// run before this shared safety check.</summary>
internal static class MediaSourceTransaction
{
    public static bool RecordingChanged(MediaAsset current, MediaAsset target) =>
        current.SourceGeneration != target.SourceGeneration;

    internal static bool RequiresEmbeddedAudioProtection(MediaAsset current, MediaAsset target) =>
        current.InterchangeOffline && !current.HasAudio && target.HasAudio;

    internal static bool NeedsEmbeddedAudioSuppression(TimelineClip clip, MediaAsset current, MediaAsset target) =>
        RequiresEmbeddedAudioProtection(current, target) && clip.MediaId == current.Id &&
        !clip.IsAudio && !clip.SuppressEmbeddedAudio;

    public static string? Problem(EditorProject project, MediaAsset current, MediaAsset target)
    {
        if (!project.Media.Contains(current) || target.Id != current.Id)
            return "The source changed before commit.";
        if (current.InterchangeOffline && (current.AudioStreamCount == 1 && target.AudioStreamCount != 1 ||
            current.AudioChannelCount.HasValue && current.AudioChannelCount != target.AudioChannelCount))
            return "The interchange audio requires a verified recording with matching stream and channel counts.";
        var changed = RecordingChanged(current, target);
        if (!TimelineInterchangeService.TryRelinkOrigin(current, target, out var offset))
            return "The replacement source timecode does not match the interchange reference.";
        if (offset > 0 && (current.SourceSettings.RequiredEnd > 0 || current.SourceSettings.Transcript is not null ||
            project.Sequences.Any(s => s.MulticamGroups.Any(g => g.AudioMediaId == current.Id ||
                g.Angles.Any(a => a.MediaId == current.Id)))))
            return "Remove source annotations or multicam references before resolving an unknown source timecode origin.";
        if (changed && current.SourceSettings.Transcript is not null &&
            target.SourceSettings.Transcript is { } stale && stale.Generation != target.SourceGeneration)
            return "Clear the source transcript explicitly before switching to an unverified recording.";
        var expectedSettings = changed ? current.SourceSettings with { Transcript = target.SourceSettings.Transcript } : current.SourceSettings;
        if (!SourceEditHistory.SameSettings(expectedSettings, target.SourceSettings) ||
            (changed && target.SourceSettings.Transcript is { } transcript && transcript.Generation != target.SourceGeneration) ||
            !SourceMediaSettings.IsValid(target.SourceSettings, target.DurationSeconds,
                target.HasVideo, target.HasAudio, target.AudioChannelLayout))
            return "The current source annotations or settings do not fit the target.";
        if ((current.InterchangeOffline
                ? current.HasVideo && !target.HasVideo || current.HasAudio && !target.HasAudio
                : current.HasVideo != target.HasVideo || current.HasAudio != target.HasAudio) ||
            current.IsStillImage != target.IsStillImage ||
            target.DurationSeconds + .05 < Math.Max(0, MediaLibraryService.RequiredSourceEnd(project, current) - offset) ||
            MediaLibraryService.HasConflictingPath(project, current, target.FilePath))
            return "The target has incompatible streams, source ranges or a conflicting media path.";

        foreach (var sequence in project.Sequences)
        foreach (var clip in sequence.Clips.Where(c => c.MediaId == current.Id))
        {
            if (!target.IsStillImage && (clip.SourceRange().Minimum - offset < -.02 ||
                clip.SourceRange().Maximum - offset > target.DurationSeconds + .05))
                return "An existing clip would extend outside the new recording.";
            if ((offset > 0 || NeedsEmbeddedAudioSuppression(clip, current, target)) &&
                (clip.TrackIndex < 0 || clip.TrackIndex >= sequence.LockedTracks.Length ||
                sequence.LockedTracks[clip.TrackIndex]))
                return "Unlock tracks containing unresolved interchange edits or picture-only clips before relinking.";
            if (!changed) continue;
            // Never silently delete motion/roto/stabilization work. An exact
            // fingerprint-verified relink may retain it; an unverified file
            // or transcode must be prepared again after the user removes it.
            if (SourceReplacementPolicy.HasSourceDependentVideoAnalysis(clip))
                return "Unverified source switch would invalidate tracked masks, rotoscope keys or stabilization. Relink an exact verified copy or remove that analysis first.";
            if (SourceProcessingService.HasSampledAnalysis(clip.DialogueCleanup) &&
                (clip.TrackIndex < 0 || clip.TrackIndex >= sequence.LockedTracks.Length ||
                    sequence.LockedTracks[clip.TrackIndex]))
                return "Unlock tracks containing sampled dialogue analysis before switching to an unverified recording.";
        }
        return null;
    }

    public static int InvalidateAudioAnalysis(EditorProject project, MediaAsset current, MediaAsset target)
    {
        if (!RecordingChanged(current, target)) return 0;
        var count = 0;
        foreach (var clip in project.Sequences.SelectMany(s => s.Clips).Where(c => c.MediaId == current.Id))
        {
            if (!SourceProcessingService.HasSampledAnalysis(clip.DialogueCleanup)) continue;
            clip.DialogueCleanup = SourceProcessingService.ClearSampledAnalysis(clip.DialogueCleanup);
            count++;
        }
        return count;
    }
}
