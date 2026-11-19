using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Beat-constrained timeline edits. Does not touch the music source or move
/// original clips, and delegates splitting to the existing linked-clip aware
/// editor so retiming, masks, keyframes and transitions are preserved.
/// Call inside a single BeginEdit/CommitEdit transaction.
/// </summary>
internal static class BeatSyncEditing
{
    public const int MaxMontageCuts = 450;

    public static int CutToBeats(EditorProject project,
        IEnumerable<string> selectedVideoIds, bool downbeatsOnly,
        int every, bool addTransitions, double transitionSeconds)
    {
        var original = selectedVideoIds
            .Select(id => project.Clips.FirstOrDefault(c => c.Id == id))
            .Where(c => c is { IsAudio: false, IsAdjustmentLayer: false })
            .ToArray();
        if (original.Length == 0) return 0;
        if (original.Any(c => project.LockedTracks[c!.TrackIndex] ||
            (!string.IsNullOrEmpty(c.LinkGroupId) &&
             project.Clips.Any(other => other.LinkGroupId == c.LinkGroupId &&
                 project.LockedTracks[other.TrackIndex]))))
            throw new InvalidOperationException(
                "Unlock every selected video clip and its linked audio track first.");
        if (project.Markers.Count(m => MusicBeatDetection.IsBeat(m)) == 0)
            throw new InvalidOperationException("Analyse a music track to create beat markers first.");
        every = Math.Clamp(every, 1, 16);
        var videoIds = original.Select(c => c!.Id)
            .ToHashSet(StringComparer.Ordinal);
        var workingIds = TimelineEditing.WithLinkedClips(project, videoIds)
            .Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var candidateTimes = project.Markers
            .Where(m => MusicBeatDetection.IsBeat(m) &&
                (!downbeatsOnly || MusicBeatDetection.IsDownbeat(m)))
            .OrderBy(m => m.Time)
            .Where((_, index) => index % every == 0)
            .Select(m => m.Time)
            .Distinct().Take(1500).ToArray();
        var cuts = 0;
        foreach (var time in candidateTimes)
        {
            if (cuts >= MaxMontageCuts) break;
            var frame = 1 / project.FrameRate;
            var hasCrossing = project.Clips.Any(c => workingIds.Contains(c.Id) &&
                !c.IsAudio && c.Start + frame < time &&
                c.Start + c.Duration - frame > time);
            if (!hasCrossing) continue;
            var before = project.Clips.Select(c => c.Id)
                .ToHashSet(StringComparer.Ordinal);
            if (!TimelineEditing.Split(project, workingIds, time)) continue;
            // Every newly created segment belongs to the same selected
            // source tree. Include it in subsequent cuts.
            foreach (var added in project.Clips.Where(c => !before.Contains(c.Id)))
                workingIds.Add(added.Id);
            cuts++;
        }
        if (addTransitions && cuts > 0)
        {
            var boundaries = candidateTimes.ToArray();
            foreach (var clip in project.Clips.Where(c =>
                workingIds.Contains(c.Id) && !c.IsAudio))
            {
                if (!boundaries.Any(t => Math.Abs(t - clip.Start) <= 1 / project.FrameRate))
                    continue;
                var previous = project.Clips.FirstOrDefault(c => !c.IsAudio &&
                    c.TrackIndex == clip.TrackIndex && c.Id != clip.Id &&
                    Math.Abs(c.Start + c.Duration - clip.Start) <= 1 / project.FrameRate);
                if (previous is null) continue;
                clip.VideoTransition = VideoTransitionKind.Dissolve;
                clip.VideoFadeIn = Math.Min(
                    Math.Clamp(transitionSeconds, 0, .5),
                    Math.Min(clip.Duration * .35, previous.Duration * .35));
                clip.ClampTransitionsToDuration(clip.Duration);
            }
        }
        return cuts;
    }

    public static int AddTransitions(EditorProject project,
        IEnumerable<string> selectedIds, double duration)
    {
        var ids = selectedIds.ToHashSet(StringComparer.Ordinal);
        var clips = project.Clips.Where(c => ids.Contains(c.Id) && !c.IsAudio)
            .ToArray();
        if (clips.Any(c => project.LockedTracks[c.TrackIndex]))
            throw new InvalidOperationException("Unlock the selected video clips first.");
        var beats = project.Markers.Where(MusicBeatDetection.IsBeat)
            .Select(m => m.Time).ToArray();
        var applied = 0;
        foreach (var clip in clips)
        {
            var boundary = beats.Any(t =>
                Math.Abs(t - clip.Start) <= 1 / project.FrameRate);
            var previous = project.Clips.FirstOrDefault(c =>
                !c.IsAudio && c.TrackIndex == clip.TrackIndex &&
                c.Id != clip.Id &&
                Math.Abs(c.Start + c.Duration - clip.Start) <= 1 / project.FrameRate);
            if (!boundary || previous is null) continue;
            clip.VideoTransition = VideoTransitionKind.Dissolve;
            clip.VideoFadeIn = Math.Min(Math.Clamp(duration, 0, .5),
                Math.Min(clip.Duration * .35, previous.Duration * .35));
            clip.ClampTransitionsToDuration(clip.Duration);
            applied++;
        }
        return applied;
    }
}
