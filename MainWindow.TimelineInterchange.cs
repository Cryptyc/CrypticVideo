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
            var exportProject = _project;
            var sequence = exportProject.ActiveSequence;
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
            if (_closing || !ReferenceEquals(_project, exportProject) ||
                !exportProject.Sequences.Contains(sequence))
                throw new InvalidOperationException("Project or sequence changed while choosing the export destination.");
            CommitEdit();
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
                    TimelineInterchangeService.ExportFcp7Xml(exportProject, sequence),
                ".edl" => TimelineInterchangeService.ExportEdl(exportProject, sequence),
                ".fcpxml" => TimelineInterchangeService.ExportFcpxml(exportProject, sequence),
                _ => TimelineInterchangeService.ExportOtio(exportProject, sequence)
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
        var probedStamps = new Dictionary<string, MediaSourceFileStamp>(StringComparer.OrdinalIgnoreCase);
        var addedMedia = new List<MediaAsset>();
        var appliedReplacements = new List<(MediaAsset Old, MediaAsset New)>();
        var addedSequences = new List<EditorSequence>();
        string? restoreActive = null;
        bool committed = false;
        bool mediaEventsDetached = false;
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
            // Parsing, graph validation and media-needs aggregation are pure
            // preparation. Keep the dispatcher free while these run.
            var sourceDocument = Path.GetFullPath(path);
            var prepared = await Task.Run(() =>
            {
                IReadOnlyList<TimelineInterchangeService.ImportPlan> parsed = extension switch
                {
                    ".otio" or ".aaf" => TimelineInterchangeService.ParseOtioCompositions(content, directory,
                        preserveAafOffline: extension == ".aaf", sourceDocument: sourceDocument),
                    ".xml" or ".xmeml" => TimelineInterchangeService.ParseFcp7Compositions(content, directory, fallback),
                    ".fcpxml" => new[] { TimelineInterchangeService.ParseFcpxml(content, directory, fallback) },
                    ".edl" => new[] { TimelineInterchangeService.ParseEdl(content, directory, fallback) },
                    _ => throw new InvalidDataException("Unsupported timeline format.")
                };
                var requirements = parsed.SelectMany(TimelineInterchangeService.MediaNeeds)
                    .GroupBy(n => n.Path, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new TimelineInterchangeService.MediaNeed(g.Key,
                        g.Any(n => n.OnVideo), g.Any(n => n.OnAudio), g.Max(n => n.RequiredSeconds),
                        g.Select(n => n.SourceTimecodeSeconds).Distinct().Count() == 1
                            ? g.First().SourceTimecodeSeconds : null,
                        g.Select(n => n.OfflineIdentity).FirstOrDefault(i => i is not null),
                        g.SelectMany(n => n.Requirements ?? Array.Empty<TimelineInterchangeService.SourceRequirement>()).ToArray()))
                    .ToArray();
                return (Plans: parsed, Needs: requirements);
            });
            if (_closing || !ReferenceEquals(_project, project)) return;
            var plans = prepared.Plans;
            var needs = prepared.Needs;
            var warnings = plans.SelectMany(p => p.Warnings).ToList();
            if (extension == ".aaf") warnings.Add("AAF was converted through OTIO. Verify media, source ranges and omitted effects.");
            var media = new Dictionary<string, MediaAsset>(StringComparer.OrdinalIgnoreCase);
            // Index existing media aliases once instead of scanning all
            // project media for every imported path.
            var paths = IndexPaths(project.Media);
            var byName = project.Media.SelectMany(a => new[] { a.FilePath, a.OriginalFilePath }
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(p => (Name: Path.GetFileName(p), Asset: a)))
                .ToLookup(x => x.Name, x => x.Asset, StringComparer.OrdinalIgnoreCase);
            var rate = plans[0].FrameRate ?? fallback.FrameRate;
            int probed = 0, offline = 0;
            foreach (var need in needs)
            {
                if (_closing || !ReferenceEquals(_project, project)) return;
                var existing = TimelineInterchangeService.UniquePathMatch(paths[PathKey(need.Path)].Distinct());
                if (TimelineInterchangeService.HasConflictingDeclaredOrigins(need, rate))
                    throw new InvalidDataException($"Conflicting source timecode origins for {need.Path}. Resolve the source references before importing.");
                var unresolved = need.Requirements?.Any(r => r.UnresolvedTimecode) == true;
                var singleAudioStream = need.Requirements?.Any(r => r.SingleAudioStreamRequired) == true;
                var channelCounts = (need.Requirements ?? Array.Empty<TimelineInterchangeService.SourceRequirement>())
                    .Where(r => r.RequiredAudioChannels.HasValue).Select(r => r.RequiredAudioChannels!.Value).Distinct().Take(2).ToArray();
                if (channelCounts.Length > 1)
                    throw new InvalidDataException("Conflicting declared audio channel counts for " + need.Path);
                int? requiredChannels = channelCounts.Length == 1 ? channelCounts[0] : null;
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
                    var stamp = MediaSourceFileStamp.Capture(need.Path);
                    var asset = await FfmpegMediaService.ProbeAsync(need.Path);
                    if (!stamp.Matches(asset.FilePath))
                        throw new InvalidDataException("Media changed while being probed: " + need.Path);
                    probedStamps.Add(asset.FilePath, stamp);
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
                    var expanded = basis.ExpandOfflineInterchange(Math.Max(1, need.RequiredSeconds), need.OnVideo, need.OnAudio, singleAudioStream, requiredChannels);
                    replacements[oldOffline] = expanded;
                    foreach (var key in media.Where(kv => kv.Value.Id == oldOffline.Id).Select(kv => kv.Key).ToArray())
                        media[key] = expanded;
                    media[need.Path] = expanded;
                    offline++;
                    continue;
                }
                bool ambiguous = false;
                var conform = need.OfflineIdentity is null
                    ? TimelineInterchangeService.FindConformCandidate(need, byName[Path.GetFileName(need.Path)].Distinct(), rate, out ambiguous)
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
                    AudioStreamCount = singleAudioStream ? 1 : null,
                    AudioChannelCount = requiredChannels,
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
            // Legacy media entries need actual stream verification.
            var verifiedCounts = new Dictionary<string, MediaAsset>(StringComparer.Ordinal);
            var verifiedOriginals = new Dictionary<string, MediaAsset>(StringComparer.Ordinal);
            foreach (var need in needs.Where(n => n.Requirements?.Any(r => r.SingleAudioStreamRequired) == true))
            {
                var asset = media[need.Path];
                bool requiresChannels = need.Requirements?.Any(r => r.RequiredAudioChannels.HasValue) == true;
                if (asset.InterchangeOffline || asset.IsMissing ||
                    (asset.AudioStreamCount.HasValue && (!requiresChannels || asset.AudioChannelCount.HasValue))) continue;
                if (!verifiedCounts.TryGetValue(asset.Id, out var verified))
                {
                    var stamp = MediaSourceFileStamp.Capture(asset.FilePath);
                    var probe = await FfmpegMediaService.ProbeAsync(asset.FilePath);
                    if (_closing || !ReferenceEquals(_project, project)) return;
                    if (!stamp.Matches(asset.FilePath) || probe.AudioStreamCount is not { } count ||
                        !TimelineInterchangeService.CoversMediaNeed(probe, need, rate))
                        throw new InvalidDataException("Could not verify FCPXML audio source: " + asset.Name);
                    verified = asset.WithVerifiedAudioStreamCount(count, probe.AudioChannelCount);
                    verifiedCounts.Add(asset.Id, verified);
                    verifiedOriginals.Add(asset.Id, asset);
                    probedStamps[asset.FilePath] = stamp;
                }
                media[need.Path] = verified;
            }
            foreach (var key in media.Keys.ToArray())
                if (verifiedCounts.TryGetValue(media[key].Id, out var verified)) media[key] = verified;
            // Detach every resolved asset before sending sequence building
            // to a worker. The worker never touches the live project.
            var savePath = _projectPath ?? ProjectFileService.UntitledAutosavePath;
            var snapshots = media.Values.Distinct().ToDictionary(a => a, MediaLibraryService.Snapshot);
            var detachedMedia = media.ToDictionary(p => p.Key, p => snapshots[p.Value], StringComparer.OrdinalIgnoreCase);
            SetStatus("Building imported sequences…");
            var built = await Task.Run(() =>
            {
                var staging = new EditorProject();
                var initial = staging.ActiveSequence;
                var roots = new List<EditorSequence>();
                foreach (var plan in plans)
                    roots.Add(TimelineInterchangeService.BuildSequences(staging, plan, detachedMedia, fallback, warnings));
                staging.SelectSequence(roots[0].Id);
                staging.Sequences.Remove(initial);
                foreach (var asset in detachedMedia.Values.GroupBy(a => a.Id).Select(g => g.First()))
                    staging.Media.Add(asset);
                var sequences = staging.Sequences.ToArray();
                ProjectFileService.ValidateInterchangeCounts(sequences.Length, staging.Media.Count,
                    sequences.Sum(s => (long)s.Clips.Count));
                var importedDocument = ProjectFileService.Capture(staging, savePath, false, 310, 290);
                return (Roots: roots, Sequences: sequences, Document: importedDocument);
            });
            if (_closing || !ReferenceEquals(_project, project)) return;
            var roots = built.Roots;
            var newSequences = built.Sequences;
            // Revalidate after the final await. A newly added alias, replaced
            // source or newly ambiguous fallback must not publish stale edits.
            var currentAssets = project.Media.ToHashSet();
            if (reused.Any(a => !currentAssets.Contains(a)))
                throw new InvalidOperationException("Media changed during import; retry against the current project.");
            var currentPaths = IndexPaths(project.Media);
            var currentNames = project.Media.SelectMany(a => new[] { a.FilePath, a.OriginalFilePath }
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(p => (Name: Path.GetFileName(p), Asset: a)))
                .ToLookup(x => x.Name, x => x.Asset, StringComparer.OrdinalIgnoreCase);
            var pendingSet = pendingMedia.ToHashSet();
            foreach (var need in needs)
            {
                var selected = media[need.Path];
                var match = TimelineInterchangeService.UniquePathMatch(currentPaths[PathKey(need.Path)].Distinct());
                if (match is not null && match.Id != selected.Id)
                    throw new InvalidOperationException("Media path changed during import; retry against the current project.");
                if (pendingSet.Contains(selected) && match is not null)
                    throw new InvalidOperationException("Media was added during import; retry against the current project.");
                if (match is null && !pendingSet.Contains(selected))
                {
                    var candidate = TimelineInterchangeService.FindConformCandidate(need,
                        currentNames[Path.GetFileName(need.Path)].Distinct(), rate, out _);
                    if (candidate?.Id != selected.Id)
                        throw new InvalidOperationException("Automatic conform changed during import; retry.");
                }
            }
            ProjectFileService.ValidateInterchangeCounts(project.Sequences.Count + newSequences.Length,
                project.Media.Count + pendingMedia.Count,
                project.Sequences.Sum(s => (long)s.Clips.Count) + newSequences.Sum(s => (long)s.Clips.Count));
            if (_pendingEdit is not null)
                throw new InvalidOperationException("Finish the active timeline edit before publishing the import.");
            if (savePath != (_projectPath ?? ProjectFileService.UntitledAutosavePath))
                throw new InvalidOperationException("Project save location changed during import; retry.");
            var revision = _documentRevision;
            var prospective = ProjectFileService.Capture(project, savePath, _swapped,
                WorkspaceGrid.ColumnDefinitions[0].Width.Value, WorkspaceGrid.ColumnDefinitions[4].Width.Value);
            var addedIds = pendingMedia.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            var expandedIds = replacements.Keys.Select(a => a.Id).Concat(verifiedOriginals.Keys).ToHashSet(StringComparer.Ordinal);
            await Task.Run(() => ProjectFileService.ValidateInterchangeAdmission(prospective,
                built.Document, addedIds, expandedIds));
            if (_closing || !ReferenceEquals(_project, project)) return;
            if (_pendingEdit is not null || revision != _documentRevision ||
                savePath != (_projectPath ?? ProjectFileService.UntitledAutosavePath))
                throw new InvalidOperationException("Project changed during import validation; retry.");
            if (probedStamps.Any(pair => !pair.Value.Matches(pair.Key)))
                throw new InvalidOperationException("A probed media file changed before import publication; retry.");
            restoreActive = project.ActiveSequenceId;
            // The ordinary media-change handler refreshes every view for
            // every individual item. Publish this batch with one refresh.
            project.Media.CollectionChanged -= ProjectMediaChanged;
            mediaEventsDetached = true;
            // No awaits during publication/rollback. Track actual mutations,
            // not IDs of every object in the project before import started.
            foreach (var pair in replacements)
            {
                var index = project.Media.IndexOf(pair.Key);
                if (index < 0 || !pair.Key.IsMissing)
                    throw new InvalidOperationException("Offline media changed during import.");
                // Copy latest annotations, not the snapshot taken before probing.
                var updated = pair.Key.ExpandOfflineInterchange(pair.Value.DurationSeconds,
                    pair.Value.HasVideo, pair.Value.HasAudio, pair.Value.AudioStreamCount == 1, pair.Value.AudioChannelCount);
                appliedReplacements.Add((pair.Key, updated));
                project.Media[index] = updated;
            }
            foreach (var original in verifiedOriginals.Values)
            {
                var index = project.Media.IndexOf(original);
                if (index < 0 || original.IsMissing)
                    throw new InvalidOperationException("Verified source changed during import.");
                var verified = verifiedCounts[original.Id];
                var updated = original.WithVerifiedAudioStreamCount(verified.AudioStreamCount!.Value, verified.AudioChannelCount);
                appliedReplacements.Add((original, updated));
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
            RefreshSequencePicker();
            SwitchToSequence(roots[0].Id);
            committed = true;
            if (appliedReplacements.Count > 0) _dialogueAnalysisCancellation?.Cancel();
            foreach (var pair in appliedReplacements) _sourceHistory.ForgetAsset(pair.Old.Id);
            MarkDirty();
            ResumeMediaEvents();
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
            finally
            {
                try
                {
                    ResumeMediaEvents();
                }
                finally { _importGate.Release(); }
            }
        }

        void ResumeMediaEvents()
        {
            if (!mediaEventsDetached) return;
            mediaEventsDetached = false;
            project.Media.CollectionChanged += ProjectMediaChanged;
            if (!ReferenceEquals(_project, project)) return;
            RefreshMediaBin();
            _sourceWindow?.RefreshMediaSources();
            Timeline.Refresh();
            _proxies.Queue(project.Media);
            if (committed && addedMedia.Count > 0) QueueAutomaticMediaSearch(addedMedia);
        }

        static double? DeclaredOrigin(TimelineInterchangeService.MediaNeed need) =>
            need.SourceTimecodeSeconds is > 0 ? need.SourceTimecodeSeconds :
            need.Requirements?.Select(r => r.AvailableStart).FirstOrDefault(t => t is > 0);

        static string PathKey(string path)
        {
            try { return Path.GetFullPath(path); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            { return path; }
        }

        static ILookup<string, MediaAsset> IndexPaths(IEnumerable<MediaAsset> assets) =>
            assets.SelectMany(a => new[] { a.FilePath, a.OriginalFilePath }
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(p => (Path: PathKey(p), Asset: a)))
                .ToLookup(x => x.Path, x => x.Asset, StringComparer.OrdinalIgnoreCase);
    }
}
