using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Three-point/source-record editing and gap operations. These operations
/// mutate only the active sequence, are frame-aligned, and are committed by
/// the caller through the existing TimelineState undo history.
/// </summary>
internal static class TimelineWorkflowEditing
{
    internal enum PlacementMode { Insert, Overwrite }

    internal sealed record Placement(double SourceIn, double SourceOut,
        double RecordIn, double RecordOut)
    {
        public double Duration => SourceOut - SourceIn;
    }

    internal readonly record struct Gap(double Start, double End)
    {
        public double Duration => End - Start;
    }

    /// <summary>Exactly three marked endpoints determine the fourth.
    /// Provided source bounds must be inside the selected media duration.</summary>
    internal static Placement ResolveThreePoint(
        double? sourceIn, double? sourceOut, double? recordIn, double? recordOut,
        double sourceDuration, double fps)
    {
        if (!double.IsFinite(fps) || fps <= 0 ||
            !double.IsFinite(sourceDuration) || sourceDuration <= 0)
            throw new ArgumentException("Invalid source duration or frame rate.");
        var provided = new[] { sourceIn, sourceOut, recordIn, recordOut };
        if (provided.Count(t => t.HasValue) != 3)
            throw new ArgumentException("Mark exactly three endpoints; clear the fourth.");
        if (provided.Any(t => t.HasValue && (!double.IsFinite(t.Value) || t < 0)))
            throw new ArgumentException("Edit marks must be nonnegative finite times.");
        if (sourceIn > sourceDuration || sourceOut > sourceDuration)
            throw new ArgumentException("Source marks must be inside the selected media.");
        // Record positions are sequence-frame aligned; source timestamps
        // retain their independent timebase, especially matched VFR/CFR frames.
        double Q(double t) => Math.Round(t * fps, MidpointRounding.AwayFromZero) / fps;
        var si = sourceIn;
        var so = sourceOut;
        var ri = recordIn.HasValue ? Q(recordIn.Value) : (double?)null;
        var ro = recordOut.HasValue ? Q(recordOut.Value) : (double?)null;
        double duration;
        if (si.HasValue && so.HasValue)
        {
            // Fit complete sequence frames inside the explicitly marked
            // source interval; never silently move its In or exceed its Out.
            duration = Math.Floor((so.Value - si.Value) * fps + 1e-7) / fps;
            so = si.Value + duration;
        }
        else if (ri.HasValue && ro.HasValue) duration = ro.Value - ri.Value;
        else throw new ArgumentException("Source and record marks are incomplete.");
        if (!double.IsFinite(duration) || duration < 1 / fps - 1e-7)
            throw new ArgumentException("The edit must be at least one frame long.");
        si ??= so!.Value - duration;
        so ??= si.Value + duration;
        ri ??= ro!.Value - duration;
        ro ??= ri.Value + duration;
        if (!double.IsFinite(si.Value) || !double.IsFinite(so.Value) ||
            !double.IsFinite(ri.Value) || !double.IsFinite(ro.Value) ||
            si.Value < -1e-7 || ri.Value < -1e-7 ||
            so.Value > sourceDuration + 1e-7 || ro.Value > 24 * 3600)
            throw new ArgumentException("The edit extends outside the source or sequence.");
        si = Math.Max(0, si.Value);
        ri = Math.Max(0, ri.Value);
        return new Placement(si.Value, so.Value, ri.Value, ro.Value);
    }

    private readonly record struct OverwriteInterval(int Track, double From, double To);

    private static OverwriteInterval[] NormalizeOverwrite(IEnumerable<OverwriteInterval> intervals)
    {
        var result = new List<OverwriteInterval>();
        foreach (var lane in intervals.GroupBy(i => i.Track))
            foreach (var next in lane.OrderBy(i => i.From))
            {
                if (result.Count > 0 && result[^1].Track == next.Track &&
                    next.From <= result[^1].To + 1e-7)
                    result[^1] = result[^1] with { To = Math.Max(result[^1].To, next.To) };
                else result.Add(next);
            }
        return result.ToArray();
    }

