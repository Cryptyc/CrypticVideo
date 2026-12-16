using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Explicit discrete native source track, directly to the 5.1 master.
/// Other tracks and submixes keep the existing stereo object-routing graph.
/// No implicit conversion of unknown source layouts or stereo native inserts.</summary>
internal static class NativeSurroundRouting
{
    internal static bool IsTrack(RenderSequence sequence, int track) =>
        sequence.AudioTracks is { } strips && track >= 0 && track < strips.Count &&
        strips[track].Routing?.MasterSpeaker == MixerSpeakerPosition.Source51;

    internal static bool HasTracks(RenderSequence sequence) =>
        sequence.AudioTracks?.Any(s => s.Routing?.MasterSpeaker == MixerSpeakerPosition.Source51) == true;

    private static bool HasNestedTracks(RenderSequence sequence) => HasTracks(sequence) ||
        sequence.Clips.Any(c => c.NestedSequence is { } child && HasNestedTracks(child));

    internal static string Normalize(string layout) => layout switch
    {
        "5.1" => "aresample=48000,channelmap=map=FL-FL|FR-FR|FC-FC|LFE-LFE|BL-BL|BR-BR:channel_layout=5.1,",
        "5.1(side)" => "aresample=48000,channelmap=map=FL-FL|FR-FR|FC-FC|LFE-LFE|SL-BL|SR-BR:channel_layout=5.1,",
        _ => throw new InvalidOperationException("Source51 requires a probed 5.1 or 5.1(side) source.")
    };

    internal static void Validate(RenderSequence sequence)
    {
        var strips = sequence.AudioTracks;
        if (strips is null) return;
        foreach (var clip in TimelinePreviewGraph.ForAudio(sequence).Clips)
        {
            if (!IsTrack(sequence, clip.TrackIndex))
            {
                if (clip.NestedSequence is { } child && HasNestedTracks(child))
                    throw new InvalidOperationException("Nested sequences currently deliver stereo; render the nested 5.1 master to a native source before nesting.");
                continue;
            }
            var strip = strips[clip.TrackIndex];
            var route = strip.Routing!;
            if (route.OutputId != "Master" || route.Sends().Any() ||
                route.ChannelMapping != MixerChannelMapping.Stereo || strip.DuckingEnabled)
                throw new InvalidOperationException("Source51 tracks must feed the master directly, without stereo channel mapping, sends or ducking.");
            if (clip.NestedSequence is not null || clip.SourceAudioMapping != SourceAudioMapping.Original)
                throw new InvalidOperationException("Source51 requires an original discrete source, not nested or remapped stereo audio.");
            _ = Normalize(clip.SourceAudioLayout);
            // The isolated worker negotiates six channels for Source51 inserts.
        }
    }
}
