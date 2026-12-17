using CrypticVideo.Models;
using System.Text.Json;

namespace CrypticVideo.Services;

/// <summary>
/// Independent, reversible timeline geometry editor. Positions and trims are in
/// sequence seconds; SourceIn is a media timestamp. All edits stay in memory,
/// and the project's existing JSON writer persists the resulting clip model.
/// </summary>
internal enum EditNavigation { Previous, Next }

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
        if (affected.Count == 0 ||
            affected.Any(clip => project.LockedTracks[clip.TrackIndex])) return false;
        foreach (var clip in affected) project.Clips.Remove(clip);
        return true;
    }

    public static bool Split(EditorProject project, IEnumerable<string> selectedIds, double time)
    {
        var targets = WithLinkedClips(project, selectedIds)
            .Where(c => time > c.Start + Frame(project) * .5 &&
                        time < c.Start + c.Duration - Frame(project) * .5)
            .ToArray();
        if (targets.Length == 0 ||
            targets.Any(c => project.LockedTracks[c.TrackIndex])) return false;
        var order = CaptureCutOrder(project);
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
            var right = clip.CopyTrimmed(time, length - offset, offset);
            right.KeepKeyframesInRange(offset, length);
            clip.KeepKeyframesInRange(0, offset);
            clip.KeepCaptionWordsInRange(0, offset);
            ProfessionalTransitionLibrary.PreserveOuterEdgesAfterSplit(clip, right);
            clip.ClampTransitionsToDuration(offset);
            right.ClampTransitionsToDuration(length - offset);
            if (!string.IsNullOrEmpty(clip.LinkGroupId))
                right.LinkGroupId = rightGroups[clip.LinkGroupId];
            clip.Duration = offset;
            order[right.Id] = order[clip.Id];
            project.Clips.Insert(project.Clips.IndexOf(clip) + 1, right);
        }
        PreserveCutLayerOrder(project, time, order);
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
        return RippleDeleteRange(project, from, to, selected.Select(c => c.TrackIndex).ToHashSet());
    }

    /// <summary>Ripple-remove a timeline interval across all tracks.
    /// Refuses to alter any locked downstream clip or track.</summary>
    public static bool RippleDeleteRange(EditorProject project, double from, double to,
        IReadOnlySet<int>? requiredTracks = null)
    {
        from = Quantize(project, from);
        to = Quantize(project, to);
        if (!double.IsFinite(from) || !double.IsFinite(to) ||
            from < 0 || to > project.ActiveSequence.DurationSeconds + .0001)
            return false;
        if (to - from < Frame(project) * .5) return false;
        var affected = project.Clips.Where(c => c.Start + c.Duration > from + 1e-7 &&
            (project.Tracks[c.TrackIndex].SyncLocked || requiredTracks?.Contains(c.TrackIndex) == true)).ToArray();
        if (affected.Length == 0 || !ProfessionalTrimEditing.CanRipple(project, affected,
            c => ProfessionalTrimEditing.DeleteAction(c, from, to))) return false;
        var order = CaptureCutOrder(project);
        var amount = to - from;
        foreach (var marker in project.Markers.ToArray())
        {
            var index = project.Markers.FindIndex(m => m.Id == marker.Id);
            if (marker.Time >= to - 1e-7)
                project.Markers[index] = marker with { Time = Math.Max(0, marker.Time - amount) };
            else if (marker.Time > from + 1e-7)
                project.Markers.RemoveAt(index);
        }
        var additions = new List<(TimelineClip Original, TimelineClip Tail)>();
        var removed = new List<TimelineClip>();
        var newGroups = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var clip in affected)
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
                var tail = clip.CopyTrimmed(from, end - to, to - start);
                tail.KeepKeyframesInRange(to - start, end - start);
                clip.KeepKeyframesInRange(0, from - start);
                clip.KeepCaptionWordsInRange(0, from - start);
                ProfessionalTransitionLibrary.PreserveOuterEdgesAfterSplit(clip, tail);
                clip.ClampTransitionsToDuration(from - start);
                tail.ClampTransitionsToDuration(end - to);
                if (!string.IsNullOrEmpty(clip.LinkGroupId))
                {
                    if (!newGroups.TryGetValue(clip.LinkGroupId, out var newGroup))
                        newGroups[clip.LinkGroupId] = newGroup = Guid.NewGuid().ToString("N");
                    tail.LinkGroupId = newGroup;
                }
                order[tail.Id] = order[clip.Id];
                additions.Add((clip, tail));
                clip.Duration = from - start;
            }
            else if (start < from)
            {
                clip.KeepKeyframesInRange(0, from - start);
                clip.KeepCaptionWordsInRange(0, from - start);
                if (ProfessionalTransitionLibrary.IsProfessional(
                    clip.VideoTransition))
                    clip.VideoFadeOut = 0;
                clip.Duration = from - start;
                clip.ClampTransitionsToDuration(clip.Duration);
            }
            else
            {
                // Clip starts within the removed interval but ends beyond it:
                // advance its source by the removed left portion.
                var skipped = to - start;
                clip.KeepKeyframesInRange(skipped, clip.Duration);
                clip.KeepCaptionWordsInRange(skipped, clip.Duration);
                clip.Start = from;
                clip.Duration = end - to;
                clip.SourceIn = clip.SourceAt(skipped);
                clip.TimeRemap = clip.TimeRemap.Slice(skipped);
                if (ProfessionalTransitionLibrary.IsProfessional(
                    clip.VideoTransition))
                    clip.VideoFadeIn = 0;
                clip.ClampTransitionsToDuration(clip.Duration);
            }
        }

        foreach (var clip in removed) project.Clips.Remove(clip);
        foreach (var (original, tail) in additions) project.Clips.Insert(project.Clips.IndexOf(original) + 1, tail);
        PreserveCutLayerOrder(project, from, order);
        return true;
    }

    // The renderer sorts each video lane by start, then collection index.
    // A cut may collapse formerly different starts onto a common boundary.
    // Preserve the pre-cut precedence within each such tie, not the order
    // in which split tails happened to be appended.
    private static Dictionary<string, (double Start, int Index)> CaptureCutOrder(EditorProject project) =>
        project.Clips.Select((clip, index) => (clip, index)).ToDictionary(x => x.clip.Id, x => (x.clip.Start, x.index));

    private static void PreserveCutLayerOrder(EditorProject project, double boundary,
        Dictionary<string, (double Start, int Index)> order)
    {
        foreach (var group in project.Clips.Where(c => !c.IsAudio && c.Start == boundary)
            .GroupBy(c => (c.TrackIndex, c.IsAdjustmentLayer)).Select(g => g.ToArray()).ToArray())
        {
            if (group.Length < 2) continue;
            var desired = group.OrderBy(c => order[c.Id].Start).ThenBy(c => order[c.Id].Index).ToArray();
            if (group.SequenceEqual(desired)) continue;
            // Replace only the ordering of the tied members. Move, rather
            // than temporarily inserting duplicate IDs into the collection.
            // Use a stable target permutation to preserve unrelated members.
            var slots = group.Select(c => project.Clips.IndexOf(c)).OrderBy(i => i).ToArray();
            var target = project.Clips.ToArray();
            for (var i = 0; i < slots.Length; i++) target[slots[i]] = desired[i];
            for (var i = slots[0]; i <= slots[^1]; i++)
            {
                if (ReferenceEquals(project.Clips[i], target[i])) continue;
                project.Clips.Move(project.Clips.IndexOf(target[i]), i);
            }
        }
    }

    public static bool Link(EditorProject project, IEnumerable<string> selectedIds)
    {
        var clips = WithLinkedClips(project, selectedIds);
        if (clips.Count < 2 || clips.Any(c => project.LockedTracks[c.TrackIndex]))
            return false;
        var group = Guid.NewGuid().ToString("N");
        foreach (var clip in clips) clip.LinkGroupId = group;
        return true;
    }

    public static bool Unlink(EditorProject project, IEnumerable<string> selectedIds)
    {
        var clips = WithLinkedClips(project, selectedIds)
            .Where(c => !string.IsNullOrEmpty(c.LinkGroupId)).ToArray();
        if (clips.Length == 0 || clips.Any(c => project.LockedTracks[c.TrackIndex]))
            return false;
        // The video must not resume its embedded audio when an explicit
        // audio companion is unlinked. Otherwise the same soundtrack
        // plays twice and the video cannot truly be muted independently.
        var detachedGroups = clips.Where(c => c.IsAudio)
            .Select(c => c.LinkGroupId).ToHashSet(StringComparer.Ordinal);
        foreach (var clip in clips)
        {
            if (!clip.IsAudio && detachedGroups.Contains(clip.LinkGroupId))
                clip.SuppressEmbeddedAudio = true;
            clip.LinkGroupId = "";
        }
        return true;
    }

    /// <summary>A linked A/V pair can be detached, or an old video clip
    /// with only embedded audio can be given an explicit audio lane.
    /// The latter must have a writable compatible audio track.</summary>
    public static bool CanSeparateVideoAudio(EditorProject project, TimelineClip clip)
    {
        if (!string.IsNullOrEmpty(clip.LinkGroupId))
        {
            var group = project.Clips.Where(c => c.LinkGroupId == clip.LinkGroupId)
                .ToArray();
            if (group.Any(c => c.IsAudio) && group.Any(c => !c.IsAudio))
                return !group.Any(c => project.LockedTracks[c.TrackIndex]);
        }

        if (clip.IsAudio || clip.SuppressEmbeddedAudio ||
            !string.IsNullOrEmpty(clip.SourceSequenceId) ||
            !string.IsNullOrEmpty(clip.MulticamGroupId) ||
            clip.Title is not null || !project.IsVideoTrack(clip.TrackIndex) ||
            project.LockedTracks[clip.TrackIndex] ||
            project.Tracks.Count == project.VideoTrackCount ||
            !project.Media.Any(asset => asset.Id == clip.MediaId && asset.HasAudio))
            return false;
        var audioTrack = project.LinkedAudioTrackForVideo(clip.TrackIndex);
        return !project.LockedTracks[audioTrack];
    }

    /// <summary>Separate an existing linked audio/video pair without
    /// relocating either clip. A legacy video with embedded audio instead
    /// gains a separate A-track clip with matching source timing.
    /// In both cases the video stops contributing duplicate embedded sound.</summary>
    public static bool SeparateVideoAudio(EditorProject project, string clickedId)
    {
        var clicked = project.Clips.FirstOrDefault(c => c.Id == clickedId);
        if (clicked is null || !CanSeparateVideoAudio(project, clicked))
            return false;

        if (!string.IsNullOrEmpty(clicked.LinkGroupId))
        {
            var group = project.Clips.Where(c => c.LinkGroupId == clicked.LinkGroupId)
                .ToArray();
            if (group.Any(c => c.IsAudio) && group.Any(c => !c.IsAudio))
            {
                foreach (var clip in group)
                {
                    if (!clip.IsAudio) clip.SuppressEmbeddedAudio = true;
                    clip.LinkGroupId = "";
                }
                return true;
            }
        }

        // Older and independently inserted video clips may still play
        // embedded audio without a dedicated audio clip. Materialize one.
        var audio = new TimelineClip
        {
            Name = clicked.Name,
            MediaId = clicked.MediaId,
            TrackIndex = project.LinkedAudioTrackForVideo(clicked.TrackIndex),
            Start = clicked.Start,
            Duration = clicked.Duration,
            SourceIn = clicked.SourceIn,
            IsAudio = true,
            TimeRemap = clicked.TimeRemap.DeepCopy(),
            DialogueCleanup = clicked.DialogueCleanup.DeepCopy(),
            VolumeDb = clicked.VolumeDb,
            AudioTransition = clicked.AudioTransition,
            AudioFadeIn = clicked.AudioFadeIn,
            AudioFadeOut = clicked.AudioFadeOut
        };
        audio.Keyframes.AddRange(clicked.Keyframes.Where(k =>
            k.Property == ClipKeyframeProperty.VolumeDb));
        audio.EffectStack.AddRange(clicked.EffectStack.Where(effect =>
            StackEffectRules.IsAudio(effect.Kind)));
        project.Clips.Add(audio);
        clicked.SuppressEmbeddedAudio = true;
        clicked.LinkGroupId = "";
        return true;
    }

    /// <summary>Time-based magnetic alignment; never changes frame quantisation.
    /// Source categories can be toggled independently by the timeline UI.
    /// The optional result identifies the actual target, not just the dragged
    /// edge, so guide lines remain accurate when snapping a clip's far edge.</summary>
    public static double Snap(EditorProject project, double proposed,
        IEnumerable<string> excludedIds, double pixelsPerSecond, double? otherEdge = null,
        bool enabled = true, bool includePlayhead = true,
        bool snapClips = true, bool snapMarkers = true,
        int thresholdPixels = 9)
        => SnapDetailed(project, proposed, excludedIds, pixelsPerSecond, otherEdge,
            enabled, includePlayhead, snapClips, snapMarkers, thresholdPixels).Time;

    public static (double Time, double? Target, string Kind) SnapDetailed(
        EditorProject project, double proposed, IEnumerable<string> excludedIds,
        double pixelsPerSecond, double? otherEdge = null, bool enabled = true,
        bool includePlayhead = true, bool snapClips = true,
        bool snapMarkers = true, int thresholdPixels = 9,
        bool snapBeats = true, IEnumerable<TimelineClip>? clipCandidates = null)
    {
        if (!enabled) return (proposed, null, "");
        var excluded = excludedIds.ToHashSet(StringComparer.Ordinal);
        var threshold = Math.Clamp(thresholdPixels, 2, 24) /
            Math.Max(1, pixelsPerSecond);
        var best = threshold + 1e-7;
        var bestDelta = 0d;
        double? chosen = null;
        string kind = "";
        var anchors = new List<(double Time, string Kind)>
        {
            (0, "Sequence start")
        };
        if (includePlayhead) anchors.Add((project.PlayheadSeconds, "Playhead"));
        if (snapMarkers || snapBeats)
            anchors.AddRange(project.Markers.Where(m =>
            {
                var beat = MusicBeatDetection.IsBeat(m);
                return beat ? snapBeats : snapMarkers;
            }).Select(m =>
                (m.Time, MusicBeatDetection.IsBeat(m) ? "Beat" : "Marker")));
        if (snapClips)
            foreach (var clip in clipCandidates ?? project.Clips)
            {
                if (excluded.Contains(clip.Id)) continue;
                anchors.Add((clip.Start, "Clip in"));
                anchors.Add((clip.Start + clip.Duration, "Clip out"));
            }
        foreach (var anchor in anchors)
            foreach (var edge in otherEdge is null
                ? new[] { proposed } : new[] { proposed, otherEdge.Value })
            {
                var delta = anchor.Time - edge;
                var distance = Math.Abs(delta);
                if (distance >= best || distance > threshold) continue;
                best = distance;
                bestDelta = delta;
                chosen = anchor.Time;
                kind = anchor.Kind;
            }
        return (Math.Max(0, proposed + bestDelta), chosen, kind);
    }

    public static bool ToggleMarker(EditorProject project, double position)
    {
        var time = Quantize(project, Math.Max(0, position));
        var existing = project.Markers.FindIndex(m =>
            Math.Abs(m.Time - time) < Frame(project) * .5);
        if (existing >= 0)
        {
            project.Markers.RemoveAt(existing);
            return false;
        }
        var nextNumber = 1;
        while (project.Markers.Any(m => m.Name == $"Marker {nextNumber}"))
            nextNumber++;
        project.Markers.Add(new TimelineMarker(Guid.NewGuid().ToString("N"),
            time, $"Marker {nextNumber}"));
        project.Markers.Sort((a, b) => a.Time.CompareTo(b.Time));
        return true;
    }

    public static double? Navigate(EditNavigation navigation, EditorProject project,
        double position)
    {
        var frame = Frame(project);
        var boundaries = project.Clips.Where(c => project.Tracks[c.TrackIndex].Targeted).SelectMany(c =>
            new[] { c.Start, c.Start + c.Duration })
            .Concat(project.Markers.Select(m => m.Time)).Append(0)
            .Distinct().OrderBy(t => t).ToArray();
        var choices = navigation == EditNavigation.Previous
            ? boundaries.Where(t => t < position - frame * .5)
            : boundaries.Where(t => t > position + frame * .5);
        var candidate = choices.Select(t => (double?)t);
        return navigation == EditNavigation.Previous
            ? candidate.LastOrDefault()
            : candidate.FirstOrDefault();
    }

    public static double Frame(EditorProject project) => 1.0 / project.FrameRate;
    public static double Quantize(EditorProject project, double time) =>
        Math.Round(time * project.FrameRate, MidpointRounding.AwayFromZero) / project.FrameRate;
}

