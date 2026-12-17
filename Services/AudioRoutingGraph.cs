using System.Text;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Bounded stereo/5.1 routing DAG with independent sends and topologically ordered submixes.</summary>
internal static class AudioRoutingGraph
{
    internal static bool ActiveHere(RenderSequence sequence) =>
        sequence.MasterAudio?.Buses is not null ||
        sequence.AudioTracks?.Any(s => s.Routing is { } r &&
            (r.OutputId != "Master" || r.Sends().Any() ||
             r.ChannelMapping != MixerChannelMapping.Stereo ||
             s.DuckingEnabled && !string.IsNullOrEmpty(r.DetectorTrackId))) == true;

    // Compatibility policy is per track, not per sequence. Legacy native
    // chains follow the fader. Only an enabled pre-fader send requires the
    // native chain ahead of that fader, so its tap includes the inserts.
    // Speaker assignments, post sends and unrelated buses never move a chain.
    internal static bool NativeBeforeFader(AudioTrackSettings strip) =>
        strip.Routing?.Sends().Any(s => s.PreFader) == true;

    internal static bool Active(RenderSequence sequence) => ActiveHere(sequence) ||
        sequence.Clips.Any(c => c.NestedSequence is { } child && Active(child));

    // Determine actual programme connectivity in source-to-destination order.
    // Used by offline insert preparation to match streaming: no plug-in
    // worker is created for a bus which has no audible inputs.
    internal static HashSet<string> ConnectedBuses(RenderSequence sequence)
    {
        var bank = sequence.MasterAudio?.Buses ?? new MixerBusBank();
        var order = bank.Ordered() ?? throw new InvalidOperationException("Invalid audio bus routing graph.");
        var connected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var track in TimelinePreviewGraph.ForAudio(sequence).Clips.Select(c => c.TrackIndex).Distinct())
        {
            var route = sequence.AudioTracks is { } strips && track >= 0 && track < strips.Count
                ? strips[track].Routing ?? new TrackAudioRouting() : new TrackAudioRouting();
            connected.Add(route.OutputId);
            foreach (var send in route.Sends()) connected.Add(send.DestinationId);
        }
        foreach (var id in order)
            if (connected.Contains(id) && !bank.Get(id).Mute) connected.Add(bank.Get(id).OutputBusId);
        return connected;
    }

    internal static string ChannelFilter(MixerChannelMapping mapping) => mapping switch
    {
        MixerChannelMapping.MonoSum => "aformat=channel_layouts=stereo,pan=stereo|c0=0.5*c0+0.5*c1|c1=0.5*c0+0.5*c1",
        MixerChannelMapping.LeftMono => "aformat=channel_layouts=stereo,pan=stereo|c0=c0|c1=c0",
        MixerChannelMapping.RightMono => "aformat=channel_layouts=stereo,pan=stereo|c0=c1|c1=c1",
        MixerChannelMapping.Swap => "aformat=channel_layouts=stereo,pan=stereo|c0=c1|c1=c0",
        _ => "aformat=channel_layouts=stereo"
    };

    // 5.1 uses FFmpeg's FL FR FC LFE BL BR order. Mono destinations
    // sum at unity for identical stereo channels; no synthesized LFE.
    internal static string SpeakerFilter(MixerSpeakerPosition speaker, SurroundPanSettings? pan = null)
    {
        if (speaker == MixerSpeakerPosition.Source51) return "aformat=channel_layouts=5.1";
        if (speaker == MixerSpeakerPosition.Pan51)
        {
            var gains = SurroundGains(pan ?? new SurroundPanSettings());
            string Mono(double gain) => ClipEffectFilterBuilder.Number(gain * .5) + "*c0+" + ClipEffectFilterBuilder.Number(gain * .5) + "*c1";
            return "pan=5.1|" + string.Join("|", new[] { "FL", "FR", "FC", "LFE", "BL", "BR" }.Select((name, i) => name + "=" + Mono(gains[i])));
        }
        var (fl, fr, fc, lfe, bl, br) = speaker switch
        {
            MixerSpeakerPosition.Center => ("0*c0","0*c0","0.5*c0+0.5*c1","0*c0","0*c0","0*c0"),
            MixerSpeakerPosition.Lfe => ("0*c0","0*c0","0*c0","0.5*c0+0.5*c1","0*c0","0*c0"),
            MixerSpeakerPosition.SurroundStereo => ("0*c0","0*c0","0*c0","0*c0","c0","c1"),
            MixerSpeakerPosition.FrontLeft => ("0.5*c0+0.5*c1","0*c0","0*c0","0*c0","0*c0","0*c0"),
            MixerSpeakerPosition.FrontRight => ("0*c0","0.5*c0+0.5*c1","0*c0","0*c0","0*c0","0*c0"),
            MixerSpeakerPosition.SurroundLeft => ("0*c0","0*c0","0*c0","0*c0","0.5*c0+0.5*c1","0*c0"),
            MixerSpeakerPosition.SurroundRight => ("0*c0","0*c0","0*c0","0*c0","0*c0","0.5*c0+0.5*c1"),
            _ => ("c0","c1","0*c0","0*c0","0*c0","0*c0")
        };
        return $"pan=5.1|FL={fl}|FR={fr}|FC={fc}|LFE={lfe}|BL={bl}|BR={br}";
    }

    // Equal-power front/rear and left/right interpolation. Front centre
    // takes a fraction of front energy; LFE remains independent.
    internal static double[] SurroundGains(SurroundPanSettings pan)
    {
        if (!SurroundPanSettings.Valid(pan)) throw new ArgumentException("Invalid surround pan.");
        var left = Math.Cos((pan.X + 1) * Math.PI / 4);
        var right = Math.Sin((pan.X + 1) * Math.PI / 4);
        var front = Math.Cos((pan.Y + 1) * Math.PI / 4);
        var rear = Math.Sin((pan.Y + 1) * Math.PI / 4);
        var center = pan.CenterFocus * (1 - Math.Abs(pan.X));
        var frontSides = front * Math.Sqrt(1 - center);
        return new[] { frontSides * left, frontSides * right, front * Math.Sqrt(center),
            pan.LfeSend, rear * left, rear * right };
    }

    private static string Gain(double db) =>
        "volume=" + ClipEffectFilterBuilder.Number(Math.Pow(10, db / 20));

    internal static int Detector(RenderSequence sequence, int target, IEnumerable<int> available)
    {
        var route = sequence.AudioTracks is { } strips && target >= 0 && target < strips.Count
            ? strips[target].Routing : null;
        var start = sequence.Tracks?.Count(t => t.Kind == TimelineTrackKind.Video) ?? 3;
        var candidates = available.Where(i => i != target && i >= start &&
            i < (sequence.OriginalAudioStripCount ?? sequence.Tracks?.Count ?? int.MaxValue)).ToArray();
        if (!string.IsNullOrEmpty(route?.DetectorTrackId))
            return sequence.Tracks is { } tracks
                ? candidates.FirstOrDefault(i => i < tracks.Count &&
                    tracks[i].Id == route.DetectorTrackId, -1) : -1;
        return candidates.DefaultIfEmpty(-1).Max();
    }

    internal static List<string> Append(StringBuilder output, RenderSequence sequence,
        IReadOnlyDictionary<int, string> rawTracks, string seconds, bool surround = false)
    {
        AudioTrackSettings Strip(int i) => sequence.AudioTracks is { } strips &&
            i >= 0 && i < strips.Count ? strips[i] : new();
        TrackAudioRouting Route(int i) => Strip(i).Routing ?? new();
        var bank = sequence.MasterAudio?.Buses ?? new();
        var order = bank.Ordered() ?? throw new InvalidOperationException("Invalid audio bus routing graph.");
        var destinations = bank.Ids().Prepend("Master").ToDictionary(d => d, _ => new List<string>());
        var programme = new Dictionary<int, string>();
        var tap = new List<string>();
        var tapping = sequence.RoutingTap is not null || sequence.RoutingTrackTap.HasValue;
        bool wetTap = sequence.RoutingTap is { } tapId && sequence.RoutingTapPostFader &&
            sequence.PreparedBusTracks?.ContainsKey(tapId) == true;
        var bed = surround ? NativeSurroundRouting.BedBuses(sequence) : new HashSet<string>();
        bool BedDestination(string destination) => surround && (destination == "Master" || bed.Contains(destination));
        void Deliver(string destination, string signal, MixerSpeakerPosition speaker, string label, SurroundPanSettings? pan, bool native)
        {
            if (BedDestination(destination) && !native)
            {
                output.Append(signal + SpeakerFilter(speaker == MixerSpeakerPosition.Source51 ? MixerSpeakerPosition.FrontStereo : speaker, pan) + label + ";");
                signal = label;
            }
            if (native && !BedDestination(destination))
                throw new InvalidOperationException("Native bed routed into a stereo destination.");
            destinations[destination].Add(signal);
        }
        string SplitSends(int track, string signal, bool pre)
        {
            var sends = Route(track).Sends().Where(s => s.PreFader == pre).ToArray();
            if (sends.Length == 0) return signal;
            var main = pre ? $"[routeFaderIn{track}]" : $"[routeMain{track}]";
            var prefix = pre ? "routePreSend" : "routePostSend";
            output.Append(signal + $"asplit={sends.Length + 1}" + main);
            for (var i = 0; i < sends.Length; i++) output.Append($"[{prefix}{track}_{i}]");
            output.Append(';');
            for (var i = 0; i < sends.Length; i++)
            {
                var label = $"[routeSend{track}_{(pre ? 0 : 1)}_{i}]";
                output.Append($"[{prefix}{track}_{i}]" + Gain(sends[i].GainDb) + label + ";");
                Deliver(sends[i].DestinationId, label, Route(track).MasterSpeaker, label.Insert(label.Length - 1, "Bed"), Route(track).SurroundPan,
                    surround && NativeSurroundRouting.IsTrack(sequence, track));
            }
            return main;
        }

        foreach (var (track, raw) in rawTracks.OrderBy(x => x.Key))
        {
            var route = Route(track);
            var native = surround && NativeSurroundRouting.IsTrack(sequence, track);
            var pre = $"[routePre{track}]";
            output.Append(raw + $"apad=pad_dur={seconds},atrim=duration={seconds},asetpts=PTS-STARTPTS," +
                (native ? "aformat=channel_layouts=5.1" : ChannelFilter(route.ChannelMapping)) + "," +
                AudioMixerFilterBuilder.TrackInserts(Strip(track)) + pre + ";");
            pre = SplitSends(track, pre, true);
            var post = $"[routePost{track}]";
            output.Append(pre + AudioMixerFilterBuilder.TrackFader(Strip(track),
                sequence.AudioAutomationStart, native ? 6 : 2) + post + ";");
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
                    $"atrim=duration={seconds},asetpts=PTS-STARTPTS,aformat=channel_layouts=stereo[routeDetector{detector}];");
                output.Append(programme[target] + $"[routeDetector{detector}]" +
                    AudioMixerFilterBuilder.DuckingFilter(Strip(target)) + $"[routeDucked{target}];");
                programme[detector] = $"[routeDetectorProgramme{detector}]";
                programme[target] = $"[routeDucked{target}]";
            }
        }
        foreach (var (track, original) in programme)
        {
            var route = Route(track);
            var signal = SplitSends(track, original, false);
            if (sequence.RoutingTrackTap == track ||
                wetTap && sequence.PreparedBusTracks![sequence.RoutingTap!] == track)
                tap.Add(signal);
            else Deliver(route.OutputId, signal, route.MasterSpeaker, $"[routeSpeakerTrack{track}]", route.SurroundPan,
                surround && NativeSurroundRouting.IsTrack(sequence, track));
        }

        var master = destinations["Master"];
        var busIds = bank.Ids().ToArray();
        foreach (var destination in order)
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
            var index = Array.IndexOf(busIds, destination) + 1;
            var label = $"[routeBus{index}]";
            // An offline VST insert tap is before the bus fader. The wet
            // replacement is injected downstream, not fed back into this bus.
            if (sequence.RoutingTap == destination && !wetTap)
            {
                output.Append((sequence.RoutingTapPostFader ? AudioMixerFilterBuilder.TrackFilters(strip) :
                    AudioMixerFilterBuilder.TrackInserts(strip)) + label + ";");
                tap.Add(label);
            }
            else
            {
                output.Append(AudioMixerFilterBuilder.TrackFilters(strip) + label + ";");
                Deliver(bus.OutputBusId, label, bus.MasterSpeaker, $"[routeSpeakerBus{index}]", bus.SurroundPan, bed.Contains(destination));
            }
        }
        if (!tapping) return master;
        foreach (var input in master) output.Append(input + "anullsink;");
        return tap;
    }
}
