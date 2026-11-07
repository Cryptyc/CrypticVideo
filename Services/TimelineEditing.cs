using CrypticVideo.Models;
using System.Text.Json;

namespace CrypticVideo.Services;

/// <summary>
/// Independent, reversible timeline geometry editor. Positions and trims are in
/// sequence seconds; SourceIn is a media timestamp. All edits stay in memory,
/// and the project's existing JSON writer persists the resulting clip model.
/// </summary>
internal static class TimelineEditing
{
    public static IReadOnlyList<TimelineClip> WithLinkedClips(
        EditorProject project, IEnumerable<string> selectedIds)
    {
        var ids = selectedIds.ToHashSet(StringComparer.Ordinal);
        var groups = project.Clips.Where(c => ids.Contains(c.Id) &&
                !string.IsNullOrEmpty(c.LinkGroupId))
            .Select(c => c.LinkGroupId).ToHashSet(StringComparer.Ordinal);
        return project.Clips.Where(c => ids.Contains(c.Id) ||
            (!string.IsNullOrEmpty(c.LinkGroupId) && groups.Contains(c.LinkGroupId))).ToArray();
    }

    public static bool Delete(EditorProject project, IEnumerable<string> selectedIds)
    {
        var affected = WithLinkedClips(project, selectedIds);
        if (affected.Count == 0) return false;
        foreach (var clip in affected) project.Clips.Remove(clip);
        return true;
    }

    public static bool Split(EditorProject project, IEnumerable<string> selectedIds, double time)
    {
        var targets = WithLinkedClips(project, selectedIds)
            .Where(c => time > c.Start + Frame(project) * .5 &&
                        time < c.Start + c.Duration - Frame(project) * .5)
            .ToArray();
        if (targets.Length == 0) return false;
        // The old linked group belongs to the left side, and the right-hand
        // pieces become a new linked group. This prevents split pieces from
        // unintentionally moving as one long video/audio pair.
        var rightGroups = targets.Where(c => !string.IsNullOrEmpty(c.LinkGroupId))
            .Select(c => c.LinkGroupId).Distinct()
            .ToDictionary(group => group, _ => Guid.NewGuid().ToString("N"));
        foreach (var clip in targets)
        {
            var offset = time - clip.Start;
            var length = clip.Duration;
            var right = clip.Copy(time, length - offset, clip.SourceIn + offset);
            right.KeepKeyframesInRange(offset, length);
            clip.KeepKeyframesInRange(0, offset);
            clip.ClampTransitionsToDuration(offset);
            right.ClampTransitionsToDuration(length - offset);
            if (!string.IsNullOrEmpty(clip.LinkGroupId))
                right.LinkGroupId = rightGroups[clip.LinkGroupId];
            clip.Duration = offset;
            project.Clips.Add(right);
        }
        return true;
    }

    /// <summary>
    /// Delete the selected range across the entire sequence and close the time
    /// hole on every track. Clips crossing its boundaries are trimmed or split
    /// with correct SourceIn offsets.
    /// </summary>
    public static bool RippleDelete(EditorProject project, IEnumerable<string> selectedIds)
    {
        var selected = WithLinkedClips(project, selectedIds);
        if (selected.Count == 0) return false;
        var from = selected.Min(c => c.Start);
        var to = selected.Max(c => c.Start + c.Duration);
        if (to - from < Frame(project) * .5) return false;
        var amount = to - from;
        var additions = new List<TimelineClip>();
        var removed = new List<TimelineClip>();
        var newGroups = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var clip in project.Clips.ToArray())
        {
            var start = clip.Start;
            var end = clip.Start + clip.Duration;
            if (end <= from + 1e-7) continue;
            if (start >= to - 1e-7)
            {
                clip.Start = Math.Max(0, start - amount);
                continue;
            }
            if (start >= from - 1e-7 && end <= to + 1e-7)
            {
                removed.Add(clip);
                continue;
            }
            if (start < from && end > to)
            {
                // Clip spans the deleted interval. Keep the left and right
                // parts, with the right reading from its original source time.
                var tail = clip.Copy(from, end - to, clip.SourceIn + to - start);
                tail.KeepKeyframesInRange(to - start, end - start);
                clip.KeepKeyframesInRange(0, from - start);
                clip.ClampTransitionsToDuration(from - start);
                tail.ClampTransitionsToDuration(end - to);
                if (!string.IsNullOrEmpty(clip.LinkGroupId))
                {
                    if (!newGroups.TryGetValue(clip.LinkGroupId, out var newGroup))
                        newGroups[clip.LinkGroupId] = newGroup = Guid.NewGuid().ToString("N");
                    tail.LinkGroupId = newGroup;
                }
                additions.Add(tail);
                clip.Duration = from - start;
            }
            else if (start < from)
            {
                clip.KeepKeyframesInRange(0, from - start);
                clip.Duration = from - start;
                clip.ClampTransitionsToDuration(clip.Duration);
            }
            else
            {
                // Clip starts within the removed interval but ends beyond it:
                // advance its source by the removed left portion.
                var skipped = to - start;
                clip.KeepKeyframesInRange(skipped, clip.Duration);
                clip.Start = from;
                clip.Duration = end - to;
                clip.SourceIn += skipped;
                clip.ClampTransitionsToDuration(clip.Duration);
            }
        }

