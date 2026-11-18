using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal sealed record BeatMontagePlan(
    IReadOnlyList<TimelineClip> Shots,
    int OriginalSources, double Start, double End);

/// <summary>
/// Two deterministic, undoable music-editing operations. Montage plans
/// never alter source clips: only new silent video snippets are inserted
/// on a collision-free destination track. A separate action can split
/// already placed clips (and their linked companions) at beats.
/// </summary>
internal static class BeatMontageEditor
{
    public static BeatMontagePlan Plan(EditorProject project,
        IReadOnlyCollection<string> selectedIds, int destinationTrack,
        double fromTime, int beatsPerShot, int requestedShots,
        double dissolveSeconds)
    {
        if (MusicBeatGridTools.Active(project) is null)
            throw new InvalidOperationException(
                "Analyse a music clip first. If its trim changed, reanalyse it.");
        if (!project.IsVideoTrack(destinationTrack) ||
            project.LockedTracks[destinationTrack])
            throw new InvalidOperationException(
                "Choose an unlocked video destination track.");
        if (beatsPerShot is not (1 or 2 or 4 or 8) ||
            requestedShots is < 1 or > 64 ||
            !double.IsFinite(dissolveSeconds) ||
            dissolveSeconds is < 0 or > .5)
            throw new ArgumentOutOfRangeException(nameof(requestedShots));

        var sources = project.Clips.Where(c => selectedIds.Contains(c.Id) &&
            !c.IsAudio && !c.IsAdjustmentLayer &&
            c.Title is null && string.IsNullOrEmpty(c.SourceSequenceId) &&
            !c.TimeRemap.Enabled &&
            project.Media.Any(m => m.Id == c.MediaId &&
                m.HasVideo && !m.IsMissing))
            .OrderBy(c => c.Start).ThenBy(c => c.TrackIndex).ToArray();
        if (sources.Length == 0)
            throw new InvalidOperationException(
                "Select one or more online, normal-speed video footage clips as montage sources.");

        var grid = MusicBeatGridTools.Beats(project)
            .DistinctBy(b => b.Time)
            .OrderBy(b => b.Time).ToArray();
        var first = Array.FindIndex(grid, b => b.Time >= fromTime - 1e-7 &&
            (beatsPerShot < 4 || b.Beat.Downbeat));
        if (first < 0 || first + beatsPerShot >= grid.Length)
            throw new InvalidOperationException(
                "Not enough analysed beats after the playhead to build the montage.");

        var possibleShots = (grid.Length - first - 1) / beatsPerShot;
        if (possibleShots < requestedShots)
            throw new InvalidOperationException(
                $"Only {possibleShots} complete {beatsPerShot}-beat shot(s) " +
                "remain. Reduce the shot count or move the playhead earlier.");

        var frame = TimelineEditing.Frame(project);
        var clips = new List<TimelineClip>(requestedShots);
        var cursors = sources.ToDictionary(c => c.Id, _ => 0.0,
            StringComparer.Ordinal);
        var previousStart = -1.0;
        for (var shotIndex = 0; shotIndex < requestedShots; shotIndex++)
        {
            var cut = grid[first + shotIndex * beatsPerShot].Time;
            var end = grid[first + (shotIndex + 1) * beatsPerShot].Time;
            // An incoming dissolve overlaps the previous shot before the
            // beat, reaching full opacity exactly on the beat. The last
            // frame of each shot still ends at its next musical cut.
            var fade = shotIndex == 0 ? 0 :
                Math.Min(dissolveSeconds, (end - cut) * .45);
            fade = TimelineEditing.Quantize(project, fade);
            var start = cut - fade;
            var duration = end - start;
            if (duration < frame * 1.5 || start < 0 ||
                (previousStart >= 0 && start <= previousStart + frame))
                throw new InvalidOperationException(
                    "Beat spacing is too short for the requested transitions.");

            TimelineClip? choice = null;
            for (var index = 0; index < sources.Length; index++)
            {
                var candidate = sources[(shotIndex + index) % sources.Length];
                if (candidate.Duration >= duration + frame * .25)
                {
                    choice = candidate;
                    break;
                }
            }
            if (choice is null)
                throw new InvalidOperationException(
                    "No selected source clip is long enough to cover a shot. " +
                    "Choose shorter beat intervals or longer source clips.");

            var cursor = cursors[choice.Id];
            if (cursor + duration > choice.Duration + frame * .25)
                cursor = 0; // Reuse the same media from the beginning, never seek past its trim.
            var snippet = choice.CopyTrimmed(start, duration, cursor);
            snippet.KeepKeyframesInRange(cursor, cursor + duration);
            snippet.LinkGroupId = "";
            snippet.SuppressEmbeddedAudio = true; // The music is the only soundtrack.
            snippet.TrackIndex = destinationTrack;
            snippet.VideoFadeIn = fade;
            snippet.VideoFadeOut = 0;
            snippet.VideoTransition = fade > frame * .5
                ? VideoTransitionKind.Dissolve : VideoTransitionKind.None;
            snippet.VideoTransitionEasing = KeyframeEasing.EaseInOut;
            snippet.AudioTransition = AudioTransitionKind.None;
            snippet.AudioFadeIn = snippet.AudioFadeOut = 0;
            snippet.ClampTransitionsToDuration(duration);
            clips.Add(snippet);
            cursors[choice.Id] = cursor + duration;
            previousStart = start;
        }

        var min = clips.Min(c => c.Start);
        var max = clips.Max(c => c.Start + c.Duration);
        if (project.Clips.Any(c => c.TrackIndex == destinationTrack &&
            c.Start < max - frame * .25 &&
            c.Start + c.Duration > min + frame * .25))
            throw new InvalidOperationException(
                "The destination track contains clips in this time range. " +
                "Choose a different video track or move the playhead.");

        return new BeatMontagePlan(clips, sources.Length, min, max);
    }

