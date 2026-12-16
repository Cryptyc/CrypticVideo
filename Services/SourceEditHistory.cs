using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal sealed record SourceCleanupChange(string SequenceId, string ClipId,
    DialogueCleanupSettings Before, DialogueCleanupSettings After);

internal sealed record SourceEdit(MediaAsset BeforeAsset, MediaAsset AfterAsset,
    SourceMediaSettings BeforeSettings, SourceMediaSettings AfterSettings,
    string Label, IReadOnlyList<SourceCleanupChange> Cleanup,
    MediaSourceFileStamp? BeforeStamp = null, MediaSourceFileStamp? AfterStamp = null)
{
    public bool IsReplacement => !ReferenceEquals(BeforeAsset, AfterAsset);
    public string AssetId => BeforeAsset.Id;
}

/// <summary>Project-scoped source edits are independent of sequence-local
/// timeline histories. An external relink/removal invalidates only that asset's
/// entries. Failed replays leave both stacks unchanged.</summary>
internal sealed class SourceEditHistory : IProjectHistory
{
    private readonly BoundedEditStack<SourceEdit> _undo = new(32L*1024*1024);
    private readonly BoundedEditStack<SourceEdit> _redo = new(32L*1024*1024);
    public long Order(bool redo) => (redo ? _redo : _undo).Order;
    public long OldestOrder(bool redo) => (redo ? _redo : _undo).OldestOrder;
    public long TakeEviction(bool redo) => (redo ? _redo : _undo).TakeEviction();
    public void DiscardBeyond(bool redo,long order) => (redo ? _redo : _undo).DiscardBeyond(redo,order);
    public long EstimatedBytes => _undo.Bytes + _redo.Bytes;
    public void ClearRedo() => _redo.Clear();
    public void EvictOldest(bool redo)
    {
        var stack = redo ? _redo : _undo;
        if (stack.Count > 0) stack.RemovePrefix(1);
    }

    private static long Bytes(SourceEdit edit)
    {
        try { return 4096L + 2L *
            System.Text.Json.JsonSerializer.Serialize(new { edit.BeforeSettings, edit.AfterSettings, edit.Cleanup }).Length; }
        catch (Exception ex) when (!UiErrorGuard.IsFatal(ex)) { return 64L*1024*1024+1; }
    }
    public void Record(SourceEdit edit)
    {
        _undo.Push(edit, EditHistoryOrder.Next(), Bytes(edit));
        _redo.Clear();
    }
    public SourceEdit? Peek(bool redo) => (redo ? _redo : _undo).Peek;
    public void Complete(bool redo, SourceEdit edit)
    {
        var from = redo ? _redo : _undo;
        var to = redo ? _undo : _redo;
        if (!ReferenceEquals(from.Peek,edit)) throw new InvalidOperationException("Source edit history changed.");
        var bytes = Bytes(edit);
        var order = from.Order;
        from.Pop();
        to.Push(edit,order,bytes);
    }
    public void ForgetAsset(string id) => DiscardAsset(id);
    private int DiscardAsset(string id) =>
        _undo.RemoveWhere(e => e.AssetId == id) + _redo.RemoveWhere(e => e.AssetId == id);
    public int DiscardChain(bool redo, SourceEdit expected) =>
        ReferenceEquals(Peek(redo),expected) ? DiscardAsset(expected.AssetId) : 0;
    public void Clear() { _undo.Clear(); _redo.Clear(); }

    public static bool SameSettings(SourceMediaSettings a, SourceMediaSettings b) =>
        a.Correction == b.Correction && a.AudioMapping == b.AudioMapping &&
        a.MarkerList.SequenceEqual(b.MarkerList) && a.SubclipList.SequenceEqual(b.SubclipList) &&
        a.EffectList.SequenceEqual(b.EffectList) && a.Transcript == b.Transcript;
}

/// <summary>Never restore ranges or source-dependent analysis from an old
/// physical file onto a different replacement. Static masks are geometry,
/// not sampled motion, and are safe to retain.</summary>
internal static class SourceReplacementPolicy
{
    public static bool HasSourceDependentVideoAnalysis(TimelineClip clip) =>
        clip.Stabilization.Enabled || clip.Masks.Any(m => m.DenseMatte is not null || m.Track is { Count: > 0 } || m.PolygonKeys is { Count: > 0 });

    public static bool HasSourceDependentAnalysis(TimelineClip clip) =>
        HasSourceDependentVideoAnalysis(clip) || SourceProcessingService.HasSampledAnalysis(clip.DialogueCleanup);

    public static bool ClipCompatible(TimelineClip clip, MediaAsset replacement, bool recordingChanged = true) =>
        clip.MediaId != replacement.Id ||
        ((!recordingChanged || !HasSourceDependentAnalysis(clip)) &&
         (replacement.IsStillImage || (clip.SourceRange().Minimum >= -.02 &&
            clip.SourceRange().Maximum <= replacement.DurationSeconds + .05)) &&
         (clip.IsAudio ? replacement.HasAudio : replacement.HasVideo) &&
         (!recordingChanged || string.IsNullOrEmpty(clip.MulticamGroupId)));

    public static bool SnapshotCompatible(TimelineClipState state, MediaAsset replacement, bool recordingChanged = true) =>
        state.MediaId != replacement.Id || ClipCompatible(state.Restore(), replacement, recordingChanged);

    public static bool StateCompatible(TimelineState state, MediaAsset replacement, bool recordingChanged = true) =>
        (!recordingChanged || !state.MulticamGroups.Any(g => g.AudioMediaId == replacement.Id ||
            g.Angles.Any(a => a.MediaId == replacement.Id))) &&
        state.Clips.All(c => SnapshotCompatible(c, replacement, recordingChanged));

    public static string? Problem(EditorProject project, MediaAsset current, MediaAsset candidate)
    {
        var required = MediaLibraryService.RequiredSourceEnd(project, current);
        if (!MediaLibraryService.IsSuitableReplacement(current, candidate, required) ||
            candidate.RotationDegrees != current.RotationDegrees)
            return "Replacement must retain compatible streams, dimensions, frame rate, rotation and all used source ranges.";
        if (MediaLibraryService.HasConflictingPath(project, current, candidate.FilePath))
            return "That file already belongs to another media ID.";
        if (project.Sequences.Any(s => s.MulticamGroups.Any(g =>
            g.AudioMediaId == current.Id || g.Angles.Any(a => a.MediaId == current.Id))))
            return "Multicam replacements require explicit angle re-conform.";
        foreach (var sequence in project.Sequences)
        foreach (var clip in sequence.Clips.Where(c => c.MediaId == current.Id))
        {
            if (HasSourceDependentAnalysis(clip))
                return "Remove source-dependent stabilization, tracked masks and sampled dialogue analysis before replacement.";
            if (clip.TrackIndex < 0 || clip.TrackIndex >= sequence.Tracks.Count ||
                clip.TrackIndex >= sequence.LockedTracks.Length || sequence.LockedTracks[clip.TrackIndex])
                return "Unlock all affected tracks before replacement.";
        }
        return null;
    }
}