/// <summary>Value snapshot rather than references to mutable timeline clips.</summary>
internal sealed record TimelineClipState(
    string Id, string Name, string MediaId, string? SourceSequenceId,
    string LinkGroupId, int TrackIndex,
    double Start, double Duration, double SourceIn, bool IsAudio,
    bool SuppressEmbeddedAudio, double RotationDegrees, double Zoom, double PositionX, double PositionY, double VolumeDb,
    ClipEffectPreset EffectPreset, double Opacity, ColorGrade Grade,
    VideoTransitionKind VideoTransition, double VideoFadeIn, double VideoFadeOut,
    double VideoTransitionSoftness, KeyframeEasing VideoTransitionEasing,
    AudioTransitionKind AudioTransition, double AudioFadeIn, double AudioFadeOut,
    string KeyframesJson, TitleGraphic? Title,
    string EffectStackJson, string MasksJson,
    VideoStabilizationSettings Stabilization, VideoKeySettings VideoKey,
    string MulticamGroupId, string MulticamAngleId,
    string TimeRemapJson, string DialogueCleanupJson,
    string CaptionWordsJson, string CaptionSpeaker, string CaptionGroupId,
    int CaptionPreset,
    bool IsAdjustmentLayer, double AdjustmentStrength, CanvasFit Fit,
    ClipBlendMode BlendMode, string Vst3EffectsJson, long MaskStorageBytes = 0)
{
    public static TimelineClipState Capture(TimelineClip c)
    {
        var payload = TimelinePayloadCache.Of(c);
        return new(
        c.Id, c.Name, c.MediaId, c.SourceSequenceId, c.LinkGroupId,
        c.TrackIndex, c.Start,
        c.Duration, c.SourceIn, c.IsAudio, c.SuppressEmbeddedAudio,
        c.RotationDegrees,
        c.Zoom, c.PositionX, c.PositionY, c.VolumeDb,
        c.EffectPreset, c.Opacity, c.Grade, c.VideoTransition, c.VideoFadeIn, c.VideoFadeOut,
        c.VideoTransitionSoftness, c.VideoTransitionEasing,
        c.AudioTransition, c.AudioFadeIn, c.AudioFadeOut,
        payload.Keys(c),
        payload.Title(c), payload.Effects(c),
        payload.Masks(c), c.Stabilization, c.VideoKey,
        c.MulticamGroupId, c.MulticamAngleId,
        payload.Remap(c),
        payload.Cleanup(c),
        payload.Captions(c), c.CaptionSpeaker, c.CaptionGroupId,
        c.CaptionPreset, c.IsAdjustmentLayer, c.AdjustmentStrength, c.Fit,
        c.BlendMode, payload.Vst(c), ProjectMaskStorageBudget.Bytes(c.Masks));
    }

    internal long EstimatedBytes => 1024L + 2L * (Id.Length + Name.Length + MediaId.Length +
        (SourceSequenceId?.Length ?? 0) + LinkGroupId.Length + KeyframesJson.Length +
        EffectStackJson.Length + MasksJson.Length + TimeRemapJson.Length +
        DialogueCleanupJson.Length + CaptionWordsJson.Length + Vst3EffectsJson.Length +
        CaptionSpeaker.Length + CaptionGroupId.Length + (Title?.Text?.Length ?? 0) +
        (Title?.Shapes?.Count ?? 0)*512L);

    public TimelineClip Restore()
    {
        var clip = new TimelineClip
        {
            Id = Id, Name = Name, MediaId = MediaId,
            SourceSequenceId = SourceSequenceId, LinkGroupId = LinkGroupId,
            TrackIndex = TrackIndex, Start = Start, Duration = Duration, SourceIn = SourceIn,
            IsAudio = IsAudio, IsAdjustmentLayer = IsAdjustmentLayer,
            AdjustmentStrength = AdjustmentStrength,
            SuppressEmbeddedAudio = SuppressEmbeddedAudio,
            DialogueCleanup = JsonSerializer.Deserialize<DialogueCleanupSettings>(
                DialogueCleanupJson) ?? new(),
            RotationDegrees = RotationDegrees, Zoom = Zoom,
            PositionX = PositionX, PositionY = PositionY, VolumeDb = VolumeDb,
            Fit = Fit,
            Title = Title is null ? null : MotionCompositionService.Detach(Title),
            CaptionSpeaker = CaptionSpeaker, CaptionGroupId = CaptionGroupId,
            CaptionPreset = CaptionPreset,
            Stabilization = Stabilization, VideoKey = VideoKey,
            TimeRemap = JsonSerializer.Deserialize<ClipTimeRemap>(TimeRemapJson)
                ?? new ClipTimeRemap(),
            MulticamGroupId = MulticamGroupId, MulticamAngleId = MulticamAngleId,
            EffectPreset = EffectPreset, Opacity = Opacity, Grade = Grade,
            BlendMode = BlendMode,
            VideoTransition = VideoTransition,
            VideoTransitionSoftness = VideoTransitionSoftness,
            VideoTransitionEasing = VideoTransitionEasing,
            VideoFadeIn = VideoFadeIn, VideoFadeOut = VideoFadeOut,
            AudioTransition = AudioTransition, AudioFadeIn = AudioFadeIn, AudioFadeOut = AudioFadeOut
        };
        clip.CaptionWords.AddRange(JsonSerializer.Deserialize<CaptionWordTiming[]>(
            CaptionWordsJson) ?? Array.Empty<CaptionWordTiming>());
        clip.Keyframes.AddRange(JsonSerializer.Deserialize<ClipKeyframe[]>(KeyframesJson) ??
            Array.Empty<ClipKeyframe>());
        clip.Masks.AddRange(JsonSerializer.Deserialize<ClipMask[]>(MasksJson,CompactProjectMaskConverter.DocumentOptions) ??
            Array.Empty<ClipMask>());
        clip.EffectStack.AddRange(JsonSerializer.Deserialize<StackEffect[]>(EffectStackJson) ??
            Array.Empty<StackEffect>());
        clip.Vst3Effects.AddRange(JsonSerializer.Deserialize<Vst3EffectInstance[]>(
            Vst3EffectsJson) ?? Array.Empty<Vst3EffectInstance>());
        TimelinePayloadCache.Of(clip).SeedTitle(Title);
        return clip;
    }
}

