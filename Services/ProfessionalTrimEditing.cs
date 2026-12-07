using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Source boundary and track-policy helpers; all writes are owned by the
/// normal timeline undo transaction. Missing or ambiguous sources are rejected.</summary>
internal static class ProfessionalTrimEditing
{
    internal sealed record Frame(string Label, MediaAsset? Media, double Time);
    internal static bool CanRipple(EditorProject project, IEnumerable<TimelineClip> clips)
    {
        var affected = clips.ToArray();
        var ids = affected.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        return affected.All(c => !project.LockedTracks[c.TrackIndex]) &&
            TimelineEditing.WithLinkedClips(project, ids).All(c => ids.Contains(c.Id));
    }

    internal static long? SyncOffset(EditorProject project, TimelineClip clip)
    {
        if (string.IsNullOrEmpty(clip.LinkGroupId) || string.IsNullOrEmpty(clip.MediaId) ||
            clip.TimeRemap.Enabled) return null;
        var partners = project.Clips.Where(c => c.LinkGroupId == clip.LinkGroupId &&
            c.Id != clip.Id && c.MediaId == clip.MediaId && c.IsAudio != clip.IsAudio &&
            !c.TimeRemap.Enabled).ToArray();
        if (partners.Length != 1) return null;
        var other = partners[0];
        return (long)Math.Round(((clip.Start - clip.SourceIn) -
            (other.Start - other.SourceIn)) * project.FrameRate, MidpointRounding.AwayFromZero);
    }

    internal static TimelineClip? AtPlayhead(EditorProject project, string? preferred)
    {
        var t = project.PlayheadSeconds;
        return project.Clips.Where(c => project.Tracks[c.TrackIndex].Targeted &&
            !c.IsAudio && c.Start <= t + 1e-7 && c.Start + c.Duration > t + 1e-7)
            .OrderByDescending(c => c.Id == preferred).ThenBy(c => c.TrackIndex).FirstOrDefault();
    }

    internal static MediaAsset? Source(EditorProject project, TimelineClip clip) =>
        clip.Title is not null || clip.IsAdjustmentLayer || !string.IsNullOrEmpty(clip.SourceSequenceId) ||
        !string.IsNullOrEmpty(clip.MulticamGroupId) ? null :
        project.Media.FirstOrDefault(m => m.Id == clip.MediaId && m.HasVideo && !m.IsMissing);

    internal static double SourceTime(EditorProject project, TimelineClip clip, double local)
    {
        var media = Source(project, clip);
        if (media is null) return 0;
        var fps = media.FramesPerSecond > 0 ? media.FramesPerSecond : project.FrameRate;
        return Math.Clamp(clip.SourceAt(Math.Clamp(local, 0, clip.Duration)),
            0, Math.Max(0, media.DurationSeconds - 1 / fps));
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

    internal static bool Replace(EditorProject project, TimelineClip primary, MediaAsset media, double sourceIn)
    {
        var group = TimelineEditing.WithLinkedClips(project, new[] { primary.Id });
        if (group.Count == 0 || media.IsMissing || !project.Media.Any(m => m.Id == media.Id) ||
            !double.IsFinite(sourceIn) || sourceIn < 0 ||
            group.Any(c => project.LockedTracks[c.TrackIndex] || c.TimeRemap.Enabled ||
                c.Title is not null || c.IsAdjustmentLayer || !string.IsNullOrEmpty(c.SourceSequenceId) ||
                !string.IsNullOrEmpty(c.MulticamGroupId) || (c.IsAudio ? !media.HasAudio : !media.HasVideo) ||
                Math.Abs(c.Start - primary.Start) > TimelineEditing.Frame(project) * .25 ||
                Math.Abs(c.Duration - primary.Duration) > TimelineEditing.Frame(project) * .25 ||
                (!media.IsStillImage && sourceIn + c.Duration > media.DurationSeconds + 1e-7)))
            return false;
        // Reset source-specific effects and analysis; keep placement, identities and links.
        foreach (var c in group)
        {
            var index = project.Clips.IndexOf(c);
            project.Clips[index] = new TimelineClip { Id = c.Id, MediaId = media.Id, Name = media.Name,
                Start = c.Start, Duration = c.Duration, SourceIn = sourceIn, TrackIndex = c.TrackIndex,
                IsAudio = c.IsAudio, LinkGroupId = c.LinkGroupId, SuppressEmbeddedAudio = c.SuppressEmbeddedAudio,
                Fit = c.IsAudio ? CanvasFit.Fit : EditorProject.DefaultCanvasFit(media, project.SequenceSettings) };
        }
        return true;
    }
}
