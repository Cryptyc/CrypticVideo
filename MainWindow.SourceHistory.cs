using Avalonia.Interactivity;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private readonly SourceEditHistory _sourceHistory = new();
    private bool _applyingSourceReplacement;

    private void UndoSourceEdit_Click(object? sender, RoutedEventArgs e) => ReplayProjectHistory(false, sourceOnly: true);
    private void RedoSourceEdit_Click(object? sender, RoutedEventArgs e) => ReplayProjectHistory(true, sourceOnly: true);
    private async void DiscardSourceUndo_Click(object? sender, RoutedEventArgs e) => await DiscardSourceHistoryAsync(false);
    private async void DiscardSourceRedo_Click(object? sender, RoutedEventArgs e) => await DiscardSourceHistoryAsync(true);

    private async Task DiscardSourceHistoryAsync(bool redo)
    {
        var project = _project;
        var entry = _sourceHistory.Peek(redo);
        if (entry is null) { SetStatus(redo ? "No source redo history." : "No source undo history."); return; }
        var answer = await AskAsync("Discard source history?",
            $"Discard undo/redo entries for '{entry.BeforeAsset.Name}' (next: {entry.Label})? " +
            "This removes the dependent history for that source only. Current media, timeline edits and other sources' history are unchanged.",
            "Discard", "Cancel");
        if (answer != "Discard" || !ReferenceEquals(project, _project)) return;
        var count = _sourceHistory.DiscardChain(redo, entry);
        SetStatus(count == 0 ? "Source history changed; nothing discarded." :
            $"Discarded {count} history entry/entries for {entry.BeforeAsset.Name}. Other source edits remain available.");
    }

    private void CommitSourceSettings(MediaAsset asset, SourceMediaSettings next, string label)
    {
        if (_closing || _loadingProject || _replayingEdit || !_project.Media.Contains(asset) || !SourceMediaSettings.IsValid(next, asset.DurationSeconds,
            asset.HasVideo, asset.HasAudio, asset.AudioChannelLayout))
            throw new InvalidOperationException("Source changed or settings are invalid.");
        CommitEdit();
        var before = asset.SourceSettings;
        if (SourceEditHistory.SameSettings(before, next)) return;
        if (before.Transcript != next.Transcript)
        {
            if (next.Transcript is { } t && !TranscriptEditingService.RecordingCurrent(asset, t))
                throw new InvalidOperationException("Source recording changed; analyze again.");
            ProjectFileService.ValidateTranscriptChange(_project, asset, next, _projectPath);
        }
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
        ClearProjectRedo();
        TrimProjectHistory();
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
        if (MediaSourceTransaction.RecordingChanged(before, after))
            after.SourceSettings = after.SourceSettings with { Transcript = null };
        MediaSourceFileStamp? oldStamp = before.IsMissing ? null : MediaSourceFileStamp.Capture(before.FilePath);
        var edit = new SourceEdit(before, after, before.SourceSettings, after.SourceSettings,
            "Replace source media", Array.Empty<SourceCleanupChange>(), oldStamp, stamp);
        ApplySourceReplacement(edit, redo: true);
        _sourceHistory.Record(edit);
        ClearProjectRedo();
        TrimProjectHistory();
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
        if (_mediaList is not null) _mediaList.SelectedItem = target;
        RefreshClipViews();
        QueueStillPreview();
        SetStatus("Source switched: " + target.Name + "." + SourceSwitchNotice(removed, result.InvalidatedAudio) +
            (current.SourceSettings.Transcript is not null && target.SourceSettings.Transcript is null ? " Previous transcript cleared; undo restores it." : ""));
    }

    // All four workflows use this commit path after workflow-specific probe
    // validation. No async work occurs between final validation and publication.
    private (int RemovedHistory, int InvalidatedAudio) PublishMediaSourceSwitch(
        MediaAsset current, MediaAsset target, bool preserveSourceHistory = false)
    {
        if (!preserveSourceHistory && MediaSourceTransaction.RecordingChanged(current, target) && current.SourceSettings.Transcript is not null)
            throw new InvalidOperationException("Clear the source transcript explicitly before conforming or relinking an unverified recording. Verified identical relinks retain it.");
        if (MediaSourceTransaction.Problem(_project, current, target) is { } problem)
            throw new InvalidOperationException(problem);
        PausePlayback();
        CommitEdit();
        _maskTrackingCancellation?.Cancel();
        _stabilizationCancellation?.Cancel();
        _dialogueAnalysisCancellation?.Cancel();
        _colourMatchCancellation?.Cancel();
        var changed = MediaSourceTransaction.RecordingChanged(current, target);
        if (!TimelineInterchangeService.TryRelinkOrigin(current, target, out var sourceOffset))
            throw new InvalidOperationException("Cannot resolve interchange source timecode.");
        var rebased = sourceOffset > 0;
        var protectAudio = MediaSourceTransaction.RequiresEmbeddedAudioProtection(current, target);
        var editorialChange = rebased || protectAudio;
        var removed = _sequenceHistories.Values.Append(_editHistory).Distinct()
            .Sum(h => h.PruneForSource(target, changed, editorialChange));
        var unsafeCopies = _clipClipboard.Where(c => (editorialChange && c.MediaId == current.Id) ||
            !SourceReplacementPolicy.SnapshotCompatible(c, target, changed)).ToArray();
        var unsafeGroups = unsafeCopies.Where(c => c.LinkGroupId.Length > 0)
            .Select(c => c.LinkGroupId).ToHashSet(StringComparer.Ordinal);
        _clipClipboard = _clipClipboard.Where(c => !unsafeCopies.Contains(c) &&
            !unsafeGroups.Contains(c.LinkGroupId)).ToArray();
        if (changed && _attributeClipboard is { } attributes && attributes.Values.MediaId == current.Id)
            _attributeClipboard = attributes.WithoutSourceAnalysis();
        var invalidated = MediaSourceTransaction.InvalidateAudioAnalysis(_project, current, target);
        _applyingSourceReplacement = preserveSourceHistory;
        var affectedClips = editorialChange ? _project.Sequences.SelectMany(s => s.Clips)
            .Where(c => c.MediaId == current.Id && (rebased || MediaSourceTransaction.NeedsEmbeddedAudioSuppression(c, current, target)))
            .Select(c => (Clip: c, Before: c.SourceIn, Suppressed: c.SuppressEmbeddedAudio)).ToArray()
            : Array.Empty<(TimelineClip Clip, double Before, bool Suppressed)>();
        try
        {
            foreach (var entry in affectedClips)
            {
                if (rebased) entry.Clip.SourceIn = Math.Max(0, entry.Before - sourceOffset);
                if (protectAudio && !entry.Clip.IsAudio) entry.Clip.SuppressEmbeddedAudio = true;
            }
            _project.Media[_project.Media.IndexOf(current)] = target;
        }
        catch
        {
            foreach (var entry in affectedClips)
            {
                entry.Clip.SourceIn = entry.Before;
                entry.Clip.SuppressEmbeddedAudio = entry.Suppressed;
            }
            throw;
        }
        finally { _applyingSourceReplacement = false; }
        if (invalidated > 0) UpdateInspector();
        return (removed, invalidated);
    }

    private static string SourceSwitchNotice(int removed, int invalidated) =>
        (removed > 0 ? $" Discarded {removed} timeline history snapshot(s) at the source compatibility boundary; newer contiguous history retained." : "") +
        (invalidated > 0 ? $" Cleared sampled dialogue analysis on {invalidated} clip(s); analyse again." : "");

    private void ReplaySourceEdit(bool redo)
    {
        var edit = _sourceHistory.Peek(redo);
        if (edit is null) { SetStatus(redo ? "No source edit to redo." : "No source edit to undo."); return; }
        var current = redo ? edit.BeforeAsset : edit.AfterAsset;
        var expected = redo ? edit.BeforeSettings : edit.AfterSettings;
        if (!_project.Media.Contains(current) || !SourceEditHistory.SameSettings(current.SourceSettings, expected))
        { SetStatus("Source history no longer matches the current asset. No changes applied. Use Edit > Discard source " + (redo ? "redo" : "undo") + " history to continue with other sources."); return; }
        try
        {
            if (edit.IsReplacement) ApplySourceReplacement(edit, redo);
            else
            {
                var targetSettings = redo ? edit.AfterSettings : edit.BeforeSettings;
                if (targetSettings.Transcript != current.SourceSettings.Transcript)
                    ProjectFileService.ValidateTranscriptChange(_project, current, targetSettings, _projectPath);
                ApplySourceSettings(edit, redo);
            }
            _sourceHistory.Complete(redo, edit);
            TrimProjectHistory();
            ReconcileSavedState();
            if (!edit.IsReplacement) SetStatus((redo ? "Redid " : "Undid ") + edit.Label + ".");
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Write("Source history replay rejected", ex);
            SetStatus("Source history: " + ex.Message + " Retry after resolving the problem, or use Edit > Discard source " + (redo ? "redo" : "undo") + " history.");
        }
    }
}
