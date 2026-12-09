using Avalonia.Interactivity;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private IEnumerable<(string Id, TimelineEditHistory History)> TimelineHistories() =>
        _sequenceHistories.Where(p => p.Key != _project.ActiveSequenceId)
            .Select(p => (p.Key,p.Value)).Append((_project.ActiveSequenceId,_editHistory));

    private IEnumerable<IProjectHistory> ProjectHistories() =>
        TimelineHistories().Select(h => (IProjectHistory)h.History).Prepend(_sourceHistory);

    private void ClearProjectRedo() => ProjectHistoryCoordinator.ClearRedo(ProjectHistories());

    private void TrimProjectHistory() =>
        ProjectHistoryCoordinator.Trim(ProjectHistories().ToArray(), 128L * 1024 * 1024);

    private (string? Id, TimelineEditHistory? History, long Order) NextTimelineHistory(bool redo) =>
        ProjectHistoryCoordinator.Next(TimelineHistories().Select(h => ((string?)h.Id, h.History)), redo);

    private void ReplayProjectHistory(bool redo, bool sourceOnly = false)
    {
        CommitEdit();
        var next = ProjectHistoryCoordinator.Next(
            TimelineHistories().Select(h => ((string?)h.Id, (IProjectHistory)h.History))
                .Prepend((null, (IProjectHistory)_sourceHistory)), redo);
        var sourceOrder = _sourceHistory.Order(redo);
        if (ReferenceEquals(next.History, _sourceHistory))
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
        if (next.History is not TimelineEditHistory timeline || next.Id is null)
        { SetStatus(redo ? "Nothing to redo." : "Nothing to undo."); return; }
        if (next.Id != _project.ActiveSequenceId) SwitchToSequence(next.Id);
        if (!ReferenceEquals(timeline,_editHistory))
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
