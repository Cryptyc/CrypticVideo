using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Native Explorer file drops go directly from the OS to a chosen timeline
/// track and frame. The Media Bin still imports normally when dropped
/// elsewhere, and the original Media Bin -> Timeline drag remains unchanged.
/// </summary>
public partial class MainWindow
{
    private async Task AddExplorerFilesToTimelineAsync(string[] droppedPaths,
        int track, double start)
    {
        // Capture the project identity before the first await. If the user
        // opens a different project while media is probing, never place the
        // finished result into that other project.
        var targetProject = _project;
        await _importGate.WaitAsync();
        try
        {
            if (_closing || !ReferenceEquals(_project, targetProject)) return;
            if (!targetProject.TrackExists(track) || targetProject.LockedTracks[track])
            {
                SetStatus("Unlock the destination track before dropping media.");
                return;
            }

            var paths = droppedPaths.Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var placed = new List<TimelineClip>();
            var failures = new List<string>();
            var imported = 0;
            var reused = 0;
            var time = TimelineEditing.Quantize(targetProject, Math.Max(0, start));
            var editStarted = false;

            foreach (var originalPath in paths)
            {
                if (_closing || !ReferenceEquals(_project, targetProject)) break;
                string path;
                try
                {
                    path = Path.GetFullPath(originalPath);
                }
                catch (Exception ex)
                {
                    failures.Add($"Invalid path: {ex.Message}");
                    continue;
                }

                if (!File.Exists(path) || !MediaFileTypes.CanPlaceOnTrack(path, targetProject.IsVideoTrack(track)))
                {
                    failures.Add($"{Path.GetFileName(path)}: unsupported file or destination track");
                    continue;
                }

                var asset = targetProject.Media.FirstOrDefault(item =>
                    string.Equals(item.FilePath, path, StringComparison.OrdinalIgnoreCase));
                var existing = asset is not null;
                if (asset is null)
                {
                    try
                    {
                        SetStatus($"Reading media: {Path.GetFileName(path)}…");
                        asset = await FfmpegMediaService.ProbeAsync(path);
                        asset.BinId = SelectedImportBinId();
                    }
                    catch (Exception ex)
                    {
                        failures.Add($"{Path.GetFileName(path)}: {ex.Message}");
                        continue;
                    }
                }

                if (_closing || !ReferenceEquals(_project, targetProject)) break;
                // The selected track and the matching audio track must both
                // remain unlocked. A video with embedded audio creates two
                // linked clips, so never insert only the video half.
                if (targetProject.LockedTracks[track] ||
                    (targetProject.IsVideoTrack(track) && asset.HasAudio &&
                     targetProject.LockedTracks[targetProject.LinkedAudioTrackForVideo(track)]))
                {
                    failures.Add($"{asset.Name}: unlock the destination and linked audio tracks");
                    continue;
                }
                if (targetProject.IsVideoTrack(track) ? !asset.HasVideo : !asset.HasAudio)
                {
                    failures.Add($"{asset.Name}: no compatible video/audio stream for this track");
                    continue;
                }

                try
                {
                    if (!editStarted)
                    {
                        BeginEdit();
                        editStarted = true;
                    }
                    if (!existing)
                    {
                        targetProject.AddImportedMedia(asset);
                        imported++;
                    }
                    else reused++;
                    var clip = targetProject.AddLinkedToTimeline(asset, track, time);
                    placed.Add(clip);
                    time = TimelineEditing.Quantize(targetProject,
                        time + clip.Duration);
                }
                catch (Exception ex)
                {
                    failures.Add($"{asset.Name}: {ex.Message}");
                }
            }

            if (_closing || !ReferenceEquals(_project, targetProject)) return;
            if (placed.Count > 0)
            {
                Timeline.SelectClips(placed.Select(c => c.Id), placed[0].Id);
                CommitEdit();
                SeekTo(placed[0].Start);
            }
            else if (editStarted)
                CommitEdit();

            var summary = placed.Count > 0
                ? $"Placed {placed.Count} file(s) on {targetProject.Tracks[track].Name} at {start:0.00}s"
                : "No files placed on the timeline";
            if (imported > 0) summary += $"; imported {imported} new asset(s)";
            if (reused > 0) summary += $"; reused {reused} existing asset(s)";
            if (failures.Count > 0)
                summary += $"; {failures.Count} skipped — {failures[0]}";
            else summary += ".";
            SetStatus(summary);
        }
        finally
        {
            _importGate.Release();
        }
    }
}
