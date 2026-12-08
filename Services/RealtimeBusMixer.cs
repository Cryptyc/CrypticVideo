using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal readonly record struct BusPeak(string Id, double Left, double Right);

/// <summary>Immutable, precompiled bus topology. All route lookups and DSP
/// coefficient calculation happen before publication, never in the callback.</summary>
internal sealed class RealtimeBusPlan
{
    internal sealed record Send(int Destination, double Gain, bool Pre);
    internal sealed record Track(int Output, MixerChannelMapping Mapping, Send[] Sends);
    internal sealed record Bus(string Id, int Output, double Gain, RealtimeAudioDsp.Strip Dsp);
    internal Track[] Tracks { get; }
    internal Bus[] Buses { get; }
    internal string Topology { get; }
    internal RealtimeBusPlan(RenderSequence sequence, int[] indices)
    {
        var bank = sequence.MasterAudio?.Buses ?? new MixerBusBank();
        var ids = bank.Ordered() ?? throw new InvalidOperationException("Invalid bus routing.");
        int Destination(string id) => id == "Master" ? ids.Length :
            Array.IndexOf(ids, id) is var index && index >= 0 ? index :
                throw new InvalidOperationException("Unknown bus: " + id);
        Tracks = indices.Select(i =>
        {
            var route = sequence.AudioTracks![i].Routing ?? new();
            if (!bank.Accepts(route)) throw new InvalidOperationException("Invalid send destination.");
            return new Track(Destination(route.OutputId), route.ChannelMapping,
                route.Sends().Select(s => new Send(Destination(s.DestinationId),
                    RealtimeAudioDsp.Linear(s.GainDb), s.PreFader)).ToArray());
        }).ToArray();
        Buses = ids.Select(id =>
        {
            var s = bank.Get(id);
            return new Bus(id, Destination(s.OutputBusId), s.Mute ? 0 : RealtimeAudioDsp.Linear(s.GainDb),
                RealtimeAudioDsp.Strip.From(new AudioTrackSettings(EqLowDb: s.EqLowDb,
                    EqMidDb: s.EqMidDb, EqHighDb: s.EqHighDb,
                    CompressorEnabled: s.CompressorEnabled, CompressorThresholdDb: s.ThresholdDb,
                    CompressorRatio: s.Ratio)));
        }).ToArray();
        // Structural edits use the existing primed graph handoff; continuous
        // gain/EQ/send levels can update the same decoder and bus DSP state.
        Topology = System.Text.Json.JsonSerializer.Serialize(new
        {
            Buses = Buses.Select(b => new { b.Id, b.Output }),
            Tracks = Tracks.Select(t => new { t.Output, t.Mapping,
                Sends = t.Sends.Select(s => new { s.Destination, s.Pre }) })
        });
    }
}