    /// <summary>
    /// Split existing selected video footage (with its linked partners)
    /// on the frame-aligned beat grid. Refuse locked tracks and the
    /// analysed music source, which should stay unaltered.
    /// </summary>
    public static int CutSelection(EditorProject project,
        IReadOnlyCollection<string> selectedIds)
    {
        var active = MusicBeatGridTools.Active(project);
        if (active is null)
            throw new InvalidOperationException("Analyse a music clip before cutting on beats.");
        var ids = selectedIds.ToHashSet(StringComparer.Ordinal);
        var videos = project.Clips.Where(c => ids.Contains(c.Id) && !c.IsAudio)
            .ToArray();
        if (videos.Length == 0)
            throw new InvalidOperationException("Select video clips to split on musical beats.");
        var affected = TimelineEditing.WithLinkedClips(project, videos.Select(c => c.Id));
        if (affected.Any(c => project.LockedTracks[c.TrackIndex]))
            throw new InvalidOperationException("Unlock all affected video and linked audio tracks.");
        if (affected.Any(c => c.Id == active.Value.Clip.Id))
            throw new InvalidOperationException(
                "The analysed music source cannot be split by this action.");
        var frame = TimelineEditing.Frame(project);
        var times = MusicBeatGridTools.Beats(project)
            .Select(b => b.Time).Distinct().OrderBy(t => t)
            .Where(t => videos.Any(v =>
                t > v.Start + frame * 1.5 &&
                t < v.Start + v.Duration - frame * 1.5))
            .ToArray();
        if (times.Length == 0)
            throw new InvalidOperationException(
                "No beats fall inside the selected video clips.");
        if (times.Length > 256)
            throw new InvalidOperationException(
                "This selection crosses over 256 beats. Select a smaller range.");

        var targetIds = affected.Select(c => c.Id)
            .ToHashSet(StringComparer.Ordinal);
        var count = 0;
        foreach (var time in times)
        {
            var crossing = project.Clips.Any(c => targetIds.Contains(c.Id) &&
                !c.IsAudio && time > c.Start + frame * .5 &&
                time < c.Start + c.Duration - frame * .5);
            if (!crossing) continue;
            var before = project.Clips.Select(c => c.Id)
                .ToHashSet(StringComparer.Ordinal);
            if (!TimelineEditing.Split(project, targetIds, time))
                throw new InvalidOperationException(
                    "The timeline could not safely split the selected clips.");
            foreach (var newClip in project.Clips)
                if (!before.Contains(newClip.Id))
                    targetIds.Add(newClip.Id);
            count++;
        }
        return count;
    }
}