internal sealed class TimelineState
{
    public string SequenceId { get; }
    public TimelineClipState[] Clips { get; }
    public string[] Selection { get; }
    public AudioTrackSettings[] AudioTracks { get; }
    public TimelineTrack[] Tracks { get; }
    public MasterAudioSettings MasterAudio { get; }
    public bool[] LockedTracks { get; }
    public TimelineMarker[] Markers { get; }
    public MulticamGroup[] MulticamGroups { get; }
    public ReviewComment[] ReviewComments { get; }
    public ReviewVersion[] ReviewVersions { get; }
    public ReviewSignoff[] ReviewSignoffs { get; }
    public SequenceSettings Settings { get; }

    private TimelineState(string sequenceId, TimelineClipState[] clips, string[] selection,
        AudioTrackSettings[] audioTracks, TimelineTrack[] tracks,
        MasterAudioSettings masterAudio, bool[] lockedTracks,
        TimelineMarker[] markers, MulticamGroup[] multicamGroups,
        ReviewComment[] reviewComments, ReviewVersion[] reviewVersions,
        ReviewSignoff[] reviewSignoffs, SequenceSettings settings)
    {
        SequenceId = sequenceId;
        Settings = settings;
        Clips = clips;
        Selection = selection;
        AudioTracks = audioTracks;
        Tracks = tracks;
        MasterAudio = masterAudio;
        LockedTracks = lockedTracks;
        Markers = markers;
        MulticamGroups = multicamGroups;
        ReviewComments = reviewComments;
        ReviewVersions = reviewVersions;
        ReviewSignoffs = reviewSignoffs;
    }