    // Validate the entire overwrite before mutation. Aligned linked members
    // must receive identical absolute cuts. Video-only overwrite may retain
    // the original independent soundtrack, with explicit embedded suppression.
    private static void ApplyOverwrite(EditorProject project, IEnumerable<OverwriteInterval> intervals)
    {
        var cuts = NormalizeOverwrite(intervals);
        var detach = new List<TimelineClip>();
        var byLane = cuts.GroupBy(i => i.Track).ToDictionary(g => g.Key, g => g.ToArray());
        OverwriteInterval[] Footprint(TimelineClip c) =>
            byLane.TryGetValue(c.TrackIndex, out var lane)
                ? lane.Where(i => i.To > c.Start + 1e-7 &&
                    i.From < c.Start + c.Duration - 1e-7).ToArray()
                : Array.Empty<OverwriteInterval>();
        foreach (var group in project.Clips.Where(c => !string.IsNullOrEmpty(c.LinkGroupId))
            .GroupBy(c => c.LinkGroupId, StringComparer.Ordinal))
        {
            var members = group.ToArray();
            var affected = members.Select(c => (Clip: c, Cuts: Footprint(c)))
                .Where(e => e.Cuts.Length > 0).ToArray();
            if (affected.Length == 0) continue;
            var first = affected[0];
            // Identical absolute cuts are required because ClearRange assigns
            // split groups in each joint operation.
            bool Same(OverwriteInterval[] a, OverwriteInterval[] b) =>
                a.Length == b.Length && a.Zip(b).All(pair =>
                    pair.First.From == pair.Second.From && pair.First.To == pair.Second.To);
            if (affected.Length == members.Length && affected.All(e =>
                Math.Abs(e.Clip.Start - first.Clip.Start) <= 1e-7 &&
                Math.Abs(e.Clip.Duration - first.Clip.Duration) <= 1e-7 &&
                Same(e.Cuts, first.Cuts))) continue;
            if (affected.All(e => !e.Clip.IsAudio) && members.Any(c => c.IsAudio))
            {
                detach.AddRange(affected.Select(e => e.Clip));
                continue;
            }
            throw new InvalidOperationException(
                "Overwrite would cut linked clips inconsistently. Unlink them explicitly or overwrite aligned lanes.");
        }
        foreach (var clip in detach)
        {
            clip.SuppressEmbeddedAudio = true;
            clip.LinkGroupId = "";
        }
        foreach (var interval in cuts.GroupBy(i => (i.From, i.To)).OrderBy(g => g.Key.From))
            ClearRange(project, interval.Key.From, interval.Key.To,
                interval.Select(i => i.Track).ToHashSet());
    }

