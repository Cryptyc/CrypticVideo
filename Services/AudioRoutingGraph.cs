using System.Text;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Bounded stereo routing DAG. Tracks feed a master or fixed submix,
/// with one optional pre/post-fader auxiliary send. Buses feed master only,
/// so feedback cycles cannot be constructed by edited or loaded projects.</summary>
internal static class AudioRoutingGraph
{
    internal static bool ActiveHere(RenderSequence sequence) =>
        sequence.MasterAudio?.Buses is not null ||
        sequence.AudioTracks?.Any(s => s.Routing is not null && s.Routing != new TrackAudioRouting()) == true;

    internal static bool Active(RenderSequence sequence) => ActiveHere(sequence) ||
        sequence.Clips.Any(c => c.NestedSequence is { } child && Active(child));

    internal static string ChannelFilter(MixerChannelMapping mapping) => mapping switch
    {
        MixerChannelMapping.MonoSum => "aformat=channel_layouts=stereo,pan=stereo|c0=0.5*c0+0.5*c1|c1=0.5*c0+0.5*c1",
        MixerChannelMapping.LeftMono => "aformat=channel_layouts=stereo,pan=stereo|c0=c0|c1=c0",
        MixerChannelMapping.RightMono => "aformat=channel_layouts=stereo,pan=stereo|c0=c1|c1=c1",
        MixerChannelMapping.Swap => "aformat=channel_layouts=stereo,pan=stereo|c0=c1|c1=c0",
        _ => "aformat=channel_layouts=stereo"
    };

    private static string Gain(double db) =>
        "volume=" + ClipEffectFilterBuilder.Number(Math.Pow(10, db / 20));

    internal static int Detector(RenderSequence sequence, int target, IEnumerable<int> available)
    {
        var route = sequence.AudioTracks?[target].Routing;
        var start = sequence.Tracks?.Count(t => t.Kind == TimelineTrackKind.Video) ?? 3;
        var candidates = available.Where(i => i != target && i >= start).ToArray();
        if (!string.IsNullOrEmpty(route?.DetectorTrackId))
            return sequence.Tracks is { } tracks
                ? candidates.FirstOrDefault(i => i < tracks.Count &&
                    tracks[i].Id == route.DetectorTrackId, -1) : -1;
        return candidates.DefaultIfEmpty(-1).Max();
    }

    internal static List<string> Append(StringBuilder output, RenderSequence sequence,
        IReadOnlyDictionary<int, string> rawTracks, string seconds)
    {
        AudioTrackSettings Strip(int i) => sequence.AudioTracks is { } strips &&
            i >= 0 && i < strips.Count ? strips[i] : new();
        TrackAudioRouting Route(int i) => Strip(i).Routing ?? new();
        var bank = sequence.MasterAudio?.Buses ?? new();
        var destinations = Enum.GetValues<MixerDestination>()
            .ToDictionary(d => d, _ => new List<string>());
        var programme = new Dictionary<int, string>();
        void Send(int track, string input)
        {
            var route = Route(track);
            var label = $"[routeSend{track}]";
            output.Append(input + Gain(route.SendGainDb) + label + ";");
            destinations[route.Send].Add(label);
        }

        foreach (var (track, raw) in rawTracks.OrderBy(x => x.Key))
        {
            var route = Route(track);
            var pre = $"[routePre{track}]";
            output.Append(raw + ChannelFilter(route.ChannelMapping) + "," +
                AudioMixerFilterBuilder.TrackInserts(Strip(track)) + pre + ";");
            if (route.SendEnabled && route.PreFader)
            {
                output.Append(pre + $"asplit=2[routeFaderIn{track}][routePreSend{track}];");
                pre = $"[routeFaderIn{track}]";
                Send(track, $"[routePreSend{track}]");
            }
            var post = $"[routePost{track}]";
            output.Append(pre + AudioMixerFilterBuilder.TrackFader(Strip(track),
                sequence.AudioAutomationStart) + post + ";");
            programme[track] = post;
        }

        // Preserve legacy single duck target; explicit detector identity
        // survives reorder. Missing/muted detector means no ducking.
        var audioStart = sequence.Tracks?.Count(t => t.Kind == TimelineTrackKind.Video) ?? 3;
        var target = programme.Keys.Where(i => i >= audioStart && Strip(i).DuckingEnabled)
            .DefaultIfEmpty(-1).Min();
        if (target >= 0)
        {
            var detector = Detector(sequence, target, programme.Keys);
            if (detector >= 0)
            {
                output.Append(programme[detector] +
                    $"asplit=2[routeDetectorProgramme{detector}][routeDetectorTap{detector}];");
                output.Append($"[routeDetectorTap{detector}]apad=pad_dur={seconds}," +
                    $"atrim=duration={seconds},asetpts=PTS-STARTPTS[routeDetector{detector}];");
                output.Append(programme[target] + $"[routeDetector{detector}]" +
                    AudioMixerFilterBuilder.DuckingFilter(Strip(target)) + $"[routeDucked{target}];");
                programme[detector] = $"[routeDetectorProgramme{detector}]";
                programme[target] = $"[routeDucked{target}]";
            }
        }
        foreach (var (track, original) in programme)
        {
            var route = Route(track);
            var signal = original;
            if (route.SendEnabled && !route.PreFader)
            {
                output.Append(signal + $"asplit=2[routeMain{track}][routePostSend{track}];");
                signal = $"[routeMain{track}]";
                Send(track, $"[routePostSend{track}]");
            }
            destinations[route.Output].Add(signal);
        }
        var master = destinations[MixerDestination.Master];
        foreach (var destination in Enum.GetValues<MixerDestination>().Where(d => d != MixerDestination.Master))
        {
            var inputs = destinations[destination];
            if (inputs.Count == 0) continue;
            var bus = bank.Get(destination);
            if (bus.Mute)
            {
                foreach (var input in inputs) output.Append(input + "anullsink;");
                continue;
            }
            foreach (var input in inputs) output.Append(input);
            if (inputs.Count > 1)
                output.Append($"amix=inputs={inputs.Count}:duration=longest:normalize=0,");
            var strip = new AudioTrackSettings(GainDb: bus.GainDb,
                EqLowDb: bus.EqLowDb, EqMidDb: bus.EqMidDb, EqHighDb: bus.EqHighDb,
                CompressorEnabled: bus.CompressorEnabled, CompressorThresholdDb: bus.ThresholdDb,
                CompressorRatio: bus.Ratio);
            var label = $"[routeBus{(int)destination}]";
            output.Append(AudioMixerFilterBuilder.TrackFilters(strip) + label + ";");
            master.Add(label);
        }
        return master;
    }
}
