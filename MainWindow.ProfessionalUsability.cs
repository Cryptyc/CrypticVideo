using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using CrypticVideo.Controls;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private readonly EditorActivityHistory _editorActivity = new();
    private bool _openingProjectFromPicker;

    private static bool IsLocalKeyboardTarget(object? source, bool includeKeyframes)
    {
        static bool Local(Visual v) => v is TextBox or ComboBox or Slider or NumericUpDown
            or ListBox or TreeView or MenuItem;
        if (source is not Visual visual) return false;
        return Local(visual) || (includeKeyframes && visual is KeyframeDopeSheet) ||
            visual.GetVisualAncestors().Any(v => Local(v) ||
                (includeKeyframes && v is KeyframeDopeSheet));
    }

    private async Task OpenProjectWithConfirmationAsync(string path)
    {
        if (_openingProjectFromPicker || _closing) return;
        _openingProjectFromPicker = true;
        try
        {
            if (await ConfirmReplaceProjectAsync()) await OpenProjectPathAsync(path);
        }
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
        IReadOnlyList<UsabilityChoice> choices, string action = "Open")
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
        void Refresh()
        {
            var filtered = choices.Where(c => ProfessionalUsability.Matches(search.Text, c.Label, c.Detail, c.Id)).ToArray();
            list.ItemsSource = filtered;
            list.SelectedIndex = filtered.Length > 0 ? 0 : -1;
            count.Text = filtered.Length == 0 ? "No matches." : $"{filtered.Length} result(s)";
            run.IsEnabled = list.SelectedItem is UsabilityChoice;
        }
        void Accept()
        {
            if (list.SelectedItem is UsabilityChoice selected) dialog.Close(selected);
        }
        list.SelectionChanged += (_, _) => run.IsEnabled = list.SelectedItem is UsabilityChoice;
        search.TextChanged += (_, _) => Refresh();
        run.Click += (_, _) => Accept();
        cancel.Click += (_, _) => dialog.Close();
        list.DoubleTapped += (_, _) => Accept();
        dialog.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape) { dialog.Close(); args.Handled = true; }
            else if (args.Key == Key.Enter && (search.IsFocused || list.IsFocused))
            { Accept(); args.Handled = true; }
            else if (search.IsFocused && args.Key == Key.Down && list.ItemCount > 0)
            { list.Focus(); args.Handled = true; }
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(run); buttons.Children.Add(cancel);
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto"),
            RowSpacing = 10, Margin = new Thickness(18) };
        grid.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap });
        Grid.SetRow(search, 1); grid.Children.Add(search);
        Grid.SetRow(count, 2); grid.Children.Add(count);
        Grid.SetRow(list, 3); grid.Children.Add(list);
        Grid.SetRow(buttons, 4); grid.Children.Add(buttons);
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
        var selected = await ChooseUsabilityItemAsync("Command palette", "Search editor actions by name or shortcut.", choices, "Run");
        if (selected is null || _closing) return;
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

    private async void ActivityStatus_Click(object? sender, RoutedEventArgs e)
    {
        var summary = "Preview: " + _previewBackendLabel + "\n" + CurrentCacheSummary() +
            "\nFor failed renders, open Manage Pre-render Regions or GPU Rendering Diagnostics.";
        var dialog = new Window { Title = "Activity and preview status — CrypticVideo",
            Width = 760, Height = 540, MinWidth = 420, MinHeight = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = EditorTheme.Canvas };
        var report = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            Text = summary + "\n\nRecent editor messages (newest first)\n" +
                string.Join("\n", _editorActivity.Snapshot().Select(item => $"{item.Time:HH:mm:ss}  {item.Message}")) };
        var close = new Button { Content = "Close" };
        close.Click += (_, _) => dialog.Close();
        var grid = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), RowSpacing = 10, Margin = new Thickness(16) };
        grid.Children.Add(report); Grid.SetRow(close, 1); grid.Children.Add(close);
        dialog.Content = grid;
        await dialog.ShowDialog(this);
    }
}
