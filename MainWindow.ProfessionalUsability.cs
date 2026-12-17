using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Avalonia.Threading;
using Avalonia.Automation;
using CrypticVideo.Controls;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private readonly EditorActivityHistory _editorActivity = new();
    private bool _openingProjectFromPicker;
    private bool _replacingProject;
    private UsabilityPreferences _usability = UsabilityPreferences.Load();
    private Window? _activityWindow;
    private bool _workspaceSavedOnExit;

    private bool SaveUsability(UsabilityPreferences updated)
    {
        try { updated.Save(); _usability = updated; return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            DiagnosticsLog.Write("Could not save usability preferences", ex);
            SetStatus("Could not save usability preferences: " + ex.Message, isError: true);
            return false;
        }
    }

    private void RestoreStartupWorkspace()
    {
        if (_closing || !_usability.RestoreWorkspace || _usability.LastWorkspace is not { } preset) return;
        try { ApplyWorkspaceLayout(preset); }
        catch (Exception ex) when (!UiErrorGuard.IsFatal(ex))
        {
            DiagnosticsLog.Write("Startup workspace restore failed", ex);
            try { ApplyWorkspaceLayout(new WorkspaceLayoutPreset("Safe layout", 310, 360, 390, 64, false, "Editing")); }
            catch (Exception fallback) when (!UiErrorGuard.IsFatal(fallback))
            { DiagnosticsLog.Write("Safe workspace restore failed", fallback); }
            SetStatus("Could not restore the last workspace; startup recovery will continue.", isError: true);
        }
    }

    private void SaveWorkspaceOnExit()
    {
        if (_workspaceSavedOnExit || !_usability.RestoreWorkspace) return;
        _workspaceSavedOnExit = true;
        try
        {
            var layout = CaptureWorkspaceLayout("Last session");
            if (WorkspaceLayouts.Valid(layout)) SaveUsability(_usability with { LastWorkspace = layout });
        }
        catch (Exception ex) when (!UiErrorGuard.IsFatal(ex))
        { DiagnosticsLog.Write("Could not capture last workspace", ex); }
    }

    private string ShortcutHint(string command, string label) =>
        _editingShortcuts.TryGetValue(command, out var gesture) && !string.IsNullOrWhiteSpace(gesture)
            ? label + " (" + gesture + ")" : label + " (no shortcut assigned)";

    private void UpdateProfessionalShortcutHints()
    {
        ToolTip.SetTip(EditingWorkspaceButton, ShortcutHint("WorkspaceEditing", "Editing workspace"));
        ToolTip.SetTip(ColorWorkspaceButton, ShortcutHint("WorkspaceColour", "Colour workspace"));
        ToolTip.SetTip(AudioWorkspaceButton, ShortcutHint("WorkspaceAudio", "Audio workspace"));
        ToolTip.SetTip(EffectsWorkspaceButton, ShortcutHint("WorkspaceEffects", "Effects workspace"));
        ToolTip.SetTip(TimelineWindowToggle, ShortcutHint("ToggleTimelineWindow", "Detach or dock timeline"));
        ToolTip.SetTip(TimelineHeaderDockButton, ShortcutHint("ToggleTimelineWindow", "Detach or dock timeline"));
        ToolTip.SetTip(TimelinePlayButton, ShortcutHint("Play", "Play or pause"));
        ToolTip.SetTip(SnapToggleButton, ShortcutHint("Snap", "Toggle snapping"));
        ToolTip.SetTip(CommandPaletteButton, ShortcutHint("CommandPalette", "Search editor commands"));
        ToolTip.SetTip(WorkspaceDeliverButton, ShortcutHint("Export", "Open delivery workspace"));
        AutomationProperties.SetName(TimelinePlayButton, "Play or pause");
        AutomationProperties.SetName(TimelineHeaderDockButton, "Detach or dock timeline");
        AutomationProperties.SetName(CommandPaletteButton, "Open command palette");
        AutomationProperties.SetName(SequencePicker, "Active sequence");
    }


    private static bool IsLocalKeyboardTarget(object? source, bool includeKeyframes)
    {
        static bool Local(Visual v) => v is TextBox or ComboBox or Slider or NumericUpDown
            or ListBox or TreeView or MenuItem;
        if (source is not Visual visual) return false;
        return Local(visual) || (includeKeyframes && visual is KeyframeDopeSheet) ||
            visual.GetVisualAncestors().Any(v => Local(v) ||
                (includeKeyframes && v is KeyframeDopeSheet));
    }

    private sealed record ReplacementStamp(CrypticVideo.Models.EditorProject Project, string? Path, long Revision);

    private ReplacementStamp CaptureReplacement() => new(_project, _projectPath, _documentRevision);
    private bool ReplacementCurrent(ReplacementStamp stamp) =>
        !_closing && _pendingEdit is null && ReferenceEquals(stamp.Project, _project) &&
        stamp.Path == _projectPath && stamp.Revision == _documentRevision;

    // All destructive replacements use one lease and the same final check,
    // after both IO gates. No await separates the final check and swap.
    private async Task<bool> ReplaceProjectUnderGatesAsync(ReplacementStamp stamp, Action apply)
    {
        await _importGate.WaitAsync();
        try
        {
            await _saveGate.WaitAsync();
            try
            {
                if (!ReplacementCurrent(stamp))
                {
                    if (!_closing) SetStatus("Project changed while preparing replacement; retry after finishing the edit.");
                    return false;
                }
                apply();
                return true;
            }
            finally { _saveGate.Release(); }
        }
        finally { _importGate.Release(); }
    }

    private async Task RunProjectReplacementAsync(Func<ReplacementStamp, Task> replace,
        bool confirm = true, bool requireClean = false)
    {
        if (_replacingProject || _closing) return;
        _replacingProject = true;
        try
        {
            var stamp = confirm ? await ConfirmReplacementAsync() : CaptureReplacement();
            if (stamp is null || !ReplacementCurrent(stamp) ||
                (requireClean && (_dirty || _projectPath is not null))) return;
            await replace(stamp);
        }
        finally { _replacingProject = false; }
    }

    private async Task OpenProjectWithConfirmationAsync(string path)
    {
        if (_openingProjectFromPicker || _closing) return;
        _openingProjectFromPicker = true;
        try { await RunProjectReplacementAsync(stamp => OpenProjectPathAsync(path, stamp)); }
        finally { _openingProjectFromPicker = false; }
    }

    private void RememberRecentProject(string path)
    {
        try { ProfessionalUsability.SaveRecent(new[] { path }.Concat(ProfessionalUsability.LoadRecent())); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { DiagnosticsLog.Write("Could not update recent projects", ex); }
    }

    private sealed record UsabilityChoice(string Label, string Detail, string Id)
    {
        public override string ToString() => string.IsNullOrEmpty(Detail) ? Label : Label + "  —  " + Detail;
    }

    private async Task<UsabilityChoice?> ChooseUsabilityItemAsync(string title, string prompt,
        IReadOnlyList<UsabilityChoice> choices, string action = "Open", bool palette = false)
    {
        var dialog = new Window
        {
            Title = title + " — CrypticVideo", Width = 740, Height = 530,
            MinWidth = 440, MinHeight = 340, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = EditorTheme.Canvas
        };
        var search = new TextBox { Watermark = "Search…" };
        var list = new ListBox();
        var count = new TextBlock { Foreground = EditorTheme.Secondary };
        var run = new Button { Content = action, IsEnabled = false };
        var cancel = new Button { Content = "Cancel" };
        var favorite = new Button { Content = "Toggle favourite", IsVisible = palette, IsEnabled = false };
        var filter = new ComboBox { ItemsSource = new[] { "All commands", "Favourites", "Recently used" }, SelectedIndex = 0, IsVisible = palette };
        AutomationProperties.SetName(search, "Search " + title);
        AutomationProperties.SetName(list, title + " results");
        AutomationProperties.SetName(filter, "Command category");
        void Refresh()
        {
            var selectedId = (list.SelectedItem as UsabilityChoice)?.Id;
            IEnumerable<UsabilityChoice> source = choices;
            if (palette && filter.SelectedIndex == 1)
                source = source.Where(c => _usability.Favorites.Contains(c.Id));
            else if (palette && filter.SelectedIndex == 2)
                source = _usability.RecentCommands.SelectMany(id => choices.Where(c => c.Id == id));
            var filtered = source.Where(c => ProfessionalUsability.Matches(search.Text, c.Label, c.Detail, c.Id))
                .Select(c => palette && _usability.Favorites.Contains(c.Id) ? c with { Label = "★ " + c.Label } : c).ToArray();
            list.ItemsSource = filtered;
            var retained = Array.FindIndex(filtered, c => c.Id == selectedId);
            list.SelectedIndex = retained >= 0 ? retained : filtered.Length > 0 ? 0 : -1;
            count.Text = filtered.Length == 0 ? "No matches." : $"{filtered.Length} result(s)";
            UpdateSelection();
        }
        void Accept()
        {
            if (list.SelectedItem is UsabilityChoice selected) dialog.Close(selected);
        }
        void UpdateSelection()
        {
            run.IsEnabled = list.SelectedItem is UsabilityChoice;
            favorite.IsEnabled = run.IsEnabled;
            favorite.Content = list.SelectedItem is UsabilityChoice c && _usability.Favorites.Contains(c.Id) ? "Remove favourite" : "Add favourite";
        }
        list.SelectionChanged += (_, _) => UpdateSelection();
        filter.SelectionChanged += (_, _) => Refresh();
        favorite.Click += (_, _) =>
        {
            if (list.SelectedItem is UsabilityChoice c && SaveUsability(_usability.ToggleFavorite(c.Id))) Refresh();
        };
        search.TextChanged += (_, _) => Refresh();
        run.Click += (_, _) => Accept();
        cancel.Click += (_, _) => dialog.Close();
        list.DoubleTapped += (_, args) =>
        {
            if (args.Source is Visual v && (v is ListBoxItem || v.GetVisualAncestors().Any(a => a is ListBoxItem))) Accept();
        };
        dialog.AddHandler(InputElement.KeyDownEvent, (_, args) =>
        {
            if (args.Key == Key.Escape) { dialog.Close(); args.Handled = true; }
            else if (args.Key == Key.Enter && (search.IsKeyboardFocusWithin || list.IsKeyboardFocusWithin))
            { Accept(); args.Handled = true; }
            else if (search.IsKeyboardFocusWithin && args.Key == Key.Down && list.ItemCount > 0)
            { list.Focus(); args.Handled = true; }
        }, RoutingStrategies.Tunnel);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(run); buttons.Children.Add(favorite); buttons.Children.Add(cancel);
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*,Auto"),
            RowSpacing = 10, Margin = new Thickness(18) };
        grid.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap });
        Grid.SetRow(search, 1); grid.Children.Add(search);
        Grid.SetRow(filter, 2); grid.Children.Add(filter);
        Grid.SetRow(count, 3); grid.Children.Add(count);
        Grid.SetRow(list, 4); grid.Children.Add(list);
        Grid.SetRow(buttons, 5); grid.Children.Add(buttons);
        dialog.Content = grid;
        Refresh();
        dialog.Opened += (_, _) => search.Focus();
        return await dialog.ShowDialog<UsabilityChoice?>(this);
    }

    private async void RecentProjects_Click(object? sender, RoutedEventArgs e)
    {
        var paths = ProfessionalUsability.LoadRecent();
        var choices = paths.Select(path => new UsabilityChoice(Path.GetFileNameWithoutExtension(path),
            (File.Exists(path) ? "" : "[Missing] ") + path, path)).ToList();
        choices.Add(new("Browse for a project", "Open file picker", "browse"));
        if (paths.Count > 0) choices.Add(new("Clear recent projects", "Remove history only; no files are deleted", "clear"));
        var selected = await ChooseUsabilityItemAsync("Recent projects", "Open a recently saved or opened project.", choices);
        if (selected is null) return;
        if (selected.Id == "browse") { OpenProject_Click(null, new RoutedEventArgs()); return; }
        if (selected.Id == "clear")
        {
            if (await AskAsync("Clear recent projects", "Remove the recent-project history? Project files are not deleted.", "Clear", "Cancel") == "Clear")
            {
                ProfessionalUsability.SaveRecent(Array.Empty<string>());
                SetStatus("Recent project history cleared.");
            }
            return;
        }
        if (!File.Exists(selected.Id))
        {
            await ShowMessageAsync("Project not found", "The project may have moved or its drive is offline. Use Browse to locate it.\n" + selected.Id);
            return;
        }
        await OpenProjectWithConfirmationAsync(selected.Id);
    }

    private async void FindSequence_Click(object? sender, RoutedEventArgs e)
    {
        var project = _project;
        var choices = project.Sequences.Select(s => new UsabilityChoice(s.Name,
            s.Id == project.ActiveSequenceId ? "Active sequence" : $"{s.DurationSeconds:0.##} seconds", s.Id)).ToArray();
        var selected = await ChooseUsabilityItemAsync("Find sequence", "Search timelines in the current project.", choices);
        if (selected is null || !ReferenceEquals(project, _project) || _closing) return;
        if (_pendingEdit is not null && !_effectHistoryTimer.IsEnabled)
        { SetStatus("Finish the active edit before switching sequences."); return; }
        SwitchToSequence(selected.Id);
    }

    private async void CommandPalette_Click(object? sender, RoutedEventArgs e)
    {
        var choices = EditingShortcuts.Commands
            .Where(c => c.Id != "CommandPalette" && !c.Id.StartsWith("TrimMonitor", StringComparison.Ordinal))
            .Select(c => new UsabilityChoice(c.Label,
                _editingShortcuts.TryGetValue(c.Id, out var binding) && !string.IsNullOrWhiteSpace(binding) ? binding : "Unassigned", c.Id))
            .Concat(new[] {
                new UsabilityChoice("Recent projects", "File", "RecentProjects"),
                new UsabilityChoice("Find sequence", "Project navigation", "FindSequence"),
                new UsabilityChoice("Activity and preview status", "Diagnostics", "ActivityStatus"),
                new UsabilityChoice("Workspace layouts", "Options", "WorkspaceLayouts")
            }).ToArray();
        var selected = await ChooseUsabilityItemAsync("Command palette", "Search editor actions by name or shortcut.", choices, "Run", palette: true);
        if (selected is null || _closing) return;
        SaveUsability(_usability.RecordCommand(selected.Id));
        switch (selected.Id)
        {
            case "RecentProjects": RecentProjects_Click(null, new RoutedEventArgs()); break;
            case "FindSequence": FindSequence_Click(null, new RoutedEventArgs()); break;
            case "ActivityStatus": ActivityStatus_Click(null, new RoutedEventArgs()); break;
            case "WorkspaceLayouts": WorkspaceLayouts_Click(null, new RoutedEventArgs()); break;
            default: DispatchShortcut(selected.Id, new RoutedEventArgs()); break;
        }
    }

    private string CurrentCacheSummary()
    {
        if (!_renderCache.Enabled) return "Preview cache: disabled.";
        var manual = _renderCache.ManualStatus;
        var ranges = _renderCache.Ranges;
        var states = string.Join(", ", ranges.GroupBy(r => r.State).Select(g => $"{g.Key}: {g.Count()}"));
        return "Preview cache: enabled. " + (ranges.Count == 0 ? "No planned ranges." : states) +
            (manual.Total > 0 ? $"\nManual pre-render: {manual.Ready}/{manual.Total} ready; {manual.Failed} failed." : "");
    }

    private void ActivityStatus_Click(object? sender, RoutedEventArgs e)
    {
        if (_closing) return;
        if (_activityWindow is { } existing) { existing.Activate(); return; }
        var dialog = new Window { Title = "Live activity and preview status — CrypticVideo",
            Width = 760, Height = 600, MinWidth = 440, MinHeight = 370,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = EditorTheme.Canvas };
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = EditorTheme.Text };
        var errors = new CheckBox { Content = "Errors only" };
        var report = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetName(report, "Editor activity history");
        long shownRevision = -1;
        bool? shownErrors = null;
        void Refresh(bool force = false)
        {
            if (_closing) return;
            var missing = _project.Media.Count(m => m.IsMissing);
            var status = "Preview: " + _previewBackendLabel + "\nTransport: " +
                (_playingRequested ? "Playing" : "Stopped / paused") + "\n" + CurrentCacheSummary() +
                $"\nProject: {(_dirty ? "Unsaved changes" : "Saved / unchanged")} · {missing} missing source(s)";
            if (summary.Text != status) summary.Text = status;
            if (!force && report.IsKeyboardFocusWithin) return;
            if (shownRevision == _editorActivity.Revision && shownErrors == errors.IsChecked) return;
            shownRevision = _editorActivity.Revision;
            shownErrors = errors.IsChecked;
            report.Text = string.Join("\n", _editorActivity.Snapshot()
                .Where(item => errors.IsChecked != true || item.IsError)
                .Select(item => $"{item.Time:HH:mm:ss}  {(item.IsError ? "[Error] " : "")}{item.Message}"));
        }
        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        void AddAction(string label, Action invoke)
        {
            var button = new Button { Content = label, Margin = new Thickness(0, 0, 6, 6) };
            button.Click += (_, _) => { dialog.Close(); if (!_closing) invoke(); };
            actions.Children.Add(button);
        }
        AddAction("Manage pre-renders", () => PreRenderStatus_Click(null, new RoutedEventArgs()));
        AddAction("GPU diagnostics", () => RendererDiagnostics_Click(null, new RoutedEventArgs()));
        AddAction("Resource jobs", () => ResourceMonitor_Click(null, new RoutedEventArgs()));
        AddAction("Validate project", () => ValidateProject_Click(null, new RoutedEventArgs()));
        AddAction("Recovery center", () => RecoveryCenter_Click(null, new RoutedEventArgs()));
        AddAction("Export diagnostics", () => ExportDiagnostics_Click(null, new RoutedEventArgs()));
        var close = new Button { Content = "Close" };
        close.Click += (_, _) => dialog.Close();
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto"), RowSpacing = 10, Margin = new Thickness(16) };
        grid.Children.Add(summary);
        Grid.SetRow(actions, 1); grid.Children.Add(actions);
        Grid.SetRow(errors, 2); grid.Children.Add(errors);
        Grid.SetRow(report, 3); grid.Children.Add(report);
        Grid.SetRow(close, 4); grid.Children.Add(close);
        dialog.Content = grid;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Refresh();
        errors.IsCheckedChanged += (_, _) => Refresh(force: true);
        dialog.Closed += (_, _) =>
        {
            timer.Stop();
            if (ReferenceEquals(_activityWindow, dialog)) _activityWindow = null;
        };
        _activityWindow = dialog;
        Refresh(force: true);
        dialog.Show(this);
        timer.Start();
    }
}
