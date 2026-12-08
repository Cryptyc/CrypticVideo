using CrypticVideo.Models;

namespace CrypticVideo.Services;

// Reusable routing and static mix, independent of media, automation and
// native plug-in instances. Match tracks by section and ordinal only.
internal sealed record MixerConfiguration(int Version,
    TimelineTrackKind[] TrackKinds, AudioTrackSettings[] Strips,
    MasterAudioSettings Master, int[] DetectorIndices)
{
    internal static MixerConfiguration Capture(EditorProject project)
    {
        var strips = project.AudioTracks.Select(s => s with
        {
            GainAutomation = null, PanAutomation = null, Vst3Effects = null
        }).ToArray();
        var ids = strips.Select(s => string.IsNullOrEmpty(s.Routing?.DetectorTrackId)
            ? -1 : project.Tracks.FindIndex(t => t.Id == s.Routing.DetectorTrackId)).ToArray();
        for (int i = 0; i < strips.Length; i++)
            if (strips[i].Routing is { } route)
                strips[i] = strips[i] with { Routing = route with { DetectorTrackId = "" } };
        return new(1, project.Tracks.Select(t => t.Kind).ToArray(), strips,
            project.MasterAudio with { Vst3Effects = null }, ids);
    }

    internal bool ValidFor(EditorProject project) =>
        Version == 1 && TrackKinds is not null && Strips is not null &&
        DetectorIndices is not null && Master is not null &&
        TrackKinds.SequenceEqual(project.Tracks.Select(t => t.Kind)) &&
        Strips.Length == TrackKinds.Length && DetectorIndices.Length == TrackKinds.Length &&
        Strips.All(s => s is not null && s.GainAutomation is null &&
            s.PanAutomation is null && s.Vst3Effects is null &&
            ProjectFileService.ValidAudioStrip(s)) &&
        Master.Vst3Effects is null && ProjectFileService.ValidMasterBus(Master) &&
        DetectorIndices.Select((source, target) => source == -1 ||
            (source >= 0 && source < TrackKinds.Length && source != target &&
             TrackKinds[source] == TimelineTrackKind.Audio &&
             TrackKinds[target] == TimelineTrackKind.Audio)).All(v => v);

    internal (AudioTrackSettings[] Tracks, MasterAudioSettings Master) Resolve(EditorProject project)
    {
        if (!ValidFor(project))
            throw new InvalidDataException("Mixer configuration is invalid or its track layout does not match this sequence.");
        var strips = Strips.Select((s, i) =>
        {
            var existing = project.AudioTracks[i];
            var route = s.Routing ?? new();
            var detector = DetectorIndices[i];
            return s with
            {
                // Applying a static configuration must not discard the
                // sequence's editable automation or native plugin chains.
                GainAutomation = existing.GainAutomation, PanAutomation = existing.PanAutomation,
                Vst3Effects = existing.Vst3Effects,
                Routing = route with { DetectorTrackId = detector < 0 ? "" : project.Tracks[detector].Id }
            };
        }).ToArray();
        return (strips, Master with { Vst3Effects = project.MasterAudio.Vst3Effects });
    }
}
