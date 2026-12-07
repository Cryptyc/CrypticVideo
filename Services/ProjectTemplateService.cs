using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Templates are independent project snapshots. Paths are made
/// portable by the ordinary project serializer relative to the template file.</summary>
internal static class ProjectTemplateService
{
    public const string Extension = ".crypticvideo-template";

    public static void Prepare(ProjectFile captured, bool layoutOnly)
    {
        captured.PlayheadSeconds = 0;
        captured.ProjectName = "Untitled Project";
        foreach (var seq in captured.Sequences)
        {
            seq.PlayheadSeconds = 0;
            seq.ReviewComments.Clear();
            seq.ReviewVersions.Clear();
            seq.ReviewSignoffs.Clear();
            seq.PrerenderRegions?.Clear();
            if (!layoutOnly) continue;
            seq.Clips.Clear();
            seq.Markers.Clear();
            seq.MulticamGroups.Clear();
            seq.AudioTracks = WithoutAutomation(seq.AudioTracks);
            seq.LockedTracks = new bool[seq.Tracks.Count];
        }
        if (!layoutOnly) return;
        captured.Media.Clear();
        captured.Clips.Clear();
        captured.Markers.Clear();
        captured.AudioTracks = WithoutAutomation(captured.AudioTracks);
        captured.LockedTracks = new bool[captured.Tracks.Count];
    }

    private static List<AudioTrackSettings> WithoutAutomation(IEnumerable<AudioTrackSettings> strips) =>
        strips.Select(s => s with { GainAutomation = null, PanAutomation = null }).ToList();
}
