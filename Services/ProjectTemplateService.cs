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
            seq.MasterAudio = seq.MasterAudio with { Vst3Effects = WithoutPluginAutomation(seq.MasterAudio.Vst3Effects) };
            seq.LockedTracks = new bool[seq.Tracks.Count];
        }
        if (!layoutOnly) return;
        captured.Media.Clear();
        captured.Clips.Clear();
        captured.Markers.Clear();
        captured.AudioTracks = WithoutAutomation(captured.AudioTracks);
        captured.MasterAudio = captured.MasterAudio with { Vst3Effects = WithoutPluginAutomation(captured.MasterAudio.Vst3Effects) };
        captured.LockedTracks = new bool[captured.Tracks.Count];
    }

    private static List<AudioTrackSettings> WithoutAutomation(IEnumerable<AudioTrackSettings> strips) =>
        strips.Select(s => s with { GainAutomation = null, PanAutomation = null,
            Vst3Effects = WithoutPluginAutomation(s.Vst3Effects) }).ToList();

    private static IReadOnlyList<Vst3EffectInstance>? WithoutPluginAutomation(IReadOnlyList<Vst3EffectInstance>? effects) =>
        effects?.Select(e => e with { Parameters = e.Parameters?.Select(p => p with { Keys = null }).ToArray() }).ToArray();
}
