using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private void RefreshRecoveryJournal()
    {
        try
        {
            if (_recoverySession is not null)
                _recoverySession = RecoveryJournal.Update(_recoverySession, _projectPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticsLog.Write("Could not update recovery journal", ex);
        }
    }

    private async Task<(string Path, ProjectFile Document)?> OfferRecoveryFallbackAsync(
        string projectPath, string reason)
    {
        var recoverable = await RecoveryJournal.FirstValidAsync(projectPath);
        if (recoverable is null)
        {
            await ShowMessageAsync("Project could not be restored",
                "The project file was rejected: " + reason + "\n\n" +
                "No valid autosave or backup was available. The original file " +
                "has NOT been modified. Check Recovery Center and diagnostics.");
            return null;
        }
        var source = recoverable.Value.Path;
        var timestamp = File.GetLastWriteTime(source);
        var response = await AskAsync("Recover damaged project",
            "Project validation failed:\n" + reason +
            "\n\nA valid recovery copy exists:\n" + source +
            "\nSaved: " + timestamp.ToString("g") +
            "\n\nRecover it without overwriting the damaged original? " +
            "You'll need to explicitly Save As or Save to keep changes.",
            "Recover", "Cancel");
        return response == "Recover" ? recoverable : null;
    }

    private async Task TryRestoreCrashedSessionAsync()
    {
        if (_recoverySession is null) return;
        IReadOnlyList<RecoverySession> abandoned;
        try { abandoned = RecoveryJournal.Abandoned(_recoverySession.Id); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticsLog.Write("Failed to scan abandoned sessions", ex);
            return;
        }
        foreach (var session in abandoned)
        {
            // Avoid offering recovery while the user is working in this
            // instance, and never restore a journal owned by a live process.
            if (_projectPath is not null || _dirty) return;
            var stamp = CaptureReplacement();
            var recovery = await RecoveryJournal.FirstValidAsync(session.ProjectPath);
            if (!ReplacementCurrent(stamp)) return;
            if (recovery is null)
            {
                DiagnosticsLog.Write("Crash journal has no valid recovery data: " +
                    session.Id);
                RecoveryJournal.Dismiss(session);
                continue;
            }
            var label = session.ProjectPath ?? "Untitled project";
            _handledCrashRecoveryPrompt = true;
            var response = await AskAsync("Restore previous editing session",
                "CrypticVideo found an editor session that did not close normally.\n\n" +
                label + "\nLast activity: " + session.LastSeen.ToLocalTime().ToString("g") +
                "\nRecoverable copy: " + recovery.Value.Path +
                "\n\nRestore a separate editable copy? The original file " +
                "and autosave are preserved until you explicitly save or discard.",
                "Restore", "Later", "Dismiss");
            if (!ReplacementCurrent(stamp) || response == "Later") return;
            if (response == "Dismiss")
            {
                RecoveryJournal.Dismiss(session);
                continue;
            }
            try
            {
                var document = recovery.Value.Document;
                var loaded = ProjectFileService.ToModel(document, recovery.Value.Path);
                if (!await ReplaceProjectUnderGatesAsync(stamp, () =>
                {
                    ApplyProject(loaded, session.ProjectPath, document.MediaInspectorSwapped,
                        document.LeftDockWidth, document.RightDockWidth, true);
                    RefreshRecoveryJournal();
                })) return;
                var repaired = await ReportLoadRepairsAsync(document, recovery.Value.Path);
                var warnings = ProjectIntegrityService.Check(loaded);
                SetStatus("Restored session: " + label + " • " +
                    ProjectIntegrityService.Summarize(warnings) +
                    (repaired ? " • " + RepairSummary(document) : "") +
                    ". Save to keep recovered changes.");
                RecoveryJournal.Dismiss(session);
                var missing = loaded.Media.Where(m => m.IsMissing).ToArray();
                if (missing.Length > 0) await ShowMissingMediaWarningAsync(missing);
                return;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException
                or UnauthorizedAccessException or ArgumentException)
            {
                DiagnosticsLog.Write("Session restore failed", ex);
                await ShowMessageAsync("Session restoration failed", ex.Message);
                // Keep the journal and recovery files available for the user.
                return;
            }
        }
    }

    private async void RecoveryCenter_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var current = _projectPath;
            var source = CaptureReplacement();
            var files = RecoveryJournal.CandidatePaths(current)
                .Where(File.Exists)
                .Select(path => (Path: path, Date: File.GetLastWriteTime(path)))
                .OrderByDescending(item => item.Date).ToArray();
            if (files.Length == 0)
            {
                await ShowMessageAsync("Recovery Center",
                    "No autosave or rotating project snapshots were found " +
                    "for the current project.");
                return;
            }
            var dialog = new Window
            {
                Title = "Recovery Center — CrypticVideo",
                Width = 780, Height = 430, MinWidth = 600,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = Avalonia.Media.Brush.Parse("#171B24")
            };
            var panel = new StackPanel
            {
                Margin = new Avalonia.Thickness(18), Spacing = 11
            };
            panel.Children.Add(new TextBlock
            {
                Text = "RESTORE A PREVIOUS PROJECT VERSION",
                Foreground = Avalonia.Media.Brush.Parse("#E4EEFA"),
                FontSize = 16, FontWeight = Avalonia.Media.FontWeight.SemiBold
            });
            panel.Children.Add(new TextBlock
            {
                Text = "Select an autosave or project backup below. Each version " +
                    "is checked before loading. The original file is never " +
                    "overwritten until you explicitly save your recovery.",
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                Foreground = Avalonia.Media.Brush.Parse("#B4C8DE")
            });
            var picker = new ListBox
            {
                Height = 185,
                ItemsSource = files.Select(item =>
                    $"{item.Date:g}    {Path.GetFileName(item.Path)}").ToArray(),
                SelectedIndex = 0
            };
            panel.Children.Add(picker);
            var message = new TextBlock
            {
                Text = "Versions are stored beside the project to preserve " +
                    "relative media paths.",
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                Foreground = Avalonia.Media.Brush.Parse("#C8D8EF")
            };
            panel.Children.Add(message);
            var actions = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 8, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right
            };
            var cancel = new Button { Content = "Cancel" };
            cancel.Click += (_, _) => dialog.Close("");
            actions.Children.Add(cancel);
            var restore = new Button { Content = "Validate & restore selected" };
            restore.Click += async (_, _) =>
            {
                var i = picker.SelectedIndex;
                if (i < 0 || i >= files.Length) return;
                try
                {
                    var selected = files[i].Path;
                    var data = await ProjectFileService.ReadAsync(selected);
                    ProjectFileService.ToModel(data, selected);
                    dialog.Close(selected);
                }
                catch (Exception ex)
                {
                    DiagnosticsLog.Write("Selected recovery snapshot failed validation", ex);
                    message.Text = "This copy cannot be restored: " + ex.Message +
                        ". Choose an older version.";
                }
            };
            actions.Children.Add(restore);
            panel.Children.Add(actions);
            dialog.Content = panel;
            var path = await dialog.ShowDialog<string>(this);
            if (string.IsNullOrEmpty(path) || !ReplacementCurrent(source)) return;
            await RunProjectReplacementAsync(async stamp =>
            {
                if (!ReferenceEquals(source.Project, stamp.Project) || source.Path != stamp.Path) return;
                var doc = await ProjectFileService.ReadAsync(path);
                var model = ProjectFileService.ToModel(doc, path);
                if (!await ReplaceProjectUnderGatesAsync(stamp, () =>
                {
                    ApplyProject(model, current, doc.MediaInspectorSwapped,
                        doc.LeftDockWidth, doc.RightDockWidth, true);
                    RefreshRecoveryJournal();
                })) return;
                var repaired = await ReportLoadRepairsAsync(doc, path);
                SetStatus("Recovered selected snapshot: " + path +
                    (repaired ? " (" + RepairSummary(doc) + ")" : "") +
                    ". Save to keep these changes.");
            });
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Write("Recovery Center failed", ex);
            await ShowMessageAsync("Recovery Center", ex.Message);
        }
    }

    private async void ValidateProject_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var warnings = ProjectIntegrityService.Check(_project);
            var summary = ProjectIntegrityService.Summarize(warnings);
            DiagnosticsLog.Write("Project integrity check: " + summary);
            var lines = warnings.Take(16).Select(item =>
                $"[{item.Severity}] {item.Location}: {item.Detail}");
            var message = summary + "\n\n" + string.Join("\n\n", lines);
            if (warnings.Count > 16)
                message += $"\n\n…plus {warnings.Count - 16} further issue(s). " +
                    "Use Export diagnostics to see the full report.";
            await ShowMessageAsync("Project integrity report", message);
            SetStatus("Project integrity: " + summary);
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Write("Integrity audit failed", ex);
            await ShowMessageAsync("Integrity check failed", ex.Message);
        }
    }

    private async void ExportDiagnostics_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(
                new FilePickerSaveOptions
                {
                    Title = "Save local diagnostics report",
                    SuggestedFileName = "CrypticVideo-diagnostics.txt",
                    DefaultExtension = "txt",
                    ShowOverwritePrompt = true,
                    FileTypeChoices = new[]
                    {
                        new FilePickerFileType("Text report")
                        {
                            Patterns = new[] { "*.txt" }
                        }
                    }
                });
            var path = file?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) return;
            var issues = ProjectIntegrityService.Check(_project).Select(item =>
                $"[{item.Severity}] {item.Location}: {item.Detail}");
            var report = DiagnosticsLog.Report(_projectPath,
                ProjectFileService.AutosavePath(_projectPath), issues);
            await File.WriteAllTextAsync(path, report, Encoding.UTF8);
            SetStatus("Diagnostics saved locally: " + path +
                " • Review media paths before sharing this report.");
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Write("Diagnostic report export failed", ex);
            await ShowMessageAsync("Diagnostics failed", ex.Message);
        }
    }
}
