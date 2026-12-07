using Avalonia.Interactivity;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private readonly SourceEditHistory _sourceHistory = new();
    private bool _applyingSourceReplacement;

    private void UndoSourceEdit_Click(object? sender, RoutedEventArgs e) => ReplaySourceEdit(false);
    private void RedoSourceEdit_Click(object? sender, RoutedEventArgs e) => ReplaySourceEdit(true);

    private void CommitSourceSettings(MediaAsset asset, SourceMediaSettings next, string label)
    {
        if (!_project.Media.Contains(asset) || !SourceMediaSettings.IsValid(next, asset.DurationSeconds,
            asset.HasVideo, asset.HasAudio, asset.AudioChannelLayout))
            throw new InvalidOperationException("Source changed or settings are invalid.");
        var before = asset.SourceSettings;
        if (SourceEditHistory.SameSettings(before, next)) return;
        var changes = new List<SourceCleanupChange>();
        var audioChanged = !SourceProcessingService.SameAudioProcessing(before, next);
        if (audioChanged)
        {
            CommitEdit();
            _dialogueAnalysisCancellation?.Cancel();
            foreach (var sequence in _project.Sequences)
            foreach (var clip in sequence.Clips.Where(c => c.MediaId == asset.Id))
            {
                if (!SourceProcessingService.HasSampledAnalysis(clip.DialogueCleanup)) continue;
                changes.Add(new SourceCleanupChange(sequence.Id, clip.Id, clip.DialogueCleanup,
                    SourceProcessingService.ClearSampledAnalysis(clip.DialogueCleanup)));
            }
        }
        var edit = new SourceEdit(asset, asset, before, next, label, changes);
        ApplySourceSettings(edit, redo: true);
        _sourceHistory.Record(edit);
    }

    private static bool SameCleanup(DialogueCleanupSettings a, DialogueCleanupSettings b) =>
        (a with { NoiseBands = null }) == (b with { NoiseBands = null }) &&
        (ReferenceEquals(a.NoiseBands, b.NoiseBands) ||
            (a.NoiseBands is not null && b.NoiseBands is not null && a.NoiseBands.SequenceEqual(b.NoiseBands)));

    private void ApplySourceSettings(SourceEdit edit, bool redo)
    {
        var asset = edit.BeforeAsset;
        var next = redo ? edit.AfterSettings : edit.BeforeSettings;
        var previous = asset.SourceSettings;
        var audioChanged = !SourceProcessingService.SameAudioProcessing(previous, next);
        var videoChanged = SourceProcessingService.Video(previous.Correction, previous.EffectList) !=
            SourceProcessingService.Video(next.Correction, next.EffectList);
        if (audioChanged || videoChanged)
        {
            PausePlayback();
            CommitEdit();
        }
        if (audioChanged) _dialogueAnalysisCancellation?.Cancel();
        asset.SourceSettings = next;
        if (audioChanged)
        {
            var changes = edit.Cleanup.ToDictionary(c => (c.SequenceId, c.ClipId));
            foreach (var sequence in _project.Sequences)
            foreach (var clip in sequence.Clips.Where(c => c.MediaId == asset.Id))
            {
                if (changes.TryGetValue((sequence.Id, clip.Id), out var change) &&
                    SameCleanup(clip.DialogueCleanup, redo ? change.Before : change.After))
                    clip.DialogueCleanup = redo ? change.After : change.Before;
                // A later timeline edit may have changed a clip independently.
                // Never overwrite it wholesale; only remove incompatible samples.
                clip.DialogueCleanup = SourceProcessingService.EffectiveCleanup(clip.DialogueCleanup, asset);
            }
        }
        if (audioChanged || videoChanged)
        {
            _stillCache.Clear();
            MarkDirty();
            UpdateInspector();
            QueueStillPreview();
        }
        else MarkDocumentDirty();
        RefreshMediaBin();
        _sourceWindow?.RefreshMediaSources();
        SetStatus(edit.Label + (audioChanged ? " — audio analysis refreshed or invalidated." : ""));
    }

    private void CommitSourceReplacement(MediaAsset before, MediaAsset after, MediaSourceFileStamp stamp)
    {
        MediaSourceFileStamp? oldStamp = before.IsMissing ? null : MediaSourceFileStamp.Capture(before.FilePath);
        var edit = new SourceEdit(before, after, before.SourceSettings, after.SourceSettings,
            "Replace source media", Array.Empty<SourceCleanupChange>(), oldStamp, stamp);
        ApplySourceReplacement(edit, redo: true);
        _sourceHistory.Record(edit);
    }

    private void ApplySourceReplacement(SourceEdit edit, bool redo)
    {
        var current = redo ? edit.BeforeAsset : edit.AfterAsset;
        var target = redo ? edit.AfterAsset : edit.BeforeAsset;
        var stamp = redo ? edit.AfterStamp : edit.BeforeStamp;
        if (stamp is { } expected ? !expected.Matches(target.FilePath) : !target.IsMissing)
            throw new InvalidOperationException("Saved source file changed; relink or replace it explicitly.");
        if (SourceReplacementPolicy.Problem(_project, current, target) is { } problem)
            throw new InvalidOperationException(problem);
        // Preserve independent metadata edits made after this replacement.
        target.BinId = current.BinId; target.Tags = current.Tags;
        target.Rating = current.Rating; target.Notes = current.Notes;
        target.ColourInfo = target.ColourInfo with { Override = current.ColourInfo.Override };
        target.SourceSettings = redo ? edit.AfterSettings : edit.BeforeSettings;

        var result = PublishMediaSourceSwitch(current, target, preserveSourceHistory: true);
        var removed = result.RemovedHistory;
        RefreshAfterMediaSourceSwitch();
        _timelineMediaCache.Clear();
        _stillCache.Clear();
        CancelRenderCachePlanning();
        _renderCache.ResetProject();
        RestoreSavedPrerenderRegions();
        if (_mediaList is not null) _mediaList.SelectedItem = target;
        RefreshClipViews();
        QueueStillPreview();
        SetStatus("Source switched: " + target.Name + (removed > 0
            ? $". Removed {removed} incompatible timeline history snapshot(s); other edits retained." : "."));
    }

    // All four workflows use this commit path after workflow-specific probe
    // validation. No async work occurs between final validation and publication.
    private (int RemovedHistory, int InvalidatedAudio) PublishMediaSourceSwitch(
        MediaAsset current, MediaAsset target, bool preserveSourceHistory = false)
    {
        if (MediaSourceTransaction.Problem(_project, current, target) is { } problem)
            throw new InvalidOperationException(problem);
        PausePlayback();
        CommitEdit();
        _maskTrackingCancellation?.Cancel();
        _stabilizationCancellation?.Cancel();
        _dialogueAnalysisCancellation?.Cancel();
        _colourMatchCancellation?.Cancel();
        var changed = MediaSourceTransaction.RecordingChanged(current, target);
        var removed = _sequenceHistories.Values.Append(_editHistory).Distinct()
            .Sum(h => h.PruneForSource(target, changed));
        var unsafeCopies = _clipClipboard.Where(c => !SourceReplacementPolicy.SnapshotCompatible(c, target, changed)).ToArray();
        var unsafeGroups = unsafeCopies.Where(c => c.LinkGroupId.Length > 0)
            .Select(c => c.LinkGroupId).ToHashSet(StringComparer.Ordinal);
        _clipClipboard = _clipClipboard.Where(c => !unsafeCopies.Contains(c) &&
            !unsafeGroups.Contains(c.LinkGroupId)).ToArray();
        if (changed && _attributeClipboard is { } attributes && attributes.Values.MediaId == current.Id)
            _attributeClipboard = attributes.WithoutSourceAnalysis();
        var invalidated = MediaSourceTransaction.InvalidateAudioAnalysis(_project, current, target);
        _applyingSourceReplacement = preserveSourceHistory;
        try { _project.Media[_project.Media.IndexOf(current)] = target; }
        finally { _applyingSourceReplacement = false; }
        if (invalidated > 0) UpdateInspector();
        return (removed, invalidated);
    }

    private static string SourceSwitchNotice(int removed, int invalidated) =>
        (removed > 0 ? $" Removed {removed} incompatible timeline history snapshot(s)." : "") +
        (invalidated > 0 ? $" Cleared sampled dialogue analysis on {invalidated} clip(s); analyse again." : "");

    private void ReplaySourceEdit(bool redo)
    {
        var edit = _sourceHistory.Peek(redo);
        if (edit is null) { SetStatus(redo ? "No source edit to redo." : "No source edit to undo."); return; }
        var current = redo ? edit.BeforeAsset : edit.AfterAsset;
        var expected = redo ? edit.BeforeSettings : edit.AfterSettings;
        if (!_project.Media.Contains(current) || !SourceEditHistory.SameSettings(current.SourceSettings, expected))
        { SetStatus("Source history no longer matches the current asset. No changes applied."); return; }
        try
        {
            if (edit.IsReplacement) ApplySourceReplacement(edit, redo);
            else ApplySourceSettings(edit, redo);
            _sourceHistory.Complete(redo, edit);
            if (!edit.IsReplacement) SetStatus((redo ? "Redid " : "Undid ") + edit.Label + ".");
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Write("Source history replay rejected", ex);
            SetStatus("Source history: " + ex.Message);
        }
    }
}
