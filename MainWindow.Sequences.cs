using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// One project can own multiple editable timelines. Existing edit/preview
/// services operate on EditorProject's active-sequence facade. Switching
/// timelines swaps collection subscriptions and undo histories without
/// resetting media, inspector docks, proxies or the project itself.
/// </summary>
public partial class MainWindow
{
    private readonly Dictionary<string, TimelineEditHistory> _sequenceHistories =
        new(StringComparer.Ordinal);
    private bool _updatingSequencePicker;

    private sealed record SequencePlacement(string SourceId, int Track);

    private void RefreshSequencePicker()
    {
        if (SequencePicker is null || ActiveSequenceTitle is null) return;
        _updatingSequencePicker = true;
        try
        {
            SequencePicker.ItemsSource = _project.Sequences.ToArray();
            SequencePicker.SelectedItem = _project.ActiveSequence;
            ActiveSequenceTitle.Text = _project.ActiveSequence.Name;
            UpdateSequenceSettingsDisplay();
            UpdateTimelineWindowTitle();
        }
        finally { _updatingSequencePicker = false; }
    }

    private void SequencePicker_SelectionChanged(object? sender,
        SelectionChangedEventArgs e)
    {
        if (_updatingSequencePicker ||
            SequencePicker.SelectedItem is not EditorSequence sequence ||
            sequence.Id == _project.ActiveSequenceId)
            return;
        SwitchToSequence(sequence.Id);
    }

    private void OpenNestedSequence(string id, double sourceTime)
    {
        var source = _project.Sequences.FirstOrDefault(s => s.Id == id);
        if (source is null) return;
        source.PlayheadSeconds = Math.Clamp(sourceTime, 0,
            Math.Max(0, source.DurationSeconds - 1.0 / _project.FrameRate));
        SwitchToSequence(id);
    }

    private void SwitchToSequence(string id)
    {
        if (id == _project.ActiveSequenceId) return;
        if (!_project.Sequences.Any(s => s.Id == id)) return;
        _reframeCancellation?.Cancel();
        CommitEdit();
        CloseMulticamMonitor();
        _ = StopNativeGpuVideoAsync();
        _gpuAdvancedPreparationCancel?.Cancel();
        _ = StopGpuCompositingAsync();
        PausePlayback();
        _seekCancellation?.Cancel();
        _effectRefreshCancellation?.Cancel();
        _project.Clips.CollectionChanged -= ProjectClipsChanged;
        _sequenceHistories[_project.ActiveSequenceId] = _editHistory;

        CancelRenderCachePlanning();
        _renderCache.ResetProject();
        _project.SelectSequence(id);
        RestoreSavedPrerenderRegions();
        RebuildTrackDependentPanels();
        _editHistory = _sequenceHistories.TryGetValue(id, out var history) ?
            history : new TimelineEditHistory();
        _ = TimelineClipIndex.For(_project);
        _project.Clips.CollectionChanged += ProjectClipsChanged;

        _stillCache.Clear();
        _videoScopes?.Reset();
        _lastScopeFrame = -1;
        ResetAudioWorkspaceTelemetry();
        _timelineMediaCache.Clear();
        _pendingEdit = null;
        _effectHistoryTimer.Stop();
        Timeline.ClearSelection();
        TimelineScroll.Offset = new Vector(0, 0);
        Timeline.Refresh();
        RefreshSequencePicker();
        UpdateTimelineViewport();
        UpdateTimecode();
        UpdateInspector();
        RefreshCaptionWorkspace();
        RefreshReviewWorkspace();
        _sourceWindow?.Refresh();
        // Navigation is not a content edit. It still changes the render graph.
        _projectEditState.InvalidateRender();
        RefreshRenderAfterEdit();
        UpdateProjectTitle();
        QueueStillPreview();
        SetStatus($"Editing sequence: {_project.ActiveSequence.Name}. " +
            "Double-click a nested clip to open its source timeline.");
    }

    private async void NewSequence_Click(object? sender, RoutedEventArgs e)
    {
        var proposed = $"Sequence {_project.Sequences.Count + 1:00}";
        // New sequences start from the active sequence's canvas and timebase.
        var result = await PromptSequenceSettingsAsync("New sequence", proposed,
            _project.SequenceSettings, hasClips: false);
        if (result is null) return;
        try
        {
            var created = _project.CreateSequence(result.Name, result.Settings);
            MarkDirty();
            SwitchToSequence(created.Id);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            SetStatus(ex.Message);
        }
    }