/// <summary>Device-thread-owned accumulators. Meter slots are atomic peak
/// values, sampled by the UI through the generation-owned audio graph.</summary>
internal sealed class RealtimeBusMixer
{
    private readonly double[] _left, _right, _gain, _fromGain, _peakLeft, _peakRight;
    private readonly long[] _meterLeft, _meterRight;
    private readonly RealtimeAudioDsp.Channel[] _dsp;
    private readonly double[][] _sendGain, _sendFrom;
    private RealtimeBusPlan _plan;
    private int _ramp;
    private const int RampFrames = 240;
    internal RealtimeBusMixer(RealtimeBusPlan plan)
    {
        _plan = plan;
        var count = plan.Buses.Length;
        _left = new double[count + 1]; _right = new double[count + 1];
        _gain = plan.Buses.Select(b => b.Gain).ToArray(); _fromGain = new double[count];
        _peakLeft = new double[count]; _peakRight = new double[count];
        _meterLeft = new long[count]; _meterRight = new long[count];
        _dsp = plan.Buses.Select(_ => new RealtimeAudioDsp.Channel()).ToArray();
        _sendGain = plan.Tracks.Select(t => t.Sends.Select(s => s.Gain).ToArray()).ToArray();
        _sendFrom = _sendGain.Select(g => new double[g.Length]).ToArray();
        SetDsp();
    }
    private void SetDsp()
    {
        for (int i = 0; i < _dsp.Length; i++) _dsp[i].Set(_plan.Buses[i].Dsp);
    }
    internal void Publish(RealtimeBusPlan next)
    {
        if (ReferenceEquals(_plan, next)) return;
        Array.Copy(_gain, _fromGain, _gain.Length);
        for (int i = 0; i < _sendGain.Length; i++)
            Array.Copy(_sendGain[i], _sendFrom[i], _sendGain[i].Length);
        _plan = next; _ramp = RampFrames; SetDsp();
    }
    internal static void Map(MixerChannelMapping mapping, ref double l, ref double r)
    {
        switch (mapping)
        {
            case MixerChannelMapping.MonoSum: l = r = (l + r) * .5; break;
            case MixerChannelMapping.LeftMono: r = l; break;
            case MixerChannelMapping.RightMono: l = r; break;
            case MixerChannelMapping.Swap: (l, r) = (r, l); break;
        }
    }
    internal void BeginFrame() { Array.Clear(_left); Array.Clear(_right); }
    private void Add(int target, double l, double r) { _left[target] += l; _right[target] += r; }
    private double Ramp(double from, double target) =>
        _ramp == 0 ? target : from + (target - from) * (RampFrames - _ramp + 1) / RampFrames;
    internal void Track(int index, double preL, double preR, double postL, double postR)
    {
        var track = _plan.Tracks[index];
        Add(track.Output, postL, postR);
        for (int i = 0; i < track.Sends.Length; i++)
        {
            var send = track.Sends[i];
            var gain = _sendGain[index][i] = Ramp(_sendFrom[index][i], send.Gain);
            Add(send.Destination, (send.Pre ? preL : postL) * gain,
                (send.Pre ? preR : postR) * gain);
        }
    }
    internal (double Left, double Right) FinishFrame()
    {
        for (int i = 0; i < _plan.Buses.Length; i++)
        {
            var bus = _plan.Buses[i];
            var l = _left[i]; var r = _right[i];
            _dsp[i].Process(ref l, ref r);
            var gain = _gain[i] = Ramp(_fromGain[i], bus.Gain);
            l *= gain; r *= gain;
            _peakLeft[i] = Math.Max(_peakLeft[i], Math.Abs(l));
            _peakRight[i] = Math.Max(_peakRight[i], Math.Abs(r));
            Add(bus.Output, l, r);
        }
        if (_ramp > 0) _ramp--;
        return (_left[^1], _right[^1]);
    }
    internal void PublishPeaks()
    {
        for (int i = 0; i < _peakLeft.Length; i++)
        {
            AtomicMax(ref _meterLeft[i], _peakLeft[i]);
            AtomicMax(ref _meterRight[i], _peakRight[i]);
            _peakLeft[i] = _peakRight[i] = 0;
        }
    }
    private static void AtomicMax(ref long slot, double peak)
    {
        if (!double.IsFinite(peak) || peak <= 0) return;
        var next = BitConverter.DoubleToInt64Bits(peak);
        long old;
        do { old = Interlocked.Read(ref slot); if (old >= next) return; }
        while (Interlocked.CompareExchange(ref slot, next, old) != old);
    }
    internal BusPeak[] ReadPeaks()
    {
        var result = new BusPeak[_plan.Buses.Length];
        for (int i = 0; i < result.Length; i++)
            result[i] = new(_plan.Buses[i].Id,
                BitConverter.Int64BitsToDouble(Interlocked.Exchange(ref _meterLeft[i], 0)),
                BitConverter.Int64BitsToDouble(Interlocked.Exchange(ref _meterRight[i], 0)));
        return result;
    }
}