    public static TimelineState Capture(EditorProject project, IEnumerable<string> selection) =>
        new(project.ActiveSequenceId, project.Clips.Select(TimelineClipState.Capture).ToArray(),
            selection.ToArray(), project.AudioTracks.ToArray(),
            project.Tracks.ToArray(), project.MasterAudio,
            project.LockedTracks.ToArray(), project.Markers.ToArray(),
            project.MulticamGroups.ToArray(),
            project.ActiveSequence.ReviewComments.ToArray(),
            project.ActiveSequence.ReviewVersions.ToArray(),
            project.ActiveSequence.ReviewSignoffs.ToArray(),
            project.ActiveSequence.Settings);

    internal long EstimatedBytes
    {
        get
        {
            try
            {
                return 1024L + Clips.Sum(c => c.EstimatedBytes) +
                    2L * JsonSerializer.Serialize(new { AudioTracks, Tracks, MasterAudio, LockedTracks,
                        Markers, MulticamGroups, ReviewComments, ReviewVersions, ReviewSignoffs, Settings, Selection }).Length;
            }
            catch (Exception ex) when (!UiErrorGuard.IsFatal(ex))
            {
                // A failed estimate cannot leave a mutation committed but
                // unmarked. Charge over budget and drop the unusable history.
                return BoundedEditStack<TimelineState>.DefaultBudget + 1;
            }
        }
    }

