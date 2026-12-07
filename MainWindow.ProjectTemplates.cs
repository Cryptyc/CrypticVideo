using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private static FilePickerFileType TemplatePickerType() => new("CrypticVideo project template")
    { Patterns = new[] { "*" + ProjectTemplateService.Extension } };

    private async void SaveTemplate_Click(object? sender, RoutedEventArgs e)
    {
        var origin = _project;
        var mode = await AskAsync("Save project template",
            "Layout only keeps named sequences, settings, track layouts, media bins and mixer settings without timeline clips or media. " +
            "Include content also retains the edits and external source references. Review records and pre-render ranges are omitted.",
            "Layout only", "Include content", "Cancel");
        if (mode != "Layout only" && mode != "Include content") return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save independent project template",
            SuggestedFileName = origin.ProjectName + ProjectTemplateService.Extension,
            DefaultExtension = ProjectTemplateService.Extension.TrimStart('.'),
            FileTypeChoices = new[] { TemplatePickerType() }, ShowOverwritePrompt = true
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path) || !ReferenceEquals(origin, _project)) return;
        if (!path.EndsWith(ProjectTemplateService.Extension, StringComparison.OrdinalIgnoreCase))
        {
            path += ProjectTemplateService.Extension;
            if (File.Exists(path) && await AskAsync("Overwrite template?", path, "Overwrite", "Cancel") != "Overwrite") return;
        }
        if (_projectPath is not null && string.Equals(Path.GetFullPath(_projectPath),
                Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
        { SetStatus("Choose a template path distinct from the current project."); return; }
        await _saveGate.WaitAsync();
        try
        {
            if (!ReferenceEquals(origin, _project)) return;
            var captured = ProjectFileService.Capture(origin, path, _swapped,
                WorkspaceGrid.ColumnDefinitions[0].Width.Value,
                WorkspaceGrid.ColumnDefinitions[4].Width.Value);
            ProjectTemplateService.Prepare(captured, mode == "Layout only");
            await ProjectFileService.SaveAsync(captured, path);
            SetStatus("Saved project template: " + path + ". The current project is unchanged.");
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Write("Template save failed", ex);
            await ShowMessageAsync("Template save failed", ex.Message);
        }
        finally { _saveGate.Release(); }
    }

    private async void NewFromTemplate_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Create project from template", AllowMultiple = false,
            FileTypeFilter = new[] { TemplatePickerType() }
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path) ||
            !path.EndsWith(ProjectTemplateService.Extension, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            var data = await ProjectFileService.ReadAsync(path);
            var loaded = ProjectFileService.ToModel(data, path);
            loaded.ProjectName = "Untitled Project";
            if (!await ConfirmReplaceProjectAsync()) return;
            await _importGate.WaitAsync();
            try
            {
                await _saveGate.WaitAsync();
                try
                {
                    if (_dirty) RemoveAutosave(_projectPath);
                    ApplyProject(loaded, null, data.MediaInspectorSwapped,
                        data.LeftDockWidth, data.RightDockWidth, isRecovery: false);
                    MarkDirty();
                    RefreshRecoveryJournal();
                }
                finally { _saveGate.Release(); }
            }
            finally { _importGate.Release(); }
            await ReportLoadRepairsAsync(data, path);
            var missing = loaded.Media.Where(m => m.IsMissing).ToArray();
            if (missing.Length > 0) await ShowMissingMediaWarningAsync(missing);
            SetStatus("Created an untitled project from template. Save to a new project file.");
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Write("Template open failed", ex);
            await ShowMessageAsync("Template open failed", ex.Message);
        }
    }
}