    private async void RenameSequence_Click(object? sender, RoutedEventArgs e)
    {
        var sequence = _project.ActiveSequence;
        var newName = await PromptSequenceNameAsync("Rename sequence", sequence.Name);
        if (newName is null || newName == sequence.Name) return;
        sequence.Name = newName;
        RefreshSequencePicker();
        MarkDirty();
        SetStatus($"Renamed sequence to {newName}. Nested references retain their IDs.");
    }

    private async Task<string?> PromptSequenceNameAsync(string title, string initial)
    {
        var dialog = new Window
        {
            Title = title, Width = 440, Height = 200,
            MinWidth = 350, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var entry = new TextBox { Text = initial, MaxLength = 128 };
        var message = new TextBlock
        {
            Text = "Enter a sequence name (1–128 characters).",
            Foreground = Brush.Parse("#B3C4D9"),
            FontSize = 11
        };
        var save = new Button { Content = "OK", MinWidth = 90 };
        var cancel = new Button { Content = "Cancel", MinWidth = 90 };
        save.Click += (_, _) =>
        {
            var proposed = entry.Text?.Trim() ?? "";
            if (proposed.Length is < 1 or > 128)
            {
                message.Text = "Sequence name must contain 1–128 characters.";
                return;
            }
            dialog.Close(proposed);
        };
        cancel.Click += (_, _) => dialog.Close(null);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 14,
            Children =
            {
                entry, message,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 9,
                    Children = { cancel, save }
                }
            }
        };
        return await dialog.ShowDialog<string?>(this);
    }

    private async void NestSequence_Click(object? sender, RoutedEventArgs e)
    {
        var available = _project.Sequences.Where(sequence =>
            _project.CanNest(sequence.Id, _project.ActiveSequenceId) &&
            sequence.DurationSeconds > 0).ToArray();
        if (available.Length == 0)
        {
            SetStatus("Create and edit another sequence before nesting it. " +
                "Recursive sequence references are not allowed.");
            return;
        }

        var result = await PickNestedSequenceAsync(available);
        if (result is null) return;
        var source = _project.Sequences.FirstOrDefault(s => s.Id == result.SourceId);
        if (source is null) return;
        try
        {
            if (!_project.CanNest(source.Id, _project.ActiveSequenceId))
            {
                SetStatus("This nested reference would create a sequence cycle.");
                return;
            }
            BeginEdit();
            var inserted = _project.AddSequenceToTimeline(
                source, result.Track, _project.PlayheadSeconds);
            Timeline.SelectClips(new[] { inserted.Id }, inserted.Id);
            CommitEdit();
            SeekTo(inserted.Start);
            SetStatus($"Nested {source.Name} in {_project.ActiveSequence.Name}. " +
                "Double-click it to edit the source sequence.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            RollbackPendingTimelineEdit();
            SetStatus($"Cannot nest sequence: {ex.Message}");
        }
    }

    private async Task<SequencePlacement?> PickNestedSequenceAsync(
        EditorSequence[] available)
    {
        var dialog = new Window
        {
            Title = "Nest sequence at playhead", Width = 470, Height = 300,
            MinWidth = 390, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var source = new ComboBox
        {
            ItemsSource = available, SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var tracks = Enumerable.Range(0, _project.Tracks.Count).ToArray();
        var labels = tracks.Select(index => _project.Tracks[index].Name).ToArray();
        var track = new ComboBox
        {
            ItemsSource = labels,
            SelectedIndex = Math.Max(0, _project.VideoTrackCount - 1),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var help = new TextBlock
        {
            Text = "The sequence becomes one video clip (and a linked audio " +
                   "clip when it contains audio). Edits to its source update " +
                   "every reference at the next preview/export.",
            TextWrapping = TextWrapping.Wrap, FontSize = 11,
            Foreground = Brush.Parse("#AFC0D8")
        };
        var confirm = new Button { Content = "Insert at playhead" };
        var cancel = new Button { Content = "Cancel" };
        confirm.Click += (_, _) =>
        {
            if (source.SelectedItem is not EditorSequence selected ||
                track.SelectedIndex < 0) return;
            dialog.Close(new SequencePlacement(
                selected.Id, tracks[track.SelectedIndex]));
        };
        cancel.Click += (_, _) => dialog.Close(null);

        var root = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 12,
            Children =
            {
                new TextBlock { Text = "Source sequence" }, source,
                new TextBlock { Text = "Destination track" }, track,
                help,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 10, Children = { cancel, confirm }
                }
            }
        };
        dialog.Content = root;
        return await dialog.ShowDialog<SequencePlacement?>(this);
    }
}
