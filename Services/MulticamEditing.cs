using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Multicam cuts are ordinary timeline video clips. This keeps the exact same
/// render path, effects, export, undo and standard trimming tools.
/// </summary>
internal static class MulticamEditing
{
    public static (MulticamGroup Group, TimelineClip Video) Create(
        EditorProject project, string name, MulticamSyncMethod method,
        IReadOnlyList<MulticamAngle> angles, string audioMediaId,
        int videoTrack, double start)
    {
        if (angles.Count is < 2 or > 8 || project.MulticamGroups.Count >= 32)
            throw new InvalidOperationException(
                "A sequence supports up to 32 multicam groups of 2–8 angles.");
        if (!project.IsVideoTrack(videoTrack) || project.LockedTracks[videoTrack])
            throw new InvalidOperationException("Choose an unlocked video track.");
        if (!string.IsNullOrEmpty(audioMediaId) &&
            project.LockedTracks[project.LinkedAudioTrackForVideo(videoTrack)])
            throw new InvalidOperationException("Unlock the paired audio track.");
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80)
            throw new ArgumentException("Multicam name must be 1–80 characters.");

        var media = project.Media.ToDictionary(x => x.Id, StringComparer.Ordinal);
        var remaining = angles.Select(angle =>
        {
            if (!media.TryGetValue(angle.MediaId, out var asset) ||
                !asset.HasVideo || asset.IsStillImage || asset.IsMissing ||
                angle.OffsetSeconds < 0 ||
                !double.IsFinite(angle.OffsetSeconds))
                throw new InvalidOperationException("A camera angle has an invalid source or offset.");
            return asset.DurationSeconds - angle.OffsetSeconds;
        }).ToList();
        if (!string.IsNullOrEmpty(audioMediaId))
        {
            var audio = angles.FirstOrDefault(a => a.MediaId == audioMediaId);
            if (audio is null || !media[audioMediaId].HasAudio)
                throw new InvalidOperationException("Choose an angle with source audio.");
            remaining.Add(media[audioMediaId].DurationSeconds - audio.OffsetSeconds);
        }
        var duration = Math.Floor(remaining.Min() * project.FrameRate + 1e-5) /
            project.FrameRate;
        if (duration <= 1.0 / project.FrameRate)
            throw new InvalidOperationException(
                "Selected recordings have no overlapping time after alignment.");

        var group = new MulticamGroup(Guid.NewGuid().ToString("N"), name.Trim(),
            method, angles.ToArray(), audioMediaId);
        var primary = angles[0];
        var time = TimelineEditing.Quantize(project, Math.Max(0, start));
        var video = new TimelineClip
        {
            MediaId = primary.MediaId,
            Name = name + " · " + media[primary.MediaId].Name,
            TrackIndex = videoTrack, Start = time, Duration = duration,
            SourceIn = primary.OffsetSeconds,
            MulticamGroupId = group.Id, MulticamAngleId = primary.Id,
            Fit = EditorProject.DefaultCanvasFit(media[primary.MediaId], project.SequenceSettings)
        };
        project.MulticamGroups.Add(group);
        project.Clips.Add(video);
        if (!string.IsNullOrEmpty(audioMediaId))
        {
            var master = angles.First(a => a.MediaId == audioMediaId);
            project.Clips.Add(new TimelineClip
            {
                MediaId = audioMediaId,
                Name = name + " · master audio",
                TrackIndex = project.LinkedAudioTrackForVideo(videoTrack),
                IsAudio = true, Start = time, Duration = duration,
                SourceIn = master.OffsetSeconds
            });
        }
        return (group, video);
    }

    public static TimelineClip? ActiveClip(EditorProject project,
        double time, string? groupId = null) =>
        project.Clips.Where(c => !c.IsAudio &&
                !string.IsNullOrEmpty(c.MulticamGroupId) &&
                (groupId is null || c.MulticamGroupId == groupId) &&
                c.Start <= time + .00001 && time < c.Start + c.Duration - .00001)
            .OrderBy(c => c.TrackIndex).ThenByDescending(c => c.Start)
            .FirstOrDefault();

    public static TimelineClip SwitchAngle(EditorProject project,
        TimelineClip current, MulticamGroup group, MulticamAngle angle,
        double timelineTime)
    {
        if (!project.Clips.Contains(current) ||
            current.MulticamGroupId != group.Id || current.IsAudio ||
            project.LockedTracks[current.TrackIndex])
            throw new InvalidOperationException("Select an unlocked multicam video clip.");
        var old = group.FindAngle(current.MulticamAngleId) ??
            throw new InvalidOperationException("Current camera angle was removed.");
        if (old.Id == angle.Id) return current;
        var source = project.Media.FirstOrDefault(m => m.Id == angle.MediaId) ??
            throw new InvalidOperationException("Selected camera source is missing.");
        var cut = TimelineEditing.Quantize(project, timelineTime);
        var frame = 1.0 / project.FrameRate;
        if (cut < current.Start - frame * .25 ||
            cut >= current.Start + current.Duration - frame * .25)
            throw new InvalidOperationException("Move the playhead inside the multicam clip.");
        var offset = Math.Max(0, cut - current.Start);
        // Original and new angle offsets share the same synchronized clock.
        // This remains correct after slip, split, trim, drag and ripple edits.
        var multicamTime = current.SourceIn - old.OffsetSeconds + offset;
        var targetSource = angle.OffsetSeconds + multicamTime;
        if (targetSource < 0 || targetSource + current.Duration - offset >
            source.DurationSeconds + frame * .1)
            throw new InvalidOperationException(
                "The selected angle has no footage at this multicam time.");

        if (offset <= frame * .5)
        {
            var full = current.Copy(current.Start, current.Duration,
                targetSource, source.Id, group.Name + " · " + source.Name);
            full.MulticamAngleId = angle.Id;
            project.Clips.Remove(current);
            project.Clips.Add(full);
            return full;
        }

        var length = current.Duration;
        var right = current.Copy(cut, length - offset, targetSource,
            source.Id, group.Name + " · " + source.Name);
        right.MulticamAngleId = angle.Id;
        right.KeepKeyframesInRange(offset, length);
        right.ClampTransitionsToDuration(right.Duration);
        current.KeepKeyframesInRange(0, offset);
        current.Duration = offset;
        current.ClampTransitionsToDuration(offset);
        project.Clips.Add(right);
        return right;
    }
}
