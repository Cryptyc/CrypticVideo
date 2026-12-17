using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Shared layout policy for the render DAG, native preparation and
/// persistent mixer. A native bed promotes every downstream output/send bus.
/// Promotion depends on routing, not current mute/solo or window contents.</summary>
internal static class NativeSurroundRouting
{
    internal static bool IsTrack(RenderSequence sequence, int track) =>
        sequence.AudioTracks is { } strips && track >= 0 && track < strips.Count &&
        strips[track].Routing?.MasterSpeaker == MixerSpeakerPosition.Source51;

    internal static bool HasTracks(RenderSequence sequence) =>
        sequence.AudioTracks?.Any(s => s.Routing?.MasterSpeaker == MixerSpeakerPosition.Source51) == true;

    internal static HashSet<string> BedBuses(RenderSequence sequence)
    {
        var bank = sequence.MasterAudio?.Buses ?? new MixerBusBank();
        var order = bank.Ordered() ?? throw new InvalidOperationException("Invalid bus routing graph.");
        var bed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in order)
            if (bank.Get(id).MasterSpeaker == MixerSpeakerPosition.Source51) bed.Add(id);
        foreach (var strip in sequence.AudioTracks ?? Array.Empty<AudioTrackSettings>())
            if (strip.Routing is { MasterSpeaker: MixerSpeakerPosition.Source51 } route)
            {
                bed.Add(route.OutputId);
                foreach (var send in route.Sends()) bed.Add(send.DestinationId);
            }
        foreach (var id in order)
            if (bed.Contains(id)) bed.Add(bank.Get(id).OutputBusId);
        bed.Remove("Master");
        return bed;
    }

    internal static bool IsBus(RenderSequence sequence, string id) => BedBuses(sequence).Contains(id);
    internal static string Normalize(RenderClip clip) => clip.NestedSequence is not null
        ? Normalize("5.1") : Normalize(clip.SourceAudioLayout);

    internal static string Normalize(string layout) => layout switch
    {
        "5.1" => "aresample=48000,channelmap=map=FL-FL|FR-FR|FC-FC|LFE-LFE|BL-BL|BR-BR:channel_layout=5.1,",
        "5.1(side)" => "aresample=48000,channelmap=map=FL-FL|FR-FR|FC-FC|LFE-LFE|SL-BL|SR-BR:channel_layout=5.1,",
        "stereo" or "mono" => "aresample=48000,aformat=channel_layouts=stereo," +
            AudioRoutingGraph.SpeakerFilter(MixerSpeakerPosition.FrontStereo) + ",",
        _ => throw new InvalidOperationException("Source51 requires a probed mono, stereo, 5.1 or 5.1(side) source.")
    };

    internal static void Validate(RenderSequence sequence) => Visit(sequence, 0);
    private static void Visit(RenderSequence sequence, int depth)
    {
        if (depth > 32) throw new InvalidOperationException("Nested audio depth exceeds limit.");
        _ = BedBuses(sequence);
        foreach (var clip in TimelinePreviewGraph.ForAudio(sequence).Clips)
        {
            if (!IsTrack(sequence, clip.TrackIndex)) continue;
            var route = sequence.AudioTracks![clip.TrackIndex].Routing!;
            if (route.ChannelMapping != MixerChannelMapping.Stereo || clip.SourceAudioMapping != SourceAudioMapping.Original)
                throw new InvalidOperationException("Source51 requires original channel mapping. Stereo remaps would destroy discrete channels.");
            if (clip.NestedSequence is { } child) Visit(child, depth + 1);
            else _ = Normalize(clip.SourceAudioLayout);
        }
    }
}
