using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Source boundary and track-policy helpers; all writes are owned by the
/// normal timeline undo transaction. Missing or ambiguous sources are rejected.</summary>
internal static class ProfessionalTrimEditing
{
    internal sealed record Frame(string Label, MediaAsset? Media, double Time);
    // A ripple must apply equivalent operations to every linked member.
    // Move-only groups may have different geometry; destructive boundaries
    // require aligned members so split IDs and remaining offsets stay valid.
    internal enum RippleAction { Move, Split, Remove, TrimStart, TrimEnd }
    internal static RippleAction DeleteAction(TimelineClip c, double from, double to)
    {
        var end = c.Start + c.Duration;
        if (c.Start >= to - 1e-7) return RippleAction.Move;
        if (c.Start >= from - 1e-7 && end <= to + 1e-7) return RippleAction.Remove;
        if (c.Start < from && end > to) return RippleAction.Split;
        return c.Start < from ? RippleAction.TrimEnd : RippleAction.TrimStart;
    }

    internal static bool CanRipple(EditorProject project, IEnumerable<TimelineClip> clips,
        Func<TimelineClip, RippleAction> action)
    {
        var affected = clips.ToArray();
        var ids = affected.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        if (affected.Any(c => project.LockedTracks[c.TrackIndex]) ||
            TimelineEditing.WithLinkedClips(project, ids).Any(c => !ids.Contains(c.Id)))
            return false;
        foreach (var group in affected.Where(c => !string.IsNullOrEmpty(c.LinkGroupId))
            .GroupBy(c => c.LinkGroupId, StringComparer.Ordinal))
        {
            var first = group.First();
            var kind = action(first);
            if (group.Any(c => action(c) != kind ||
                (kind is not (RippleAction.Move or RippleAction.Remove) &&
                 (Math.Abs(c.Start - first.Start) > 1e-7 ||
                  Math.Abs(c.Duration - first.Duration) > 1e-7))))
                return false;
        }
        return true;
    }

    // Explicitly targeted lanes and their downstream linked partners follow
    // marked-range deletion even when their sync-lock setting is disabled.
    internal static HashSet<int> MarkedRippleTracks(EditorProject project, double from)
    {
        var tracks = Enumerable.Range(0, project.Tracks.Count)
            .Where(i => project.Tracks[i].Targeted).ToHashSet();
        if (tracks.Count == 0) return tracks;
        bool changed;
        do
        {
            changed = false;
            var ids = project.Clips.Where(c => c.Start + c.Duration > from + 1e-7 &&
                (tracks.Contains(c.TrackIndex) || project.Tracks[c.TrackIndex].SyncLocked))
                .Select(c => c.Id);
            foreach (var c in TimelineEditing.WithLinkedClips(project, ids))
                if (tracks.Add(c.TrackIndex)) changed = true;
        } while (changed);
        return tracks;
    }

