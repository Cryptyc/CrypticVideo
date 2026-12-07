using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Keyboard geometry operations. All mutations are performed
/// inside the editor's existing BeginEdit/CommitEdit transaction.</summary>
internal static class KeyboardWorkflowEditing
{
    private static TimelineClip[] Selected(EditorProject project,
        IEnumerable<string> selection) =>
        TimelineEditing.WithLinkedClips(project, selection).ToArray();

    public static bool Nudge(EditorProject project,
        IEnumerable<string> selection, int frameDelta)
    {
        var clips = Selected(project, selection);
        if (clips.Length == 0 || frameDelta == 0 ||
            clips.Any(c => project.LockedTracks[c.TrackIndex]))
            return false;
        var delta = frameDelta / (double)project.FrameRate;
        if (clips.Any(c => c.Start + delta < -1e-7))
            return false;
        foreach (var clip in clips)
            clip.Start = TimelineEditing.Quantize(project,
                Math.Max(0, clip.Start + delta));
        return true;
    }

    public static bool MoveTrack(EditorProject project,
        IEnumerable<string> selection, int direction)
    {
        var clips = Selected(project, selection);
        if (clips.Length == 0 || direction is not (-1 or 1) ||
            clips.Any(c => project.LockedTracks[c.TrackIndex]))
            return false;
        // All linked members move by the same track delta, respecting each
        // track's video/audio kind. No partial moves on locked destinations.
        if (clips.Any(c =>
        {
            var target = c.TrackIndex + direction;
            return !project.TrackExists(target) ||
                project.IsVideoTrack(c.TrackIndex) != project.IsVideoTrack(target) ||
                project.LockedTracks[target];
        })) return false;
        foreach (var clip in clips) clip.TrackIndex += direction;
        return true;
    }

    public static bool Duplicate(EditorProject project,
        IEnumerable<string> selection)
    {
        var clips = Selected(project, selection);
        if (clips.Length == 0 || clips.Any(c => project.LockedTracks[c.TrackIndex]))
            return false;
        var first = clips.Min(c => c.Start);
        var last = clips.Max(c => c.Start + c.Duration);
        var delta = TimelineEditing.Quantize(project, last - first);
        var groups = clips.Where(c => !string.IsNullOrEmpty(c.LinkGroupId))
            .Select(c => c.LinkGroupId).Distinct(StringComparer.Ordinal)
            .ToDictionary(id => id, _ => Guid.NewGuid().ToString("N"),
                StringComparer.Ordinal);
        var clones = clips.Select(clip =>
        {
            var duplicate = clip.Copy(clip.Start + delta, clip.Duration, clip.SourceIn);
            if (!string.IsNullOrEmpty(duplicate.LinkGroupId))
                duplicate.LinkGroupId = groups[duplicate.LinkGroupId];
            return duplicate;
        }).ToArray();
        // Do not put duplicates on locked lanes, or silently overwrite an
        // occupied region of the source track.
        if (clones.Any(next => project.Clips.Any(existing =>
            existing.TrackIndex == next.TrackIndex &&
            next.Start < existing.Start + existing.Duration - 1e-7 &&
            next.Start + next.Duration > existing.Start + 1e-7)))
            return false;
        foreach (var clone in clones) project.Clips.Add(clone);
        return true;
    }

    public static bool RippleTrim(EditorProject project, string? primaryId,
        bool trimStart)
    {
        var clip = project.Clips.FirstOrDefault(c => c.Id == primaryId);
        if (clip is null) return false;
        var playhead = TimelineEditing.Quantize(project, project.PlayheadSeconds);
        var from = trimStart ? clip.Start : playhead;
        var to = trimStart ? playhead : clip.Start + clip.Duration;
        // Avoid removing a whole clip or deleting at an unrelated playhead.
        if (playhead <= clip.Start + TimelineEditing.Frame(project) * .5 ||
            playhead >= clip.Start + clip.Duration -
                TimelineEditing.Frame(project) * .5)
            return false;
        return TimelineEditing.RippleDeleteRange(project, from, to,
            TimelineEditing.WithLinkedClips(project, new[] { clip.Id }).Select(c => c.TrackIndex).ToHashSet());
    }
}
