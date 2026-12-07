using Avalonia.Interactivity;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private IEnumerable<(string Id, TimelineEditHistory History)> TimelineHistories() =>
        _sequenceHistories.Where(p => p.Key != _project.ActiveSequenceId)
            .Select(p => (p.Key,p.Value)).Append((_project.ActiveSequenceId,_editHistory));

    private void ClearProjectRedo()
    {
        foreach (var item in TimelineHistories()) item.History.ClearRedo();
        _sourceHistory.ClearRedo();
    }

    private void TrimProjectHistory()
    {
        const long budget = 128L * 1024 * 1024;
        var histories = TimelineHistories().ToArray();
        // A local budget/prune can otherwise create a hole in the global
        // command order. Withdraw older undo/farther redo from every domain.
        foreach (var redo in new[] { false,true })
        {
            var boundary = _sourceHistory.TakeEviction(redo);
            foreach (var h in histories)
            {
                var order=h.History.TakeEviction(redo);
                if (EditHistoryOrder.Prefer(order,boundary,redo)) boundary=order;
            }
            if (boundary==0) continue;
            foreach (var h in histories) h.History.DiscardBeyond(redo,boundary);
            _sourceHistory.DiscardBeyond(redo,boundary);
        }
        while (histories.Sum(h => h.History.EstimatedBytes) + _sourceHistory.EstimatedBytes > budget)
        {
            // Remove only the farthest entry of a stack; prefer the oldest
            // undo globally, then the farthest redo globally.
            bool redo = !histories.Any(h => h.History.Order(false)>0) && _sourceHistory.Order(false)==0;
            var order = _sourceHistory.OldestOrder(redo);
            TimelineEditHistory? target = null;
            foreach (var h in histories)
            {
                var candidate = h.History.OldestOrder(redo);
                if (candidate > 0 && (order == 0 || (redo ? candidate > order : candidate < order)))
                { order=candidate; target=h.History; }
            }
            if (order == 0) break;
            if (target is null) _sourceHistory.EvictOldest(redo);
            else target.EvictOldest(redo);
        }
    }

    private (string? Id, TimelineEditHistory? History, long Order) NextTimelineHistory(bool redo)
    {
        (string? Id, TimelineEditHistory? History, long Order) best = (null,null,0);
        foreach (var h in TimelineHistories())
        {
            var order = h.History.Order(redo);
            if (EditHistoryOrder.Prefer(order,best.Order,redo)) best=(h.Id,h.History,order);
        }
        return best;
    }

    private void ReplayProjectHistory(bool redo, bool sourceOnly = false)
    {
        CommitEdit();
        var timeline = NextTimelineHistory(redo);
        var sourceOrder = _sourceHistory.Order(redo);
        if (EditHistoryOrder.Prefer(sourceOrder,timeline.Order,redo))
        {
            ReplaySourceEdit(redo);
            return;
        }
        if (sourceOnly)
        {
            SetStatus(sourceOrder == 0 ? "No source history in this direction." :
                "A timeline edit comes first. Use Undo/Redo to preserve project edit order.");
            return;
        }
        if (timeline.History is null || timeline.Id is null)
        { SetStatus(redo ? "Nothing to redo." : "Nothing to undo."); return; }
        if (timeline.Id != _project.ActiveSequenceId) SwitchToSequence(timeline.Id);
        if (!ReferenceEquals(timeline.History,_editHistory))
        { SetStatus("The selected history is no longer available."); return; }
        ReplayTimelineHistory(redo);
    }

    private async void DiscardTimelineUndo_Click(object? sender, RoutedEventArgs e) => await DiscardTimelineHistoryAsync(false);
    private async void DiscardTimelineRedo_Click(object? sender, RoutedEventArgs e) => await DiscardTimelineHistoryAsync(true);

    private async Task DiscardTimelineHistoryAsync(bool redo)
    {
        CommitEdit();
        var project = _project;
        var next = NextTimelineHistory(redo);
        if (next.History is not { } history || history.Peek(redo) is not { } entry)
        { SetStatus("No timeline history in this direction."); return; }
        var name = project.Sequences.FirstOrDefault(s => s.Id == next.Id)?.Name ?? "sequence";
        var answer = await AskAsync("Discard timeline history?",
            $"Discard all undo and redo history for '{name}'? The current timeline and media will not change. " +
            "Full snapshots depend on their neighbours, so skipping one entry is unsafe.",
            "Discard", "Cancel");
        if (answer != "Discard" || !ReferenceEquals(project,_project) ||
            _pendingEdit is not null || !ReferenceEquals(history.Peek(redo),entry) ||
            history.Order(redo) != next.Order) return;
        history.Clear();
        SetStatus("Discarded history for " + name + ". Current project content is unchanged.");
    }

    private string CaptureSaveFingerprint() => ProjectSaveFingerprint.Of(
        ProjectFileService.Capture(_project, _projectPath ?? ProjectFileService.UntitledAutosavePath,
            _swapped, WorkspaceGrid.ColumnDefinitions[0].Width.Value,
            WorkspaceGrid.ColumnDefinitions[4].Width.Value));

    private void ReconcileSavedState()
    {
        if (_projectPath is null || _pendingEdit is not null) return;
        try
        {
            if (_projectEditState.ReconcileSavedFingerprint(CaptureSaveFingerprint()) && _saveGate.CurrentCount > 0)
                RemoveAutosave(_projectPath);
            UpdateProjectTitle();
        }
        catch (Exception ex) when (!UiErrorGuard.IsFatal(ex))
        {
            DiagnosticsLog.Write("Could not compare saved project state",ex);
        }
    }
}