    /// <summary>Remove a time interval from affected tracks by clipping or
    /// slicing intersected clips, preserving source mappings and effects.</summary>
    private static void ClearRange(EditorProject project, double from, double to,
        IReadOnlySet<int> tracks)
    {
        var rightGroups = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var clip in project.Clips.Where(c => tracks.Contains(c.TrackIndex)).ToArray())
        {
            var start = clip.Start;
            var end = clip.Start + clip.Duration;
            if (end <= from + 1e-7 || start >= to - 1e-7) continue;
            project.Clips.Remove(clip);
            if (start < from - 1e-7)
            {
                var before = clip.CopyTrimmed(start, from - start, 0);
                before.KeepKeyframesInRange(0, from - start);
                before.ClampTransitionsToDuration(before.Duration);
                project.Clips.Add(before);
            }
            if (end > to + 1e-7)
            {
                var after = clip.CopyTrimmed(to, end - to, to - start);
                if (!string.IsNullOrEmpty(after.LinkGroupId))
                {
                    if (!rightGroups.TryGetValue(after.LinkGroupId, out var next))
                        rightGroups[after.LinkGroupId] = next =
                            Guid.NewGuid().ToString("N");
                    after.LinkGroupId = next;
                }
                after.KeepKeyframesInRange(to - start, clip.Duration);
                after.ClampTransitionsToDuration(after.Duration);
                project.Clips.Add(after);
            }
        }
    }

    /// <summary>Insert moves all downstream clips (including clips crossing
    /// the insertion boundary). Overwrite replaces only the affected lanes.
    /// No implicit ripple occurs on unrelated lanes in overwrite mode.</summary>
    internal static IReadOnlyList<TimelineClip> PlaceMedia(
        EditorProject project, MediaAsset media, int track,
        Placement placement, PlacementMode mode)
    {
        if (media is null || !project.TrackExists(track) ||
            !double.IsFinite(placement.Duration) || placement.Duration < 1 / project.FrameRate - 1e-7 ||
            placement.SourceIn < 0 ||
            placement.SourceOut > media.DurationSeconds + .0001 ||
            placement.RecordOut > 24 * 3600 ||
            (!media.HasVideo && !media.HasAudio))
            throw new ArgumentException("Invalid media placement.");
        var video = project.IsVideoTrack(track);
        if (video && !media.HasVideo || !video && !media.HasAudio)
            throw new ArgumentException("The source has no stream compatible with this track.");
        var affected = new HashSet<int> { track };
        int? audio = null;
        if (video && media.HasAudio && project.Tracks.Count > project.VideoTrackCount)
        {
            audio = project.LinkedAudioTrackForVideo(track);
            affected.Add(audio.Value);
        }
        // Ripple insert affects the entire sequence; all lanes must be editable.
        var impacted = mode == PlacementMode.Insert
            ? Enumerable.Range(0, project.Tracks.Count).Where(i => affected.Contains(i) || project.Tracks[i].SyncLocked).ToHashSet()
            : affected;
        if (impacted.Any(i => project.LockedTracks[i]))
            throw new InvalidOperationException("Unlock affected tracks before the edit.");
        var at = placement.RecordIn;
        var length = placement.Duration;
        if (mode == PlacementMode.Insert && !ProfessionalTrimEditing.CanRipple(project,
            project.Clips.Where(c => impacted.Contains(c.TrackIndex) && c.Start + c.Duration > at + 1e-6),
            c => c.Start + 1e-6 >= at ? ProfessionalTrimEditing.RippleAction.Move : ProfessionalTrimEditing.RippleAction.Split))
            throw new InvalidOperationException("Insert would partially move a linked group.");
        if (mode == PlacementMode.Insert)
        {
            // Split every crossing clip first, then move every segment at/after
            // the cut. Preserve per-clip source-time mappings and keyframes.
            var rightGroups = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var clip in project.Clips.Where(c => impacted.Contains(c.TrackIndex)).ToArray())
            {
                if (clip.Start + .000001 >= at ||
                    clip.Start + clip.Duration <= at + .000001) continue;
                var leftDuration = at - clip.Start;
                var right = clip.CopyTrimmed(at, clip.Duration - leftDuration, leftDuration);
                if (!string.IsNullOrEmpty(right.LinkGroupId))
                {
                    if (!rightGroups.TryGetValue(right.LinkGroupId, out var next))
                        rightGroups[right.LinkGroupId] = next = Guid.NewGuid().ToString("N");
                    right.LinkGroupId = next;
                }
                right.KeepKeyframesInRange(leftDuration, clip.Duration);
                right.ClampTransitionsToDuration(right.Duration);
                clip.KeepKeyframesInRange(0, leftDuration);
                clip.KeepCaptionWordsInRange(0, leftDuration);
                clip.Duration = leftDuration;
                clip.ClampTransitionsToDuration(leftDuration);
                project.Clips.Add(right);
            }
            foreach (var clip in project.Clips)
                if (impacted.Contains(clip.TrackIndex) && clip.Start >= at - .000001)
                    clip.Start += length;
            for (var i = 0; i < project.Markers.Count; i++)
                if (project.Markers[i].Time >= at - .000001)
                    project.Markers[i] = project.Markers[i] with
                    { Time = project.Markers[i].Time + length };
        }
        else ApplyOverwrite(project, affected.Select(lane => new OverwriteInterval(lane, at, at + length)));

        var linkedId = audio.HasValue ? Guid.NewGuid().ToString("N") : "";
        var clips = new List<TimelineClip>();
        TimelineClip Make(int lane, bool isAudio)
        {
            var clip = new TimelineClip
            {
                Name = media.Name, MediaId = media.Id, TrackIndex = lane,
                Start = at, SourceIn = placement.SourceIn, Duration = length,
                IsAudio = isAudio, LinkGroupId = linkedId,
                Fit = isAudio ? CanvasFit.Fit
                    : EditorProject.DefaultCanvasFit(media, project.SequenceSettings)
            };
            project.Clips.Add(clip);
            return clip;
        }
        clips.Add(Make(track, !video));
        if (audio.HasValue) clips.Add(Make(audio.Value, true));
        return clips;
    }

    /// <summary>Inserts a group of copied clips, preserving their relative
    /// position. Overwrite clears only the occupied intervals of destination
    /// lanes before placing the copies. All input is validated first.</summary>
    internal static IReadOnlyList<TimelineClip> Paste(
        EditorProject project, IReadOnlyList<TimelineClipState> clipboard,
        double at, PlacementMode mode)
    {
        if (clipboard.Count == 0) return Array.Empty<TimelineClip>();
        var first = clipboard.Min(c => c.Start);
        var end = clipboard.Max(c => c.Start + c.Duration);
        var duration = end - first;
        if (!double.IsFinite(at) || at < 0 || duration <= 0 ||
            at + duration > 24 * 3600)
            throw new ArgumentException("Invalid paste destination.");
        var laneSet = clipboard.Select(c => c.TrackIndex).ToHashSet();
        if (laneSet.Any(i => !project.TrackExists(i)))
            throw new InvalidOperationException("A copied track no longer exists.");
        var impacted = mode == PlacementMode.Insert
            ? Enumerable.Range(0, project.Tracks.Count).Where(i => laneSet.Contains(i) || project.Tracks[i].SyncLocked).ToHashSet() : laneSet;
        if (impacted.Any(i => project.LockedTracks[i]))
            throw new InvalidOperationException("Unlock all affected tracks.");
        foreach (var c in clipboard)
        {
            if (!string.IsNullOrEmpty(c.MediaId) &&
                !project.Media.Any(m => m.Id == c.MediaId))
                throw new InvalidOperationException("Copied media is missing.");
            if (!string.IsNullOrEmpty(c.SourceSequenceId) &&
                !project.CanNest(c.SourceSequenceId, project.ActiveSequenceId))
                throw new InvalidOperationException("Paste would create a nested sequence cycle.");
            if (!string.IsNullOrEmpty(c.MulticamGroupId) &&
                !project.MulticamGroups.Any(g => g.Id == c.MulticamGroupId))
                throw new InvalidOperationException("Copied multicam angles belong to another sequence.");
        }
        var offset = at - first;
        if (mode == PlacementMode.Insert && !ProfessionalTrimEditing.CanRipple(project,
            project.Clips.Where(c => impacted.Contains(c.TrackIndex) && c.Start + c.Duration > at + 1e-7),
            c => c.Start + 1e-7 >= at ? ProfessionalTrimEditing.RippleAction.Move : ProfessionalTrimEditing.RippleAction.Split))
            throw new InvalidOperationException("Paste insert would partially move a linked group.");
        if (mode == PlacementMode.Insert)
        {
            // A placeholder-free ripple operation: no fake clip or marker.
            var rightGroups = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var clip in project.Clips.Where(c => impacted.Contains(c.TrackIndex)).ToArray())
            {
                if (clip.Start + 1e-7 >= at ||
                    clip.Start + clip.Duration <= at + 1e-7) continue;
                var left = at - clip.Start;
                var right = clip.CopyTrimmed(at, clip.Duration - left, left);
                if (!string.IsNullOrEmpty(right.LinkGroupId))
                {
                    if (!rightGroups.TryGetValue(right.LinkGroupId, out var next))
                        rightGroups[right.LinkGroupId] = next = Guid.NewGuid().ToString("N");
                    right.LinkGroupId = next;
                }
                right.KeepKeyframesInRange(left, clip.Duration);
                right.ClampTransitionsToDuration(right.Duration);
                clip.KeepKeyframesInRange(0, left);
                clip.KeepCaptionWordsInRange(0, left);
                clip.Duration = left;
                clip.ClampTransitionsToDuration(left);
                project.Clips.Add(right);
            }
            foreach (var clip in project.Clips)
                if (impacted.Contains(clip.TrackIndex) && clip.Start >= at - 1e-7) clip.Start += duration;
            for (var i = 0; i < project.Markers.Count; i++)
                if (project.Markers[i].Time >= at - 1e-7)
                    project.Markers[i] = project.Markers[i] with
                    { Time = project.Markers[i].Time + duration };
        }
        else
        {
            // Only erase actual clip footprints, not empty space between
            // staggered clipboard clips on a given lane.
            ApplyOverwrite(project, clipboard.Select(clip => new OverwriteInterval(
                clip.TrackIndex, clip.Start + offset, clip.Start + offset + clip.Duration)));
        }
        var groups = clipboard.Where(c => !string.IsNullOrEmpty(c.LinkGroupId))
            .Select(c => c.LinkGroupId).Distinct(StringComparer.Ordinal)
            .ToDictionary(x => x, _ => Guid.NewGuid().ToString("N"));
        var result = new List<TimelineClip>();
        foreach (var state in clipboard)
        {
            var copy = state with
            {
                Id = Guid.NewGuid().ToString("N"),
                Start = state.Start + offset,
                LinkGroupId = string.IsNullOrEmpty(state.LinkGroupId) ? "" :
                    groups[state.LinkGroupId]
            };
            var item = copy.Restore();
            project.Clips.Add(item);
            result.Add(item);
        }
        return result;
    }

    /// <summary>Precise two-edge trim on selected/linked clips. Preserve
    /// source offsets, clip effects and animated keyframes. Retimed source
    /// clips must be trimmed using the existing visual advanced tools.</summary>
    internal static IReadOnlyList<TimelineClip> Trim(
        EditorProject project, string selectedId, double newStart, double newEnd)
    {
        var selected = project.Clips.FirstOrDefault(c => c.Id == selectedId) ??
            throw new ArgumentException("Select a clip to trim.");
        var group = TimelineEditing.WithLinkedClips(project, new[] { selected.Id });
        if (group.Any(c => project.LockedTracks[c.TrackIndex] ||
            c.TimeRemap.Enabled))
            throw new InvalidOperationException(
                "Unlock linked tracks and use visual trimming for speed-remapped clips.");
        var fps = project.FrameRate;
        newStart = Math.Round(newStart * fps) / fps;
        newEnd = Math.Round(newEnd * fps) / fps;
        if (!double.IsFinite(newStart) || !double.IsFinite(newEnd) ||
            newStart < 0 || newEnd <= newStart + 1 / fps * .5 ||
            newEnd > 24 * 3600)
            throw new ArgumentException("Trim edges must define at least one frame.");
        var startDelta = newStart - selected.Start;
        var endDelta = newEnd - (selected.Start + selected.Duration);
        foreach (var c in group)
        {
            var from = startDelta;
            var to = c.Duration + endDelta;
            var futureStart = c.Start + startDelta;
            var sourceIn = c.SourceIn + from;
            var sourceOut = c.SourceIn + to;
            var source = project.Media.FirstOrDefault(m => m.Id == c.MediaId);
            var limit = source?.DurationSeconds ??
                (c.SourceSequenceId is not null
                    ? project.Sequences.FirstOrDefault(s => s.Id == c.SourceSequenceId)?
                        .DurationSeconds : null);
            if (futureStart < -1e-7 || to - from < 1 / fps - 1e-7 ||
                sourceIn < -1e-7 || (limit.HasValue &&
                sourceOut > limit.Value + .00001))
                throw new InvalidOperationException(
                    "New trim extends beyond a linked clip or source media.");
        }
        foreach (var c in group)
        {
            var original = c.Duration;
            c.SourceIn += startDelta;
            c.Start += startDelta;
            c.Duration = original + endDelta - startDelta;
            c.KeepKeyframesInRange(startDelta, original + endDelta);
            c.KeepCaptionWordsInRange(startDelta, original + endDelta);
            c.ClampTransitionsToDuration(c.Duration);
        }
        return group;
    }

    /// <summary>Locate genuinely empty sequence spans across all timeline
    /// media lanes, including hidden tracks.</summary>
    internal static IReadOnlyList<Gap> Gaps(EditorProject project)
    {
        // Include hidden and locked media too: a global gap must really
        // be empty on every lane before downstream clips are shifted.
        var intervals = project.Clips.Where(c => c.Duration > 0)
            .OrderBy(c => c.Start).ToArray();
        var gaps = new List<Gap>();
        var coveredUntil = 0d;
        var frame = 1d / project.FrameRate;
        foreach (var c in intervals)
        {
            if (c.Start - coveredUntil > frame * .5)
                gaps.Add(new Gap(coveredUntil, c.Start));
            coveredUntil = Math.Max(coveredUntil, c.Start + c.Duration);
        }
        return gaps;
    }

    internal static bool RemoveGap(EditorProject project, Gap gap)
    {
        if (gap.Duration < 1 / project.FrameRate * .5 ||
            project.LockedTracks.Any(locked => locked)) return false;
        foreach (var clip in project.Clips)
            if (clip.Start >= gap.End - .0000001)
                clip.Start = Math.Max(0, clip.Start - gap.Duration);
        for (var i = 0; i < project.Markers.Count; i++)
        {
            var m = project.Markers[i];
            if (m.Time >= gap.End - .0000001)
                project.Markers[i] = m with { Time = m.Time - gap.Duration };
            else if (m.Time > gap.Start)
                project.Markers[i] = m with { Time = gap.Start };
        }
        return true;
    }
}