        foreach (var clip in removed) project.Clips.Remove(clip);
        foreach (var clip in additions) project.Clips.Add(clip);
        return true;
    }

    public static bool Link(EditorProject project, IEnumerable<string> selectedIds)
    {
        var clips = WithLinkedClips(project, selectedIds);
        if (clips.Count < 2) return false;
        var group = Guid.NewGuid().ToString("N");
        foreach (var clip in clips) clip.LinkGroupId = group;
        return true;
    }

    public static bool Unlink(EditorProject project, IEnumerable<string> selectedIds)
    {
        var clips = WithLinkedClips(project, selectedIds)
            .Where(c => !string.IsNullOrEmpty(c.LinkGroupId)).ToArray();
        if (clips.Length == 0) return false;
        foreach (var clip in clips) clip.LinkGroupId = "";
        return true;
    }

    public static double Snap(EditorProject project, double proposed,
        IEnumerable<string> excludedIds, double pixelsPerSecond, double? otherEdge = null,
        bool enabled = true, bool includePlayhead = true)
    {
        if (!enabled) return proposed;
        var excluded = excludedIds.ToHashSet(StringComparer.Ordinal);
        var threshold = 9.0 / Math.Max(1, pixelsPerSecond);
        var bestDelta = 0.0;
        var best = threshold + 1e-7;
        var anchors = new List<double> { 0 };
        // The playhead cannot magnetically snap to its previous position
        // while it is itself being dragged.
        if (includePlayhead) anchors.Add(project.PlayheadSeconds);
        foreach (var clip in project.Clips)
        {
            if (excluded.Contains(clip.Id)) continue;
            anchors.Add(clip.Start);
            anchors.Add(clip.Start + clip.Duration);
        }
        foreach (var anchor in anchors)
        {
            foreach (var edge in otherEdge is null
                ? new[] { proposed } : new[] { proposed, otherEdge.Value })
            {
                var delta = anchor - edge;
                var distance = Math.Abs(delta);
                if (distance < best && distance <= threshold)
                {
                    best = distance;
                    bestDelta = delta;
                }
            }
        }
        return Math.Max(0, proposed + bestDelta);
    }

    public static double Frame(EditorProject project) => 1.0 / project.FrameRate;
    public static double Quantize(EditorProject project, double time) =>
        Math.Round(time * project.FrameRate, MidpointRounding.AwayFromZero) / project.FrameRate;
}