    public bool SameClips(TimelineState other) =>
        SequenceId == other.SequenceId && Clips.SequenceEqual(other.Clips) &&
        AudioTracks.SequenceEqual(other.AudioTracks) &&
        Tracks.SequenceEqual(other.Tracks) &&
        MasterAudio == other.MasterAudio &&
        LockedTracks.SequenceEqual(other.LockedTracks) &&
        Markers.SequenceEqual(other.Markers) &&
        MulticamGroups.SequenceEqual(other.MulticamGroups) &&
        ReviewComments.SequenceEqual(other.ReviewComments) &&
        ReviewVersions.SequenceEqual(other.ReviewVersions) &&
        ReviewSignoffs.SequenceEqual(other.ReviewSignoffs) &&
        Settings == other.Settings;

    // Intern equal immutable clip records across adjacent history snapshots.
    // The snapshot order/selection remain independent; large serialized effects
    // and keyframe payloads are retained only when they actually change.
    internal void ShareUnchangedClips(TimelineState previous)
    {
        if (SequenceId != previous.SequenceId) return;
        var old = previous.Clips.GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First());
        for (var i = 0; i < Clips.Length; i++)
            if (old.TryGetValue(Clips[i].Id, out var prior) && prior == Clips[i]) Clips[i] = prior;
    }

    public void Restore(EditorProject project)
    {
        if (project.ActiveSequenceId != SequenceId)
            throw new InvalidOperationException("Timeline state belongs to another sequence.");
        // Prepare all changed objects before touching the live collection.
        // Unchanged clips retain their identity, subscriptions and UI caches.
        var existing = project.Clips.GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First());
        var unique = existing.Count == project.Clips.Count &&
            Clips.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() == Clips.Length;
        var desired = Clips.Select(state =>
        {
            if (unique && existing.TryGetValue(state.Id, out var clip))
            {
                // The failed mutation may have made the live clip impossible
                // to serialize (e.g. a non-finite keyframe). Never require a
                // valid live capture in order to restore a known-good snapshot.
                try { if (TimelineClipState.Capture(clip) == state) return clip; }
                catch (Exception ex) when (!UiErrorGuard.IsFatal(ex)) { }
            }
            return state.Restore();
        }).ToArray();
        // Restore row metadata before raising collection-change callbacks.
        // Undoing a deletion may reintroduce clips on indices that did not
        // exist in the current (smaller) track layout.
        project.ActiveSequence.Tracks = Tracks.ToList();
        project.ActiveSequence.Settings = Settings;
        project.AudioTracks = AudioTracks.ToArray();
        project.MasterAudio = MasterAudio;
        project.LockedTracks = LockedTracks.ToArray();
        var ids = desired.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        if (!unique)
        {
            // Recovery of a legacy malformed snapshot must still be exact.
            project.Clips.Clear();
            foreach (var clip in desired) project.Clips.Add(clip);
        }
        else
        {
            for (var i = project.Clips.Count - 1; i >= 0; i--)
                if (!ids.Contains(project.Clips[i].Id)) project.Clips.RemoveAt(i);
            for (var i = 0; i < desired.Length; i++)
            {
                if (i < project.Clips.Count && project.Clips[i].Id == desired[i].Id)
                {
                    if (!ReferenceEquals(project.Clips[i], desired[i])) project.Clips[i] = desired[i];
                    continue;
                }
                var index = i;
                while (index < project.Clips.Count && project.Clips[index].Id != desired[i].Id) index++;
                if (index < project.Clips.Count)
                {
                    project.Clips.Move(index, i);
                    if (!ReferenceEquals(project.Clips[i], desired[i])) project.Clips[i] = desired[i];
                }
                else project.Clips.Insert(i, desired[i]);
            }
        }
        project.Markers.Clear();
        project.Markers.AddRange(Markers);
        project.MulticamGroups.Clear();
        project.MulticamGroups.AddRange(MulticamGroups);
        project.ActiveSequence.ReviewComments.Clear();
        project.ActiveSequence.ReviewComments.AddRange(ReviewComments);
        project.ActiveSequence.ReviewVersions.Clear();
        project.ActiveSequence.ReviewVersions.AddRange(ReviewVersions);
        project.ActiveSequence.ReviewSignoffs.Clear();
        project.ActiveSequence.ReviewSignoffs.AddRange(ReviewSignoffs);
    }
}

