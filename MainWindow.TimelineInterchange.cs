using System.Text;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>File ▸ Export Timeline (OTIO / EDL) and File ▸ Import OTIO Timeline.</summary>
public partial class MainWindow
{
    private const string InterchangeScopeNote =
        "Only the edit is exchanged: cuts, gaps, source ranges, constant speed " +
        "changes and markers. Effects, grades, transforms, keyframes, titles and " +
        "transitions are not transferred.";

    private async void ExportTimelineInterchange_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            CommitEdit();
            var sequence = _project.ActiveSequence;
            if (sequence.Clips.Count == 0)
            {
                SetStatus("The active sequence has no clips to export.");
                return;
            }
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export timeline for another editor",
                SuggestedFileName = sequence.Name + ".otio",
                DefaultExtension = "otio",
                ShowOverwritePrompt = true,
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("OpenTimelineIO — every track (.otio)")
                    {
                        Patterns = new[] { "*.otio" }
                    },
                    new FilePickerFileType("CMX3600 EDL — V1 picture track (.edl)")
                    {
                        Patterns = new[] { "*.edl" }
                    }
                }
            });
            var path = file?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) return;
            if (Path.GetExtension(path).Length == 0) path += ".otio";
            var edl = string.Equals(Path.GetExtension(path), ".edl",
                StringComparison.OrdinalIgnoreCase);
            var result = edl
                ? TimelineInterchangeService.ExportEdl(_project, sequence)
                : TimelineInterchangeService.ExportOtio(_project, sequence);
            // EDLs are plain ASCII by convention; OTIO is UTF-8 JSON.
            await AtomicFile.WriteAllTextAsync(path, result.Text,
                encoding: new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var summary = $"Exported {result.EventCount} clip event(s) " +
                $"as {(edl ? "CMX3600 EDL" : "OpenTimelineIO")} to {path}.";
            SetStatus(summary + (result.Warnings.Count > 0
                ? $" {result.Warnings.Count} note(s) — see the export report." : ""));
            if (result.Warnings.Count > 0)
                await ShowMessageAsync("Timeline export notes", summary + "\n\n" +
                    string.Join("\n", result.Warnings.Select(w => "• " + w)) +
                    "\n\n" + InterchangeScopeNote);
        }
        catch (Exception ex)
        {
            SetStatus("Timeline export failed: " + ex.Message);
        }
    }

    private async void ImportTimelineInterchange_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import an OpenTimelineIO timeline as a new sequence",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("OpenTimelineIO (.otio)") { Patterns = new[] { "*.otio" } }
            }
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        await ImportOtioAsync(path);
    }

    private async Task ImportOtioAsync(string path)
    {
        await _importGate.WaitAsync();
        try
        {
            CommitEdit();
            if (new FileInfo(path).Length > 64L * 1024 * 1024)
            {
                SetStatus("Timeline import failed: the OTIO file is larger than 64 MB.");
                return;
            }
            SetStatus($"Reading {Path.GetFileName(path)}…");
            var json = await File.ReadAllTextAsync(path);
            var plan = TimelineInterchangeService.ParseOtio(json,
                Path.GetDirectoryName(Path.GetFullPath(path)));
            var warnings = new List<string>(plan.Warnings);

            // Reuse media already in the project; probe new files; keep
            // offline files as missing media that can be relinked later.
            var media = new Dictionary<string, MediaAsset>(StringComparer.OrdinalIgnoreCase);
            var probed = 0;
            var offline = 0;
            var unusable = 0;
            foreach (var need in TimelineInterchangeService.MediaNeeds(plan))
            {
                if (_closing) return;
                var existing = _project.Media.FirstOrDefault(asset =>
                    SameFile(asset.FilePath, need.Path) ||
                    SameFile(asset.OriginalFilePath, need.Path));
                if (existing is not null)
                {
                    media[need.Path] = existing;
                    continue;
                }
                if (File.Exists(need.Path))
                {
                    if (!AcceptedMediaExtensions.Contains(Path.GetExtension(need.Path)))
                    {
                        unusable++;
                        continue;
                    }
                    try
                    {
                        SetStatus($"Importing {Path.GetFileName(need.Path)}…");
                        var asset = await FfmpegMediaService.ProbeAsync(need.Path);
                        if (_closing) return;
                        asset.BinId = SelectedImportBinId();
                        _project.AddImportedMedia(asset);
                        media[need.Path] = asset;
                        probed++;
                    }
                    catch (Exception ex)
                    {
                        unusable++;
                        DiagnosticsLog.Write($"OTIO import could not probe {need.Path}: {ex.Message}");
                    }
                    continue;
                }
                var placeholder = new MediaAsset
                {
                    FilePath = need.Path,
                    DurationSeconds = Math.Max(1, need.RequiredSeconds),
                    HasVideo = need.OnVideo,
                    HasAudio = need.OnAudio,
                    BinId = SelectedImportBinId()
                };
                _project.Media.Add(placeholder);
                media[need.Path] = placeholder;
                offline++;
            }
            if (unusable > 0)
                warnings.Add($"{unusable} referenced file(s) are not supported media and were skipped.");
            if (offline > 0)
                warnings.Add($"{offline} referenced file(s) were not found and were added as " +
                    "missing media — relink them in the Media panel.");

            var sequence = TimelineInterchangeService.BuildSequences(_project, plan, media,
                _project.SequenceSettings, warnings);
            MarkDirty();
            RefreshSequencePicker();
            SwitchToSequence(sequence.Id);
            var summary = $"Imported “{sequence.Name}” from {Path.GetFileName(path)}: " +
                $"{sequence.Clips.Count} clip(s), {probed} new media file(s).";
            SetStatus(summary + (warnings.Count > 0 ? $" {warnings.Count} note(s)." : ""));
            if (warnings.Count > 0)
                await ShowMessageAsync("Timeline import notes", summary + "\n\n" +
                    string.Join("\n", warnings.Select(w => "• " + w)) +
                    "\n\n" + InterchangeScopeNote);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or
            IOException or UnauthorizedAccessException or ArgumentException)
        {
            SetStatus("Timeline import failed: " + ex.Message);
        }
        finally
        {
            _importGate.Release();
        }

        static bool SameFile(string a, string b)
        {
            if (a.Length == 0 || b.Length == 0) return false;
            try
            {
                return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or
                PathTooLongException)
            {
                return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
