using System.Text;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>File ▸ Import/Export Timeline (OTIO, FCP7 XML, FCPXML and CMX3600 EDL).</summary>
public partial class MainWindow
{
    private const string InterchangeScopeNote =
        "Interchange transfers editorial clips, source ranges, track layout " +
        "and supported dissolves; unsupported effects, grading, animation, " +
        "graphics, complex transitions and mixer processing must be recreated. " +
        "CrypticVideo's native project format remains the full-fidelity source.";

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
                    new FilePickerFileType("Final Cut Pro 7 XML — video/audio tracks (.xml)")
                    {
                        Patterns = new[] { "*.xml", "*.xmeml" }
                    },
                    new FilePickerFileType("Final Cut Pro FCPXML (.fcpxml)")
                    {
                        Patterns = new[] { "*.fcpxml" }
                    },
                    new FilePickerFileType("Linked media AAF — optional adapter (.aaf)")
                    {
                        Patterns = new[] { "*.aaf" }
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
            var extension = Path.GetExtension(path).ToLowerInvariant();
            var format = extension switch
            {
                ".otio" => "OpenTimelineIO",
                ".aaf" => "Linked media AAF",
                ".xml" or ".xmeml" => "Final Cut Pro 7 XML",
                ".edl" => "CMX3600 EDL",
                ".fcpxml" => "Final Cut Pro FCPXML",
                _ => throw new InvalidDataException(
                    "Export timeline as .otio, .xml/.xmeml, .fcpxml, .aaf or .edl.")
            };
            var result = extension switch
            {
                ".xml" or ".xmeml" =>
                    TimelineInterchangeService.ExportFcp7Xml(_project, sequence),
                ".edl" => TimelineInterchangeService.ExportEdl(_project, sequence),
                ".fcpxml" => TimelineInterchangeService.ExportFcpxml(_project, sequence),
                _ => TimelineInterchangeService.ExportOtio(_project, sequence)
            };
            if (extension == ".aaf")
            {
                result = result with { Warnings = result.Warnings.Concat(new[] {
                    "AAF is a linked-media conversion via OTIO; verify source identifiers and track layout in the receiving editor. Embedded essence and retime export are not supported." }).ToArray() };
                await AafInterchangeBridge.ExportAsync(path, result.Text);
            }
            else await AtomicFile.WriteAllTextAsync(path, result.Text,
                encoding: new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var summary = $"Exported {result.EventCount} clip event(s) " +
                $"as {format} to {path}.";
            string? reportPath = null;
            {
                // Always replace the sidecar, including clean exports, so old
                // loss notes cannot be mistaken for the current export.
                // Sidecar makes the loss report available to the receiving
                // editor/operator after the dialog has been dismissed.
                try
                {
                    reportPath = path + ".report.txt";
                    var report = "CrypticVideo timeline interchange report\n" +
                        "Format: " + format + "\n" +
                        "File: " + Path.GetFileName(path) + "\n" +
                        "Events: " + result.EventCount + "\n\n" +
                        string.Join("\n", result.Warnings.Select(w => "- " + w)) +
                        "\n\n" + InterchangeScopeNote + "\n";
                    await AtomicFile.WriteAllTextAsync(reportPath, report,
                        encoding: new UTF8Encoding(false));
                }
                catch (Exception reportError) when (reportError is
                    IOException or UnauthorizedAccessException)
                {
                    reportPath = null;
                    DiagnosticsLog.Write("Could not save interchange report: " +
                        reportError.Message);
                }
            }
            SetStatus(summary + (result.Warnings.Count > 0
                ? $" {result.Warnings.Count} compatibility note(s)." : ""));
            if (result.Warnings.Count > 0)
                await ShowMessageAsync("Timeline compatibility report",
                    summary + "\n\n" +
                    string.Join("\n", result.Warnings.Select(w => "• " + w)) +
                    (reportPath is null ? "" : "\n\nReport: " + reportPath) +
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
            Title = "Import a timeline as a new sequence (OTIO / FCP7 XML / FCPXML / AAF / EDL)",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("OpenTimelineIO (.otio)")
                {
                    Patterns = new[] { "*.otio" }
                },
                new FilePickerFileType("Final Cut Pro 7 XML (.xml, .xmeml)")
                {
                    Patterns = new[] { "*.xml", "*.xmeml" }
                },
                new FilePickerFileType("Final Cut Pro FCPXML (.fcpxml)")
                {
                    Patterns = new[] { "*.fcpxml" }
                },
                new FilePickerFileType("Linked media AAF — optional adapter (.aaf)")
                {
                    Patterns = new[] { "*.aaf" }
                },
                new FilePickerFileType("CMX3600 EDL (.edl)")
                {
                    Patterns = new[] { "*.edl" }
                }
            }
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        await ImportTimelineFileAsync(path);
    }

    private async Task ImportTimelineFileAsync(string path)
    {
        await _importGate.WaitAsync();
        // The shared media library must not retain partially imported
        // source placeholders if parsing, probing or sequence building fails.
        // Track IDs instead of collection positions so unrelated edits are
        // never rolled back accidentally.
        var existingMedia = _project.Media.Select(m => m.Id)
            .ToHashSet(StringComparer.Ordinal);
        var existingSequences = _project.Sequences.Select(s => s.Id)
            .ToHashSet(StringComparer.Ordinal);
        var activeSequenceId = _project.ActiveSequenceId;
        var committed = false;
        try
        {
            CommitEdit();
            if (new FileInfo(path).Length > 64L * 1024 * 1024)
            {
                SetStatus("Timeline import failed: interchange file is larger than 64 MB.");
                return;
            }
            SetStatus($"Reading {Path.GetFileName(path)}…");
            var extension = Path.GetExtension(path).ToLowerInvariant();
            var text = extension == ".aaf" ? await AafInterchangeBridge.ImportAsync(path) :
                await File.ReadAllTextAsync(path);
            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            var plan = extension switch
            {
                ".otio" or ".aaf" => TimelineInterchangeService.ParseOtio(text, directory),
                ".xml" or ".xmeml" => TimelineInterchangeService.ParseFcp7Xml(
                    text, directory, _project.SequenceSettings),
                ".fcpxml" => TimelineInterchangeService.ParseFcpxml(text, directory, _project.SequenceSettings),
                ".edl" => TimelineInterchangeService.ParseEdl(
                    text, directory, _project.SequenceSettings),
                _ => throw new InvalidDataException(
                    "Unsupported timeline format. Choose .otio, .xml/.xmeml, .fcpxml, .aaf or .edl.")
            };
            var warnings = new List<string>(plan.Warnings);
            if (extension == ".aaf") warnings.Add("AAF was converted through OTIO. Verify referenced media, source ranges and omitted audio/video effects.");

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
                        DiagnosticsLog.Write($"Timeline import could not probe {need.Path}: {ex.Message}");
                    }
                    continue;
                }
                var conform = TimelineInterchangeService.FindConformCandidate(need, _project.Media,
                    plan.FrameRate ?? _project.SequenceSettings.FrameRate, out var ambiguous);
                if (conform is not null)
                {
                    media[need.Path] = conform;
                    warnings.Add($"Conformed {Path.GetFileName(need.Path)} to {conform.FilePath} by matching filename, timecode, streams and duration.");
                    continue;
                }
                if (ambiguous) warnings.Add($"Ambiguous conform for {need.Path}; kept offline for manual relinking.");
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
            committed = true;
            var summary = $"Imported “{sequence.Name}” from {Path.GetFileName(path)}: " +
                $"{sequence.Clips.Count} clip(s), {probed} new media file(s).";
            SetStatus(summary + (warnings.Count > 0 ? $" {warnings.Count} note(s)." : ""));
            if (warnings.Count > 0)
                await ShowMessageAsync("Timeline import compatibility report",
                    summary + "\n\n" +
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
            if (!committed)
            {
                foreach (var sequence in _project.Sequences
                    .Where(s => !existingSequences.Contains(s.Id)).ToArray())
                    _project.Sequences.Remove(sequence);
                foreach (var asset in _project.Media
                    .Where(m => !existingMedia.Contains(m.Id)).ToArray())
                    _project.Media.Remove(asset);
                if (_project.Sequences.Any(s => s.Id == activeSequenceId))
                    _project.SelectSequence(activeSequenceId);
                RefreshSequencePicker();
            }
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