/// <summary>Shared mutation/rollback policy. The host suppresses UI callbacks
/// while this runs, and publishes history only after successful capture.</summary>
internal static class TimelineEditTransaction
{
    internal static bool TryApply(EditorProject project, TimelineState before,
        Func<IEnumerable<string>> selection, Func<bool> mutate,
        out TimelineState? after, out Exception? error, out bool restored)
    {
        var playhead = project.PlayheadSeconds;
        after = null;
        error = null;
        restored = false;
        if (project.ActiveSequenceId != before.SequenceId)
        {
            error = new InvalidOperationException("Timeline transaction belongs to another sequence.");
            return false;
        }
        try
        {
            var changed = mutate();
            var current = TimelineState.Capture(project, selection());
            if (changed)
            {
                TimelineEditValidation.Validate(project, before, current);
                if (before.SameClips(current) && before.Selection.SequenceEqual(current.Selection) &&
                    Math.Abs(project.PlayheadSeconds - playhead) <= 1e-7) return false;
                after = current;
                return true;
            }
            if (before.SameClips(current) && before.Selection.SequenceEqual(current.Selection) &&
                Math.Abs(project.PlayheadSeconds - playhead) <= 1e-7) return false;
        }
        catch (Exception ex) when (!UiErrorGuard.IsFatal(ex)) { error = ex; }
        // A synchronous caller must not switch the active sequence; restore
        // the original sequence rather than overwrite the newly active one.
        if (project.ActiveSequenceId != before.SequenceId) project.SelectSequence(before.SequenceId);
        before.Restore(project);
        project.PlayheadSeconds = playhead;
        restored = true;
        return false;
    }
}

