using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal static partial class Vst3RealtimePreview
{
    // Only the lookahead producer owns these forks; audio callbacks never
    // access them. Each branch reads the same immutable PCM blocks once.
    // A fast branch may look ahead for plug-in delay/filter startup, but
    // the entire graph has a hard shared memory cap, not unbounded queues.
    private sealed class ForkBudget
    {
        internal const long Limit = 64L * 1024 * 1024;
        private long _bytes;
        internal void Add(int n)
        {
            if (Interlocked.Add(ref _bytes, n) > Limit)
            {
                Interlocked.Add(ref _bytes, -n);
                throw new InvalidOperationException("Audio routing lookahead exceeds bounded fanout storage.");
            }
        }
        internal void Remove(int n) => Interlocked.Add(ref _bytes, -n);
    }

    private sealed class PcmFork : IAsyncDisposable
    {
        private readonly IAsyncEnumerator<byte[]> _source;
        private readonly SemaphoreSlim _gate = new(1);
        private readonly Queue<byte[]>[] _queues;
        private readonly bool[] _closed;
        private readonly ForkBudget _budget;
        private readonly CancellationTokenSource _owner;
        private bool _done;
        private Exception? _failure;
        internal PcmFork(IAsyncEnumerable<byte[]> input, int count, ForkBudget budget, CancellationTokenSource owner)
        {
            _owner = owner;
            _source = input.GetAsyncEnumerator(owner.Token);
            _queues = Enumerable.Range(0, count).Select(_ => new Queue<byte[]>()).ToArray();
            _closed = new bool[count]; _budget = budget;
        }

        internal async IAsyncEnumerable<byte[]> Read(int index,
            [EnumeratorCancellation] CancellationToken token)
        {
            try
            {
                while (true)
                {
                    byte[]? block = null;
                    await _gate.WaitAsync(token);
                    try
                    {
                        if (_failure is not null) throw new InvalidOperationException("Audio fanout failed.", _failure);
                        if (_queues[index].Count > 0)
                        {
                            block = _queues[index].Dequeue();
                            _budget.Remove(block.Length);
                        }
                        else if (!_done)
                        {
                            try
                            {
                                if (!await _source.MoveNextAsync()) _done = true;
                                else
                                {
                                    block = _source.Current.ToArray();
                                    for (var i = 0; i < _queues.Length; i++)
                                    {
                                        if (i == index || _closed[i]) continue;
                                        _budget.Add(block.Length);
                                        _queues[i].Enqueue(block);
                                    }
                                }
                            }
                            catch (Exception ex) { _failure = ex; _owner.Cancel(); throw; }
                        }
                    }
                    finally { _gate.Release(); }
                    if (block is null) yield break;
                    yield return block;
                }
            }
            finally
            {
                await _gate.WaitAsync(CancellationToken.None);
                try
                {
                    _closed[index] = true;
                    while (_queues[index].TryDequeue(out var block)) _budget.Remove(block.Length);
                }
                finally { _gate.Release(); }
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { await _source.DisposeAsync(); }
            finally
            {
                foreach (var queue in _queues)
                    while (queue.TryDequeue(out var block)) _budget.Remove(block.Length);
                _gate.Dispose();
            }
        }
    }

    // Gain stages never launch a process or modify a block shared by other sends.
    private static async IAsyncEnumerable<byte[]> Scale(IAsyncEnumerable<byte[]> source, double gain,
        [EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var block in source.WithCancellation(token))
        {
            var result = new byte[block.Length];
            for (int i = 0; i < block.Length; i += 4)
            {
                var sample = BinaryPrimitives.ReadSingleLittleEndian(block.AsSpan(i, 4));
                BinaryPrimitives.WriteSingleLittleEndian(result.AsSpan(i, 4), float.IsFinite(sample)
                    ? (float)Math.Clamp(sample * gain, -float.MaxValue, float.MaxValue) : 0);
            }
            yield return result;
        }
    }

    private static async IAsyncEnumerable<byte[]> RouteStreams(RenderSequence sequence,
        List<(int Index, AudioTrackSettings Strip, IAsyncEnumerable<byte[]> Source)> tracks,
        double clock, long frames, Func<string, SessionFactory> forStage,
        [EnumeratorCancellation] CancellationToken token, CancellationTokenSource cancel, StreamBusMeters? meters)
    {
        var ct = cancel.Token;
        var bank = sequence.MasterAudio?.Buses ?? new MixerBusBank();
        var order = bank.Ordered() ?? throw new InvalidOperationException("Invalid bus routing.");
        var destinations = order.Prepend("Master").ToDictionary(id => id, _ => new List<IAsyncEnumerable<byte[]>>());
        var reachable = new HashSet<string> { "Master" };
        foreach (var id in order.Reverse())
            if (!bank.Get(id).Mute && reachable.Contains(bank.Get(id).OutputBusId)) reachable.Add(id);
        var budget = new ForkBudget();
        var forks = new List<PcmFork>();
        IAsyncEnumerable<byte[]>[] Fork(IAsyncEnumerable<byte[]> source, int count)
        {
            if (count == 0) return Array.Empty<IAsyncEnumerable<byte[]>>();
            if (count == 1) return new[] { source };
            var fork = new PcmFork(source, count, budget, cancel);
            forks.Add(fork);
            return Enumerable.Range(0, count).Select(i => fork.Read(i, ct)).ToArray();
        }
        IAsyncEnumerable<byte[]> Apply(IAsyncEnumerable<byte[]> source, string filters) =>
            filters == "anull" ? source : Filter(source, filters, frames, ct, owner: cancel);
        IAsyncEnumerable<byte[]> Gain(IAsyncEnumerable<byte[]> source, double db) =>
            db == 0 ? source : Scale(source, Math.Pow(10, db / 20), ct);

        var post = new Dictionary<int, IAsyncEnumerable<byte[]>>();
        var strips = tracks.ToDictionary(t => t.Index, t => t.Strip);
        TrackAudioRouting Route(int index) => strips[index].Routing ?? new();
        MixerSend[] Sends(int index, bool pre) => Route(index).Sends()
            .Where(s => s.PreFader == pre && reachable.Contains(s.DestinationId)).ToArray();
        bool HasPost(int index) => reachable.Contains(Route(index).OutputId) || Sends(index, false).Length > 0;
        var start = sequence.Tracks?.Count(t => t.Kind == TimelineTrackKind.Video) ?? 3;
        var target = tracks.Where(t => t.Index >= start && t.Strip.DuckingEnabled)
            .Select(t => t.Index).DefaultIfEmpty(-1).Min();
        var detector = target >= 0 && HasPost(target)
            ? AudioRoutingGraph.Detector(sequence, target, strips.Keys) : -1;
        var completed = false;
        try
        {
            foreach (var track in tracks)
            {
                var pre = Sends(track.Index, true);
                var postNeeded = HasPost(track.Index) || track.Index == detector;
                var split = Fork(track.Source, pre.Length + (postNeeded ? 1 : 0));
                for (var i = 0; i < pre.Length; i++)
                    destinations[pre[i].DestinationId].Add(Gain(split[i], pre[i].GainDb));
                if (postNeeded)
                {
                    var signal = Apply(split[^1], AudioMixerFilterBuilder.TrackFader(track.Strip, clock));
                    if (Active(track.Strip.Vst3Effects) && !AudioRoutingGraph.NativeBeforeFader(track.Strip))
                        signal = Chain(signal, Vst3EffectRules.Active(track.Strip.Vst3Effects), clock, frames,
                            forStage(Vst3LiveControls.TrackKey(track.Index)), ct);
                    post.Add(track.Index, signal);
                }
            }
            if (detector >= 0)
            {
                var split = Fork(post[detector], HasPost(detector) ? 2 : 1);
                var detectorInput = split[0];
                if (HasPost(detector)) post[detector] = split[1];
                else post.Remove(detector);
                // Four-channel PCM is only an internal FFmpeg pipe for
                // the sidechain; the detector's programme is routed separately.
                var graph = "[0:a]asplit=2[aa][bb];[aa]pan=stereo|c0=c0|c1=c1[target];" +
                    "[bb]pan=stereo|c0=c2|c1=c3[detector];[target][detector]" +
                    AudioMixerFilterBuilder.DuckingFilter(strips[target]) + "[aout]";
                post[target] = Filter(Pair(post[target], detectorInput, frames, ct, cancel),
                    graph, frames, ct, complex: true, inputChannels: 4, owner: cancel);
            }
            foreach (var (index, source) in post)
            {
                var sends = Sends(index, false);
                var direct = reachable.Contains(Route(index).OutputId);
                var split = Fork(source, sends.Length + (direct ? 1 : 0));
                for (int i = 0; i < sends.Length; i++)
                    destinations[sends[i].DestinationId].Add(Gain(split[i], sends[i].GainDb));
                if (direct) destinations[Route(index).OutputId].Add(split[^1]);
            }
            foreach (var id in order)
            {
                if (!reachable.Contains(id) || destinations[id].Count == 0) continue;
                var bus = bank.Get(id);
                var strip = new AudioTrackSettings(EqLowDb: bus.EqLowDb, EqMidDb: bus.EqMidDb,
                    EqHighDb: bus.EqHighDb, CompressorEnabled: bus.CompressorEnabled,
                    CompressorThresholdDb: bus.ThresholdDb, CompressorRatio: bus.Ratio);
                var input = Mix(destinations[id], frames, ct, cancel);
                input = Apply(input, AudioMixerFilterBuilder.TrackInserts(strip));
                if (Active(bus.Vst3Effects))
                    input = Chain(input, Vst3EffectRules.Active(bus.Vst3Effects), clock, frames,
                        forStage(Vst3LiveControls.BusKey(id)), ct);
                input = Gain(input, bus.GainDb);
                if (meters is not null) input = meters.Observe(id, input, ct);
                destinations[bus.OutputBusId].Add(input);
            }
            await foreach (var block in Mix(destinations["Master"], frames, ct, cancel)) yield return block;
            completed = true;
        }
        finally
        {
            if (!completed) cancel.Cancel();
            for (int i = forks.Count - 1; i >= 0; i--)
                try { await forks[i].DisposeAsync(); }
                catch (Exception ex) { DiagnosticsLog.LogIgnored("Audio routing fork cleanup", ex); }
        }
    }
}

/// <summary>Per-generation streaming bus peaks, measured in the producer's
/// bounded lookahead (not a calibrated device-time meter).</summary>
internal sealed class StreamBusMeters
{
    private readonly string[] _ids;
    private readonly long[] _left, _right;
    internal StreamBusMeters(RenderSequence sequence)
    {
        _ids = (sequence.MasterAudio?.Buses ?? new MixerBusBank()).Ids().ToArray();
        _left = new long[_ids.Length]; _right = new long[_ids.Length];
    }
    private static void Max(ref long slot, double value)
    {
        var bits = BitConverter.DoubleToInt64Bits(value);
        long old;
        do { old = Interlocked.Read(ref slot); if (old >= bits) return; }
        while (Interlocked.CompareExchange(ref slot, bits, old) != old);
    }
    internal async IAsyncEnumerable<byte[]> Observe(string id, IAsyncEnumerable<byte[]> source,
        [EnumeratorCancellation] CancellationToken token)
    {
        var index = Array.IndexOf(_ids, id);
        await foreach (var block in source.WithCancellation(token))
        {
            double l = 0, r = 0;
            for (int i = 0; i + 8 <= block.Length; i += 8)
            {
                var a = BinaryPrimitives.ReadSingleLittleEndian(block.AsSpan(i, 4));
                var b = BinaryPrimitives.ReadSingleLittleEndian(block.AsSpan(i + 4, 4));
                if (float.IsFinite(a)) l = Math.Max(l, Math.Abs(a));
                if (float.IsFinite(b)) r = Math.Max(r, Math.Abs(b));
            }
            if (index >= 0) { Max(ref _left[index], l); Max(ref _right[index], r); }
            yield return block;
        }
    }
    internal BusPeak[] Read() => _ids.Select((id, i) => new BusPeak(id,
        BitConverter.Int64BitsToDouble(Interlocked.Exchange(ref _left[i], 0)),
        BitConverter.Int64BitsToDouble(Interlocked.Exchange(ref _right[i], 0)))).ToArray();
}
