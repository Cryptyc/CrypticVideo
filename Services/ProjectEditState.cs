using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>UI-thread-owned revisions. Document-only edits never evict
/// rendered frames; async saves can acknowledge only the revision captured.</summary>
internal sealed class ProjectEditState
{
    public long RenderRevision { get; private set; }
    public long DocumentRevision { get; private set; }
    public long LastAutosavedRevision { get; private set; } = -1;
    public bool IsDirty { get; private set; }
    private string? _savedFingerprint;
    public void SetSavedFingerprint(string fingerprint) => _savedFingerprint = fingerprint;
    public bool ReconcileSavedFingerprint(string fingerprint)
    {
        if (_savedFingerprint is null) return false;
        IsDirty = !string.Equals(_savedFingerprint, fingerprint, StringComparison.Ordinal);
        return !IsDirty;
    }
    public TimelineEditImpact? LastTimelineChange { get; private set; }

    public void Changed(bool render)
    {
        if (render) RenderRevision++;
        DocumentRevision++;
        IsDirty = true;
    }

    public void SetTimelineChange(TimelineEditImpact impact) => LastTimelineChange = impact;

    // Discard speculative render work after rollback without inventing a
    // document edit or clearing a previous unsaved change.
    public void InvalidateRender() => RenderRevision++;

    public void Replace(bool recovered)
    {
        RenderRevision++;
        DocumentRevision++;
        IsDirty = recovered;
        LastAutosavedRevision = recovered ? DocumentRevision : -1;
        LastTimelineChange = null;
        _savedFingerprint = null;
    }

    public void Saved(long revision, string? fingerprint = null)
    {
        if (fingerprint is not null) _savedFingerprint = fingerprint;
        IsDirty = revision != DocumentRevision;
        LastAutosavedRevision = revision;
    }

    public void Autosaved(long revision) => LastAutosavedRevision = revision;
}

internal sealed record TimelineAffectedRange(int Track, double Start, double End);

/// <summary>Conservative old/new range union. FullSequence is set when
/// track layout, mixer, multicam or sequence settings can affect any frame.
/// Metadata-only edits are still saved and undoable.</summary>
internal sealed record TimelineEditImpact(string SequenceId, bool FullSequence,
    IReadOnlyList<TimelineAffectedRange> Ranges, bool RenderChanged, bool CanReuseStills = false)
{
    public static TimelineEditImpact Between(TimelineState before, TimelineState after)
    {
        var old = before.Clips.GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First());
        var next = after.Clips.GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First());
        var changed = new List<TimelineClipState>();
        foreach (var c in before.Clips)
            if (!next.TryGetValue(c.Id, out var n) || n != c) changed.Add(c);
        foreach (var c in after.Clips)
            if (!old.TryGetValue(c.Id, out var p) || p != c) changed.Add(c);
        // Preserve disjoint old/new regions rather than invalidating the
        // entire gap between two distant edits on the same track.
        var merged = new List<TimelineAffectedRange>();
        foreach (var span in changed.Select(c => new TimelineAffectedRange(
            c.TrackIndex, c.Start, c.Start + c.Duration))
            .OrderBy(r => r.Track).ThenBy(r => r.Start))
        {
            if (merged.Count > 0 && merged[^1].Track == span.Track &&
                span.Start <= merged[^1].End)
                merged[^1] = merged[^1] with { End = Math.Max(merged[^1].End, span.End) };
            else merged.Add(span);
        }
        var ranges = merged.ToArray();
        var commonBefore = before.Clips.Where(c => next.ContainsKey(c.Id)).Select(c => c.Id);
        var commonAfter = after.Clips.Where(c => old.ContainsKey(c.Id)).Select(c => c.Id);
        var full = before.SequenceId != after.SequenceId ||
            !before.Tracks.SequenceEqual(after.Tracks) ||
            !before.AudioTracks.SequenceEqual(after.AudioTracks) ||
            before.MasterAudio != after.MasterAudio ||
            !before.MulticamGroups.SequenceEqual(after.MulticamGroups) ||
            before.Settings != after.Settings ||
            // A pure reordering can affect the overlap/compositing order.
            !commonBefore.SequenceEqual(commonAfter);
        // Only straightforward independent video/audio clips are eligible
        // for promotion. Temporal/nested/adjustment/transition pipelines are
        // deliberately conservative even if their nominal ranges are known.
        static bool Local(TimelineClipState c) =>
            !c.IsAdjustmentLayer && c.Title is null && string.IsNullOrEmpty(c.SourceSequenceId) &&
            string.IsNullOrEmpty(c.MulticamGroupId) && !c.Stabilization.Enabled &&
            c.VideoTransition == VideoTransitionKind.None && c.AudioTransition == AudioTransitionKind.None &&
            c.EffectStackJson == "[]" && c.MasksJson == "[]" && c.Vst3EffectsJson == "[]" &&
            c.KeyframesJson == "[]" && c.TimeRemapJson == TimelinePayloadCache.DefaultRemapJson;
        var reusable = !full && ranges.Length > 0 && before.Clips.All(Local) && after.Clips.All(Local);
        return new(after.SequenceId, full, Array.AsReadOnly(ranges), full || ranges.Length > 0, reusable);
    }
}