/// <summary>Bounded one-step-per-edit undo/redo stack.</summary>
internal sealed class TimelineEditHistory : IProjectHistory
{
    private readonly BoundedEditStack<TimelineState> _undo;
    private readonly BoundedEditStack<TimelineState> _redo;

    public TimelineEditHistory(long budget = BoundedEditStack<TimelineState>.DefaultBudget)
    {
        _undo = new(budget/2);
        _redo = new(budget/2);
    }
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public long EstimatedBytes => _undo.Bytes + _redo.Bytes;
    public long Order(bool redo) => (redo ? _redo : _undo).Order;
    public void ClearRedo() => _redo.Clear();
    public long OldestOrder(bool redo) => (redo ? _redo : _undo).OldestOrder;
    public long TakeEviction(bool redo) => (redo ? _redo : _undo).TakeEviction();
    public void DiscardBeyond(bool redo,long order) => (redo ? _redo : _undo).DiscardBeyond(redo,order);
    public void EvictOldest(bool redo)
    {
        var stack = redo ? _redo : _undo;
        if (stack.Count > 0) stack.RemovePrefix(1);
    }
    public void Clear() { _undo.Clear(); _redo.Clear(); }

    public int PruneForSource(MediaAsset replacement, bool recordingChanged = true, bool sourceOriginChanged = false)
    {
        return TruncateAtBoundary(_undo, replacement, recordingChanged, sourceOriginChanged) +
            TruncateAtBoundary(_redo, replacement, recordingChanged, sourceOriginChanged);
    }
    private static int TruncateAtBoundary(BoundedEditStack<TimelineState> stack, MediaAsset replacement, bool recordingChanged, bool sourceOriginChanged)
    {
        for (var i = stack.Count - 1; i >= 0; i--)
        {
            var state = stack.At(i);
            if ((!sourceOriginChanged || (!state.Clips.Any(c => c.MediaId == replacement.Id) &&
                !state.MulticamGroups.Any(g => g.AudioMediaId == replacement.Id || g.Angles.Any(a => a.MediaId == replacement.Id)))) &&
                SourceReplacementPolicy.StateCompatible(state, replacement, recordingChanged)) continue;
            stack.EvictPrefix(i + 1);
            return i + 1;
        }
        return 0;
    }
    public bool Record(TimelineState before, TimelineState after)
    {
        if (before.SameClips(after)) return false;
        if (_undo.Peek is { } prior) before.ShareUnchangedClips(prior);
        after.ShareUnchangedClips(before);
        _undo.Push(before, EditHistoryOrder.Next(), before.EstimatedBytes);
        _redo.Clear();
        return true;
    }
    public TimelineState? Peek(bool redo) => (redo ? _redo : _undo).Peek;
    public TimelineState? Undo(TimelineState current) => Complete(false,current,Peek(false));
    public TimelineState? Redo(TimelineState current) => Complete(true,current,Peek(true));
    public TimelineState? Complete(bool redo, TimelineState current, TimelineState? expected)
    {
        if (expected is null) return null;
        var from = redo ? _redo : _undo;
        var to = redo ? _undo : _redo;
        if (!ReferenceEquals(from.Peek,expected) || current.SequenceId != expected.SequenceId)
            throw new InvalidOperationException("Timeline history changed or belongs to another sequence.");
        current.ShareUnchangedClips(expected);
        var order = from.Order;
        // Compute the charge before changing either stack.
        var bytes = current.EstimatedBytes;
        from.Pop();
        to.Push(current,order,bytes);
        return expected;
    }
}