    // Index once per paint rather than scanning the whole timeline for each clip.
    internal static Dictionary<string, long> SyncOffsets(EditorProject project)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var group in project.Clips.Where(c => !string.IsNullOrEmpty(c.LinkGroupId) &&
            !string.IsNullOrEmpty(c.MediaId) && !c.TimeRemap.Enabled)
            .GroupBy(c => (c.LinkGroupId, c.MediaId)))
        {
            var members = group.ToArray();
            if (members.Length != 2 || members[0].IsAudio == members[1].IsAudio) continue;
            var first = members[0]; var second = members[1];
            var offset = (long)Math.Round(((first.Start - first.SourceIn) -
                (second.Start - second.SourceIn)) * project.FrameRate, MidpointRounding.AwayFromZero);
            if (offset == 0) continue;
            result[first.Id] = offset;
            result[second.Id] = -offset;
        }
        return result;
    }

    internal static TimelineClip[] MatchCandidates(EditorProject project, string? preferred)
    {
        var t = project.PlayheadSeconds;
        return project.Clips.Where(c => project.Tracks[c.TrackIndex].Targeted &&
            !c.IsAudio && project.Tracks[c.TrackIndex].Visible &&
            c.Start <= t + 1e-7 && c.Start + c.Duration > t + 1e-7 &&
            Source(project, c) is not null)
            .OrderByDescending(c => c.Id == preferred).ThenBy(c => c.TrackIndex)
            .ThenByDescending(c => project.Clips.IndexOf(c)).ToArray();
    }

    internal static TimelineClip? AtPlayhead(EditorProject project, string? preferred) =>
        MatchCandidates(project, preferred).FirstOrDefault();

    internal static (double Start, double End) LoopRange(double cut, double duration, double fps)
    {
        if (!double.IsFinite(cut) || !double.IsFinite(duration) || !double.IsFinite(fps) ||
            duration <= 0 || fps <= 0) return (0, 0);
        var last = Math.Floor(duration * fps + 1e-7);
        var start = Math.Clamp(Math.Round((cut - 1.5) * fps), 0, last);
        var end = Math.Clamp(Math.Round((cut + 1.5) * fps), start, last);
        return (start / fps, end / fps);
    }

    internal static MediaAsset? Source(EditorProject project, TimelineClip clip) =>
        clip.Title is not null || clip.IsAdjustmentLayer || !string.IsNullOrEmpty(clip.SourceSequenceId) ||
        !string.IsNullOrEmpty(clip.MulticamGroupId) ? null :
        project.Media.FirstOrDefault(m => m.Id == clip.MediaId && m.HasVideo && !m.IsMissing);

    internal static double SourceTime(EditorProject project, TimelineClip clip, double local)
    {
        var media = Source(project, clip);
        if (media is null || media.IsStillImage) return 0;
        // Actual video PTS are resolved by the decoder, not nominal FPS.
        return Math.Clamp(clip.SourceAt(Math.Clamp(local, 0, clip.Duration)),
            0, Math.Max(0, media.DurationSeconds));
    }

    internal static Frame[] Boundaries(EditorProject project, TimelineClip clip, TimelineTool tool, bool left)
    {
        var frame = TimelineEditing.Frame(project);
        var before = project.Clips.Where(c => c.Id != clip.Id && c.TrackIndex == clip.TrackIndex &&
            Math.Abs(c.Start + c.Duration - clip.Start) < frame * .25).ToArray();
        var after = project.Clips.Where(c => c.Id != clip.Id && c.TrackIndex == clip.TrackIndex &&
            Math.Abs(c.Start - clip.Start - clip.Duration) < frame * .25).ToArray();
        var prev = before.Length == 1 ? before[0] : null;
        var next = after.Length == 1 ? after[0] : null;
        Frame Edge(string label, TimelineClip? c, bool end) =>
            new(label, c is null ? null : Source(project, c), c is null ? 0 :
                SourceTime(project, c, end ? Math.Max(0, c.Duration - frame) : 0));
        if (tool is TimelineTool.Slip or TimelineTool.Slide)
            return new[] { Edge("Previous out", prev, true), Edge("Selected in", clip, false),
                Edge("Selected out", clip, true), Edge("Next in", next, false) };
        return left ? new[] { Edge("Outgoing", prev, true), Edge("Incoming", clip, false) } :
            new[] { Edge("Outgoing", clip, true), Edge("Incoming", next, false) };
    }

    internal static bool Replace(EditorProject project, TimelineClip primary, MediaAsset media, double sourceIn,
        bool resetEditorial = false)
    {
        if (!project.Clips.Contains(primary) || media.IsMissing ||
            !project.Media.Any(m => ReferenceEquals(m, media)) ||
            !double.IsFinite(sourceIn) || sourceIn < 0)
            return false;
        var group = TimelineEditing.WithLinkedClips(project, new[] { primary.Id });
        // Only genuine same-source A/V members are replaced together.
        // Independently linked audio/video and other same-kind clips are retained.
        var targets = new[] { primary }.Concat(group.Where(c => c.Id != primary.Id &&
            c.MediaId == primary.MediaId && c.IsAudio != primary.IsAudio)).ToArray();
        if (targets.Length > 2 || targets.Any(c => project.LockedTracks[c.TrackIndex] ||
            c.TimeRemap.Enabled || c.Title is not null || c.IsAdjustmentLayer ||
            string.IsNullOrEmpty(c.MediaId) || !string.IsNullOrEmpty(c.SourceSequenceId) ||
            !string.IsNullOrEmpty(c.MulticamGroupId) || (c.IsAudio ? !media.HasAudio : !media.HasVideo)))
            return false;
        var planned = new List<(int Index, TimelineClip Clip)>();
        foreach (var c in targets)
        {
            // Retain the difference in source anchors relative to the primary.
            var anchor = sourceIn + (c.SourceIn - primary.SourceIn);
            if (!double.IsFinite(anchor) || anchor < -1e-7 ||
                (!media.IsStillImage && (!double.IsFinite(media.DurationSeconds) ||
                 anchor + c.Duration > media.DurationSeconds + 1e-7)))
                return false;
            if (media.IsStillImage && (targets.Length > 1 || Math.Abs(anchor) > 1e-7))
                return false;
            anchor = Math.Max(0, anchor);
            var replacement = (TimelineClipState.Capture(c) with
            {
                MediaId = media.Id, Name = media.Name, SourceIn = anchor
            }).Restore();
            if (resetEditorial)
            {
                replacement.ResetEffects();
                replacement.Fit = c.IsAudio ? CanvasFit.Fit :
                    EditorProject.DefaultCanvasFit(media, project.SequenceSettings);
            }
            else if (c.MediaId != media.Id || Math.Abs(anchor - c.SourceIn) > 1e-7)
            {
                // Preserve editorial transforms, grading, effects, fades and
                // static/hand-authored mask shapes; invalidate source tracking.
                replacement.Masks.RemoveAll(m=>m.DenseMatte is not null);
                replacement.Stabilization = replacement.Stabilization with { Enabled = false };
                replacement.DialogueCleanup = replacement.DialogueCleanup with
                { NoiseBands = null, LoudnessMatchGainDb = 0 };
                for (var i = 0; i < replacement.Masks.Count; i++)
                    replacement.Masks[i] = replacement.Masks[i] with { Track = null };
            }
            // If independently linked audio remains, do not introduce a second
            // embedded soundtrack when replacing its video with new media.
            if (!c.IsAudio && group.Any(other => other.IsAudio && !targets.Contains(other)))
                replacement.SuppressEmbeddedAudio = true;
            planned.Add((project.Clips.IndexOf(c), replacement));
        }
        foreach (var entry in planned) project.Clips[entry.Index] = entry.Clip;
        return true;
    }
}