/// <summary>Value snapshot rather than references to mutable timeline clips.</summary>
internal sealed record TimelineClipState(
    string Id, string Name, string MediaId, string LinkGroupId, int TrackIndex,
    double Start, double Duration, double SourceIn, bool IsAudio,
    double RotationDegrees, double Zoom, double PositionX, double PositionY, double VolumeDb,
    ClipEffectPreset EffectPreset, double Opacity,
    VideoTransitionKind VideoTransition, double VideoFadeIn, double VideoFadeOut,
    AudioTransitionKind AudioTransition, double AudioFadeIn, double AudioFadeOut,
    string KeyframesJson, TitleGraphic? Title)
{
    public static TimelineClipState Capture(TimelineClip c) => new(
        c.Id, c.Name, c.MediaId, c.LinkGroupId, c.TrackIndex, c.Start,
        c.Duration, c.SourceIn, c.IsAudio, c.RotationDegrees,
        c.Zoom, c.PositionX, c.PositionY, c.VolumeDb,
        c.EffectPreset, c.Opacity, c.VideoTransition, c.VideoFadeIn, c.VideoFadeOut,
        c.AudioTransition, c.AudioFadeIn, c.AudioFadeOut,
        JsonSerializer.Serialize(c.Keyframes.OrderBy(k => k.Property).ThenBy(k => k.Time)),
        c.Title);

    public TimelineClip Restore()
    {
        var clip = new TimelineClip
        {
            Id = Id, Name = Name, MediaId = MediaId, LinkGroupId = LinkGroupId,
            TrackIndex = TrackIndex, Start = Start, Duration = Duration, SourceIn = SourceIn,
            IsAudio = IsAudio, RotationDegrees = RotationDegrees, Zoom = Zoom,
            PositionX = PositionX, PositionY = PositionY, VolumeDb = VolumeDb,
            Title = Title,
            EffectPreset = EffectPreset, Opacity = Opacity,
            VideoTransition = VideoTransition, VideoFadeIn = VideoFadeIn, VideoFadeOut = VideoFadeOut,
            AudioTransition = AudioTransition, AudioFadeIn = AudioFadeIn, AudioFadeOut = AudioFadeOut
        };
        clip.Keyframes.AddRange(JsonSerializer.Deserialize<ClipKeyframe[]>(KeyframesJson) ??
            Array.Empty<ClipKeyframe>());
        return clip;
    }
}

internal sealed class TimelineState
{
    public TimelineClipState[] Clips { get; }
    public string[] Selection { get; }
    public AudioTrackSettings[] AudioTracks { get; }
    public MasterAudioSettings MasterAudio { get; }

    private TimelineState(TimelineClipState[] clips, string[] selection,
        AudioTrackSettings[] audioTracks, MasterAudioSettings masterAudio)
    {
        Clips = clips;
        Selection = selection;
        AudioTracks = audioTracks;
        MasterAudio = masterAudio;
    }

    public static TimelineState Capture(EditorProject project, IEnumerable<string> selection) =>
        new(project.Clips.Select(TimelineClipState.Capture).ToArray(),
            selection.ToArray(), project.AudioTracks.ToArray(), project.MasterAudio);

    public bool SameClips(TimelineState other) =>
        Clips.SequenceEqual(other.Clips) &&
        AudioTracks.SequenceEqual(other.AudioTracks) &&
        MasterAudio == other.MasterAudio;

    public void Restore(EditorProject project)
    {
        project.Clips.Clear();
        foreach (var clip in Clips) project.Clips.Add(clip.Restore());
        project.AudioTracks = AudioTracks.ToArray();
        project.MasterAudio = MasterAudio;
    }
}

/// <summary>Bounded one-step-per-edit undo/redo stack.</summary>
internal sealed class TimelineEditHistory
{
    private const int MaxSteps = 100;
    private readonly List<TimelineState> _undo = new();
    private readonly List<TimelineState> _redo = new();

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
    }

    public bool Record(TimelineState before, TimelineState after)
    {
        if (before.SameClips(after)) return false;
        _undo.Add(before);
        if (_undo.Count > MaxSteps) _undo.RemoveAt(0);
        _redo.Clear();
        return true;
    }

    public TimelineState? Undo(TimelineState current)
    {
        if (!CanUndo) return null;
        _redo.Add(current);
        var previous = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        return previous;
    }

    public TimelineState? Redo(TimelineState current)
    {
        if (!CanRedo) return null;
        _undo.Add(current);
        var next = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        return next;
    }
}