/// <summary>Shared commit boundary, not a replacement for tool-specific
/// collision/lock/source-range rules. Legacy invalid clips may be repaired
/// incrementally: do not reject an unrelated edit for a pre-existing issue.</summary>
internal static class TimelineEditValidation
{
    public static void Validate(EditorProject project, TimelineState before, TimelineState after)
    {
        if (before.SequenceId != after.SequenceId || after.SequenceId != project.ActiveSequenceId)
            throw new InvalidOperationException("The active sequence changed during the edit.");
        if (after.Tracks.Length != after.LockedTracks.Length ||
            after.Tracks.Length != after.AudioTracks.Length ||
            after.Tracks.Length > EditorProject.MaxTracks ||
            !after.Tracks.Any(t => t.Kind == TimelineTrackKind.Video) ||
            !after.Tracks.Any(t => t.Kind == TimelineTrackKind.Audio) ||
            after.Tracks.Select(t => t.Id).Distinct(StringComparer.Ordinal).Count() != after.Tracks.Length ||
            !SequenceSettings.IsValid(after.Settings))
            throw new InvalidOperationException("Invalid track layout or sequence settings.");
        ProjectMaskStorageBudget.Validate(project,before,after);
        var old = before.Clips.GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First());
        var media = project.Media.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var live=project.Clips.ToDictionary(c=>c.Id,StringComparer.Ordinal);
        foreach (var clip in after.Clips)
        {
            if (string.IsNullOrWhiteSpace(clip.Id) || !ids.Add(clip.Id))
                throw new InvalidOperationException("Duplicate or missing clip identifier.");
            if (clip.TrackIndex < 0 || clip.TrackIndex >= after.Tracks.Length ||
                !double.IsFinite(clip.Start) || clip.Start < 0 ||
                !double.IsFinite(clip.Duration) || clip.Duration <= 0 ||
                !double.IsFinite(clip.Start + clip.Duration) || !double.IsFinite(clip.SourceIn))
                throw new InvalidOperationException("Invalid clip timing or track.");
            old.TryGetValue(clip.Id, out var prior);
            if(live.TryGetValue(clip.Id,out var denseClip) && denseClip.Masks.Any(m=>m.DenseMatte is not null))
            {
                bool still=project.Media.Any(a=>a.Id==denseClip.MediaId && a.IsStillImage);
                if(denseClip.Masks.Any(m=>m.DenseMatte is { } matte &&
                    !DenseSubjectCodec.SourceCompatible(matte,denseClip.MediaId,denseClip.SourceIn,denseClip.Duration,
                        still,denseClip.TimeRemap.Enabled,denseClip.Stabilization.Enabled) &&
                    !(DenseSubjectCodec.IsLegacy(matte) && prior is not null && prior.MediaId==clip.MediaId &&
                        prior.SourceIn==clip.SourceIn && prior.Duration==clip.Duration && prior.TimeRemapJson==clip.TimeRemapJson &&
                        prior.Stabilization==clip.Stabilization && prior.MasksJson==clip.MasksJson)))
                    throw new InvalidOperationException("This edit exceeds the AI matte source range or changes its source mapping. Remove or reanalyse the AI matte first.");
            }
            if ((prior is null || prior.KeyframesJson!=clip.KeyframesJson || prior.Duration!=clip.Duration) &&
                live.TryGetValue(clip.Id,out var model) && !ClipKeyframeMath.ValidKeys(model,model.Keyframes))
                throw new InvalidOperationException("Invalid clip animation keys or keyframe limit exceeded.");
            if (!string.IsNullOrEmpty(clip.MediaId) && prior?.MediaId != clip.MediaId &&
                !media.Contains(clip.MediaId))
                throw new InvalidOperationException("Referenced media is no longer in the project.");
            if (!string.IsNullOrEmpty(clip.SourceSequenceId) &&
                prior?.SourceSequenceId != clip.SourceSequenceId &&
                !project.CanNest(clip.SourceSequenceId, after.SequenceId))
                throw new InvalidOperationException("Nested sequence is missing or would create a cycle.");
        }
    }
}

internal static class ProjectSaveFingerprint
{
    // The complete persisted editing content is compared, not just the
    // history cursor. Navigation (playhead, zoom, active sequence) is not
    // an edit. Legacy active-sequence duplicates are deliberately omitted.
    public static string Of(ProjectFile document)
    {
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            document.ProjectName, document.ColourSettings, document.Media,
            document.MediaBins, document.SmartCollections, document.MediaInspectorSwapped,
            document.LeftDockWidth, document.RightDockWidth,
            Sequences = document.Sequences.Select(s => new
            {
                s.Id,s.Name,s.Settings,s.LockedTracks,s.Tracks,s.Markers,s.AudioTracks,
                s.MasterAudio,s.Clips,s.MulticamGroups,s.ReviewComments,s.ReviewVersions,
                s.ReviewSignoffs,s.PrerenderRegions
            })
        },CompactProjectMaskConverter.DocumentOptions);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    }
}
