using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Source/record alignment for a microphone take. An overwrite edits only the
/// chosen audio lane; the existing three-point editor preserves outer source
/// trims, linked media and other tracks and exposes one standard undo step.
/// </summary>
internal static class VoiceoverPunchEditing
{
    internal static IReadOnlyList<TimelineClip> PlaceTake(
        EditorProject project, MediaAsset take, string trackId,
        double timelineIn, double sourceIn, double requestedDuration,
        bool replaceExisting)
    {
        var track = project.Tracks.FindIndex(t => t.Id == trackId);
        if (track < 0 || project.IsVideoTrack(track))
            throw new InvalidOperationException(
                "The destination audio track no longer exists.");
        if (project.LockedTracks[track])
            throw new InvalidOperationException(
                "Unlock the destination audio track before recording.");
        if (!take.HasAudio || take.HasVideo || !File.Exists(take.FilePath))
            throw new InvalidOperationException("The microphone take is not a readable audio file.");
        var frame = 1.0 / project.FrameRate;
        if (!double.IsFinite(timelineIn) || !double.IsFinite(sourceIn) ||
            !double.IsFinite(requestedDuration) || timelineIn < 0 ||
            sourceIn < 0 || requestedDuration < frame ||
            sourceIn + requestedDuration > take.DurationSeconds + 1e-5 ||
            timelineIn + requestedDuration > 24 * 3600)
            throw new InvalidOperationException(
                "Not enough recorded audio remains for the selected range.");

        var start = TimelineEditing.Quantize(project, timelineIn);
        // Never shift a source offset to an arbitrary frame: source samples
        // are aligned to microphone capture, whereas the record edit is
        // aligned to timeline frames.
        var duration = Math.Floor((Math.Min(requestedDuration,
            take.DurationSeconds - sourceIn) + 1e-7) * project.FrameRate) /
            project.FrameRate;
        if (duration < frame - 1e-7)
            throw new InvalidOperationException("A take must contain at least one frame.");

        if (replaceExisting)
        {
            var placement = new TimelineWorkflowEditing.Placement(
                sourceIn, sourceIn + duration, start, start + duration);
            return TimelineWorkflowEditing.PlaceMedia(project, take, track,
                placement, TimelineWorkflowEditing.PlacementMode.Overwrite);
        }
        var clip = new TimelineClip
        {
            Name = take.Name, MediaId = take.Id, IsAudio = true,
            TrackIndex = track, Start = start,
            SourceIn = sourceIn, Duration = duration, Fit = CanvasFit.Fit
        };
        project.Clips.Add(clip);
        return new[] { clip };
    }
}
