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
        var project = _project;
        var pendingMedia = new List<MediaAsset>();
        var replacements = new Dictionary<MediaAsset, MediaAsset>();
        var reused = new HashSet<MediaAsset>();
        var addedMedia = new List<MediaAsset>();
        var appliedReplacements = new List<(MediaAsset Old, MediaAsset New)>();
        var addedSequences = new List<EditorSequence>();
        string? restoreActive = null;
        bool committed = false;
        try
        {
            CommitEdit();
            var fallback = project.SequenceSettings;
            if (new FileInfo(path).Length > 64L * 1024 * 1024)
                throw new InvalidDataException("Interchange file is larger than 64 MB.");
            SetStatus($"Reading {Path.GetFileName(path)}…");
            var extension = Path.GetExtension(path).ToLowerInvariant();
            var content = extension == ".aaf" ? await AafInterchangeBridge.ImportAsync(path) :
                await File.ReadAllTextAsync(path);
            if (_closing || !ReferenceEquals(_project, project)) return;
            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            IReadOnlyList<TimelineInterchangeService.ImportPlan> plans = extension switch
            {
                ".otio" or ".aaf" => TimelineInterchangeService.ParseOtioCompositions(content, directory,
                    preserveAafOffline: extension == ".aaf", sourceDocument: Path.GetFullPath(path)),
                ".xml" or ".xmeml" => new[] { TimelineInterchangeService.ParseFcp7Xml(content, directory, fallback) },
                ".fcpxml" => new[] { TimelineInterchangeService.ParseFcpxml(content, directory, fallback) },
                ".edl" => new[] { TimelineInterchangeService.ParseEdl(content, directory, fallback) },
                _ => throw new InvalidDataException("Unsupported timeline format.")
            };
            var warnings = plans.SelectMany(p => p.Warnings).ToList();
            if (extension == ".aaf") warnings.Add("AAF was converted through OTIO. Verify media, source ranges and omitted effects.");
            var media = new Dictionary<string, MediaAsset>(StringComparer.OrdinalIgnoreCase);
            var needs = plans.SelectMany(TimelineInterchangeService.MediaNeeds)
                .GroupBy(n => n.Path, StringComparer.OrdinalIgnoreCase)
                .Select(g => new TimelineInterchangeService.MediaNeed(g.Key,
                    g.Any(n => n.OnVideo), g.Any(n => n.OnAudio), g.Max(n => n.RequiredSeconds),
                    g.Select(n => n.SourceTimecodeSeconds).Distinct().Count() == 1
                        ? g.First().SourceTimecodeSeconds : null,
                    g.Select(n => n.OfflineIdentity).FirstOrDefault(i => i is not null),
                    g.SelectMany(n => n.Requirements ?? Array.Empty<TimelineInterchangeService.SourceRequirement>()).ToArray()))
                .ToArray();
            var rate = plans[0].FrameRate ?? fallback.FrameRate;
            int probed = 0, offline = 0;
            foreach (var need in needs)
            {
                if (_closing || !ReferenceEquals(_project, project)) return;
                var existing = TimelineInterchangeService.UniquePathMatch(project.Media.Where(a =>
                    SameFile(a.FilePath, need.Path) || SameFile(a.OriginalFilePath, need.Path)));
                if (TimelineInterchangeService.HasConflictingDeclaredOrigins(need, rate))
                    throw new InvalidDataException($"Conflicting source timecode origins for {need.Path}. Resolve the source references before importing.");
                var unresolved = need.Requirements?.Any(r => r.UnresolvedTimecode) == true;
                if (unresolved && need.Requirements?.Any(r => !r.UnresolvedTimecode) == true)
                    throw new InvalidDataException("Cannot mix unresolved EDL timecode and file-relative edits for the same source.");
                if (existing is { IsMissing: false } &&
                    TimelineInterchangeService.CoversMediaNeed(existing, need, rate))
                {
                    reused.Add(existing);
                    media[need.Path] = existing;
                    continue;
                }
                // Don't silently choose a different recording if an online
                // exact-path match has inadequate source length or streams.
                if (existing is { IsMissing: false })
                    throw new InvalidDataException($"Existing media has incompatible streams, source timecode or range: {need.Path}. Relink or repair the source first.");
                var oldOffline = existing;
                if (oldOffline is { InterchangeOffline: true } &&
                    (oldOffline.InterchangeUnresolvedTimecode != unresolved ||
                     !TimelineInterchangeService.MatchesDeclaredSourceOrigins(oldOffline, need, rate)))
                    throw new InvalidDataException("The existing placeholder uses a different source time coordinate system; relink it first.");
                if (oldOffline is not null && File.Exists(oldOffline.FilePath))
                    throw new InvalidDataException($"Source {oldOffline.Name} is available but its offline metadata is provisional. Use Media > Relink to verify it before importing.");
                if (need.OfflineIdentity is null && File.Exists(need.Path))
                {
                    if (!AcceptedMediaExtensions.Contains(Path.GetExtension(need.Path)))
                        throw new InvalidDataException($"Unsupported media type: {need.Path}");
                    SetStatus($"Importing {Path.GetFileName(need.Path)}…");
                    var asset = await FfmpegMediaService.ProbeAsync(need.Path);
                    if (_closing || !ReferenceEquals(_project, project)) return;
                    if (!TimelineInterchangeService.CoversMediaNeed(asset, need, rate))
                        throw new InvalidDataException($"Media has incompatible streams, source timecode or range: {need.Path}");
                    // If an existing offline asset is now online, use it only
                    // if its original metadata was sufficient. Otherwise the
                    // user must relink it through the existing relink workflow.
                    if (oldOffline is not null)
                        throw new InvalidDataException($"Existing offline reference is now available: {need.Path}. Relink it in the Media panel before importing.");
                    asset.BinId = SelectedImportBinId();
                    pendingMedia.Add(asset);
                    media[need.Path] = asset;
                    probed++;
                    continue;
                }
                if (oldOffline is not null)
                {
                    reused.Add(oldOffline);
                    if (!oldOffline.InterchangeOffline)
                    {
                        if (!TimelineInterchangeService.CoversMediaNeed(oldOffline, need, rate))
                            throw new InvalidDataException("Previously probed missing source cannot cover the new edits. Relink it first.");
                        media[need.Path] = oldOffline;
                        continue;
                    }
                    var basis = replacements.TryGetValue(oldOffline, out var previous) ? previous : oldOffline;
                    var expanded = basis.ExpandOfflineInterchange(Math.Max(1, need.RequiredSeconds), need.OnVideo, need.OnAudio);
                    replacements[oldOffline] = expanded;
                    foreach (var key in media.Where(kv => kv.Value.Id == oldOffline.Id).Select(kv => kv.Key).ToArray())
                        media[key] = expanded;
                    media[need.Path] = expanded;
                    offline++;
                    continue;
                }
                bool ambiguous = false;
                var conform = need.OfflineIdentity is null
                    ? TimelineInterchangeService.FindConformCandidate(need, project.Media, rate, out ambiguous)
                    : null;
                if (conform is not null)
                {
                    reused.Add(conform);
                    media[need.Path] = conform;
                    warnings.Add($"Conformed {Path.GetFileName(need.Path)} to {conform.FilePath} by filename, timecode, streams and duration.");
                    continue;
                }
                if (ambiguous) warnings.Add($"Ambiguous conform for {need.Path}; kept offline.");
                var placeholder = new MediaAsset
                {
                    FilePath = need.Path, DurationSeconds = Math.Max(1, need.RequiredSeconds),
                    HasVideo = need.OnVideo, HasAudio = need.OnAudio,
                    BinId = SelectedImportBinId(), Notes = need.OfflineIdentity ?? "",
                    InterchangeOffline = true, InterchangeUnresolvedTimecode = unresolved,
                    InterchangeIdentity = need.OfflineIdentity ?? "",
                    SourceTimecode = DeclaredOrigin(need) is { } declaredOrigin
                        ? SequenceTimecode.FormatFrame(SequenceTimecode.FrameAt(declaredOrigin, rate),
                            fallback with { FrameRate = rate, DropFrame = false }) : "",
                    NominalFramesPerSecond = rate.Value
                };
                pendingMedia.Add(placeholder);
                media[need.Path] = placeholder;
                offline++;
            }
            if (_closing || !ReferenceEquals(_project, project)) return;
            // After the last await, verify that reused references are still
            // current. Build into an isolated project, never the live project.
            if (reused.Any(a => !project.Media.Any(m => ReferenceEquals(m, a))))
                throw new InvalidOperationException("Media changed during import; retry against the current project.");
            // Revalidate aliases after asynchronous probes; a newly imported
            // duplicate must not make a formerly unique path ambiguous.
            foreach (var need in needs)
                TimelineInterchangeService.UniquePathMatch(project.Media.Where(a =>
                    SameFile(a.FilePath, need.Path) || SameFile(a.OriginalFilePath, need.Path)));
            var staging = new EditorProject();
            var initial = staging.ActiveSequence;
            var roots = new List<EditorSequence>();
            foreach (var plan in plans)
                roots.Add(TimelineInterchangeService.BuildSequences(staging, plan, media, fallback, warnings));
            var newSequences = staging.Sequences.Where(s => !ReferenceEquals(s, initial)).ToArray();
            if (project.Sequences.Count + newSequences.Length > 128)
                throw new InvalidOperationException("Import would exceed the project's 128-sequence limit.");
            if (pendingMedia.Any(a => project.Media.Any(m => SameFile(m.FilePath, a.FilePath))))
                throw new InvalidOperationException("Media was added during import; retry against the current project.");
            restoreActive = project.ActiveSequenceId;
            // No awaits during publication/rollback. Track actual mutations,
            // not IDs of every object in the project before import started.
            foreach (var pair in replacements)
            {
                var index = project.Media.IndexOf(pair.Key);
                if (index < 0 || !pair.Key.IsMissing)
                    throw new InvalidOperationException("Offline media changed during import.");
                // Copy latest annotations, not the snapshot taken before probing.
                var updated = pair.Key.ExpandOfflineInterchange(pair.Value.DurationSeconds,
                    pair.Value.HasVideo, pair.Value.HasAudio);
                appliedReplacements.Add((pair.Key, updated));
                project.Media[index] = updated;
            }
            foreach (var asset in pendingMedia)
            {
                addedMedia.Add(asset);
                project.Media.Add(asset);
            }
            foreach (var sequence in newSequences)
            {
                addedSequences.Add(sequence);
                project.Sequences.Add(sequence);
            }
            MarkDirty();
            RefreshSequencePicker();
            SwitchToSequence(roots[0].Id);
            committed = true;
            if (offline > 0) warnings.Add($"{offline} referenced file(s) are offline; relink them in the Media panel.");
            var summary = $"Imported {roots.Count} composition(s), {newSequences.Sum(s => s.Clips.Count)} clip(s), {probed} new media file(s).";
            SetStatus(summary + (warnings.Count > 0 ? $" {warnings.Count} note(s)." : ""));
            if (warnings.Count > 0)
                await ShowMessageAsync("Timeline import compatibility report", summary + "\n\n" +
                    string.Join("\n", warnings.Select(w => "• " + w)) + "\n\n" + InterchangeScopeNote);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or
            IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            SetStatus("Timeline import failed: " + ex.Message);
        }
        finally
        {
            try
            {
                if (!committed)
                {
                    foreach (var sequence in addedSequences) project.Sequences.Remove(sequence);
                    foreach (var asset in addedMedia) project.Media.Remove(asset);
                    foreach (var pair in appliedReplacements.AsEnumerable().Reverse())
                    {
                        var index = project.Media.IndexOf(pair.New);
                        if (index >= 0) project.Media[index] = pair.Old;
                    }
                    if (ReferenceEquals(_project, project) && restoreActive is not null)
                    {
                        if (project.Sequences.Any(s => s.Id == restoreActive))
                            project.SelectSequence(restoreActive);
                        RefreshSequencePicker();
                    }
                }
            }
            finally { _importGate.Release(); }
        }

        static double? DeclaredOrigin(TimelineInterchangeService.MediaNeed need) =>
            need.SourceTimecodeSeconds is > 0 ? need.SourceTimecodeSeconds :
            need.Requirements?.Select(r => r.AvailableStart).FirstOrDefault(t => t is > 0);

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
