using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private async Task AddExplorerFilesToTimelineAsync(string[] droppedPaths, int track, double start)
    {
        var targetProject = _project;
        var sequenceId = targetProject.ActiveSequenceId;
        if (!targetProject.TrackExists(track)) return;
        var trackId = targetProject.Tracks[track].Id;
        var video = targetProject.IsVideoTrack(track);
        bool SameTarget() => !_closing && ReferenceEquals(_project, targetProject) &&
            targetProject.ActiveSequenceId == sequenceId;
        await _importGate.WaitAsync();
        try
        {
            if (!SameTarget()) return;
            var prepared = new List<MediaAsset>();
            var failures = new List<string>();
            // Probe everything first. No transaction or project mutation
            // spans an await; a user can continue editing during probing.
            foreach (var originalPath in droppedPaths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!SameTarget()) return;
                try
                {
                    var path = Path.GetFullPath(originalPath);
                    if (!File.Exists(path) || !MediaFileTypes.CanPlaceOnTrack(path, video))
                        throw new InvalidOperationException("Unsupported or missing file.");
                    var asset = targetProject.Media.FirstOrDefault(m =>
                        string.Equals(m.FilePath, path, StringComparison.OrdinalIgnoreCase));
                    if (asset is null)
                    {
                        SetStatus($"Reading media: {Path.GetFileName(path)}…");
                        asset = await FfmpegMediaService.ProbeAsync(path);
                        if (!SameTarget()) return;
                        asset.BinId = SelectedImportBinId();
                    }
                    if (asset.IsMissing)
                        throw new InvalidOperationException("Media is offline; relink and verify it before placing it.");
                    if (video ? !asset.HasVideo : !asset.HasAudio)
                        throw new InvalidOperationException("No compatible stream.");
                    prepared.Add(asset);
                }
                catch (Exception ex) when (!UiErrorGuard.IsFatal(ex))
                {
                    failures.Add($"{Path.GetFileName(originalPath)}: {ex.Message}");
                }
            }
            if (!SameTarget()) return;
            track = targetProject.Tracks.FindIndex(t => t.Id == trackId);
            if (track < 0 || targetProject.IsVideoTrack(track) != video ||
                targetProject.LockedTracks[track] ||
                (video && prepared.Any(a => a.HasAudio) &&
                    targetProject.LockedTracks[targetProject.LinkedAudioTrackForVideo(track)]))
            {
                SetStatus("Destination or linked track changed or is locked; nothing placed.");
                return;
            }
            if (prepared.Count == 0)
            {
                SetStatus(failures.Count == 0 ? "No files placed." : failures[0]);
                return;
            }
            // Imports are project-library operations, intentionally retained
            // even when the single timeline placement transaction is undone.
            CommitEdit();
            var imported = 0;
            var assets = new List<MediaAsset>();
            foreach (var candidate in prepared)
            {
                var asset = targetProject.Media.FirstOrDefault(m =>
                    string.Equals(m.FilePath, candidate.FilePath, StringComparison.OrdinalIgnoreCase));
                if (asset is null)
                {
                    asset = candidate;
                    targetProject.AddImportedMedia(asset);
                    imported++;
                }
                if (!asset.IsMissing && (video ? asset.HasVideo : asset.HasAudio)) assets.Add(asset);
                else failures.Add($"{asset.Name}: source changed during probing.");
            }
            PausePlayback();
            var placed = new List<TimelineClip>();
            var time = TimelineEditing.Quantize(targetProject, Math.Max(0, start));
            if (!TryTimelineEdit(() =>
            {
                foreach (var asset in assets)
                {
                    var clip = targetProject.AddLinkedToTimeline(asset, track, time);
                    placed.Add(clip);
                    time = TimelineEditing.Quantize(targetProject, time + clip.Duration);
                }
                if (placed.Count == 0) return false;
                Timeline.SelectClips(placed.Select(c => c.Id), placed[0].Id);
                return true;
            }, out var error))
            {
                SetStatus((error ?? "No files placed.") +
                    (imported > 0 ? $" {imported} imported asset(s) remain in the media bin." : ""));
                return;
            }
            SeekTo(placed[0].Start);
            SetStatus($"Placed {placed.Count} file(s) in one edit; imported {imported} asset(s)." +
                (failures.Count > 0 ? $" {failures.Count} skipped — {failures[0]}" : ""));
        }
        finally { _importGate.Release(); }
    }
}
