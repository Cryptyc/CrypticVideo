using System.Buffers.Binary;
using CrypticVideo.Models;
using CrypticVideo.Services;
using NAudio.Wave;

namespace CrypticVideo.Tests;

internal static class Vst3StreamingSmoke
{
    public static async Task RunAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), "crypticvideo-vst3-impulse-" +
            Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            const int rate = 48000;
            const int impulse = 1000;
            const int clipStart = 9600;
            var data = new byte[rate / 2 * 8];
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(impulse * 8, 4), .25f);
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(impulse * 8 + 4, 4), .25f);
            using (var wav = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(rate, 2)))
                wav.Write(data, 0, data.Length);

            Vst3EffectInstance Effect(int latency) => new(latency.ToString(), "fake.vst3",
                new string('0', 32), "Synthetic latency");
            var clip = new RenderClip("impulse", path, 3, .2, .5, 0, new ClipEffects(),
                true, true, "", Array.Empty<ClipKeyframe>(), VideoTransitionKind.None,
                0, 0, AudioTransitionKind.None, 0, 0, Vst3Effects: new[] { Effect(1033) });
            var strips = Enumerable.Range(0, 5).Select(_ => new AudioTrackSettings()).ToArray();
            strips[3] = strips[3] with { Vst3Effects = new[] { Effect(333) } };
            strips[4] = strips[4] with { Vst3Effects = new[] { Effect(700) } };
            var sequence = new RenderSequence(new[] { clip, clip with
                { TrackIndex = 4, Vst3Effects = null } }, 1, SequenceSettings.Default,
                strips, new MasterAudioSettings(Vst3Effects: new[] { Effect(511) }));
            var pcm = new BufferedWaveProvider(new WaveFormat(rate, 16, 2))
                { BufferDuration = TimeSpan.FromSeconds(4), ReadFully = false };
            var primed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var opened = 0;
            var closed = 0;
            var processed = 0;
            await Vst3RealtimePreview.ProduceAsync(sequence, 0, 1, pcm, primed,
                timeout.Token, (chain, _, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    Interlocked.Increment(ref opened);
                    IVst3StreamingSession session = new Delay(
                        chain.Sum(e => int.Parse(e.Id)),
                        () => Interlocked.Increment(ref processed),
                        () => Interlocked.Increment(ref closed));
                    return Task.FromResult(session);
                });
            var result = new byte[rate * 4];
            if (!await primed.Task || pcm.Read(result, 0, result.Length) != result.Length ||
                pcm.BufferedBytes != 0 || opened != 4 || closed != 4 || processed <= 4)
                throw new InvalidOperationException("Streaming session lifecycle or PCM length differs.");
            for (var frame = 0; frame < rate; frame++)
            for (var channel = 0; channel < 2; channel++)
            {
                var sample = BinaryPrimitives.ReadInt16LittleEndian(result.AsSpan(frame * 4 + channel * 2, 2));
                var expected = frame == clipStart + impulse ? 16384 : 0;
                if (Math.Abs(sample - expected) > 4)
                    throw new InvalidOperationException($"Unexpected impulse sample {frame}: {sample}, expected {expected}.");
            }

            // The same source branches into pre/post sends, then passes
            // through two compensated submix workers before reconverging.
            strips = Enumerable.Range(0, 5).Select(_ => new AudioTrackSettings()).ToArray();
            strips[3] = new AudioTrackSettings(Routing: new TrackAudioRouting(
                Output: MixerDestination.Dialogue, SendEnabled: true, SendGainDb: 0, PreFader: true,
                AdditionalSends: new[] { new MixerSend("Music", 0, false, true) }));
            sequence = new RenderSequence(new[] { clip with { Vst3Effects = null } }, 1,
                SequenceSettings.Default, strips, new MasterAudioSettings(LimiterEnabled: false,
                    Buses: new MixerBusBank(Dialogue: new MixerBusSettings(OutputBusId: "Music",
                        Vst3Effects: new[] { Effect(333) }),
                        Music: new MixerBusSettings(Vst3Effects: new[] { Effect(700) }))));
            pcm = new BufferedWaveProvider(new WaveFormat(rate, 16, 2))
                { BufferDuration = TimeSpan.FromSeconds(4), ReadFully = false };
            primed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var meters = new StreamBusMeters(sequence);
            opened = closed = processed = 0;
            await Vst3RealtimePreview.ProduceAsync(sequence, 0, 1, pcm, primed, timeout.Token,
                (chain, _, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    Interlocked.Increment(ref opened);
                    return Task.FromResult<IVst3StreamingSession>(new Delay(chain.Sum(e => int.Parse(e.Id)),
                        () => Interlocked.Increment(ref processed), () => Interlocked.Increment(ref closed)));
                }, meters: meters);
            if (!await primed.Task || pcm.Read(result, 0, result.Length) != result.Length ||
                pcm.BufferedBytes != 0 || opened != 2 || closed != 2)
                throw new InvalidOperationException("Submix insert lifecycle/length differs.");
            for (var frame = 0; frame < rate; frame++)
            for (var channel = 0; channel < 2; channel++)
            {
                var sample = BinaryPrimitives.ReadInt16LittleEndian(result.AsSpan(frame * 4 + channel * 2, 2));
                var expected = frame == clipStart + impulse ? 24576 : 0;
                if (Math.Abs(sample - expected) > 4)
                    throw new InvalidOperationException($"Routed impulse {frame}: {sample}, expected {expected}.");
            }
            var peaks = meters.Read();
            if (Math.Abs(peaks.Single(p => p.Id == "Music").Left - .5) > 1e-6 ||
                Math.Abs(peaks.Single(p => p.Id == "Auxiliary").Left - .25) > 1e-6)
                throw new InvalidOperationException("Submix streaming peak mismatch.");

            // The first bus fails while a sibling waits. The routed graph
            // must cancel the sibling instead of waiting for the outer timeout.
            var bank = sequence.MasterAudio!.Buses!;
            sequence = sequence with { MasterAudio = sequence.MasterAudio with
            {
                Buses = bank.Set("Auxiliary", new MixerBusSettings(Vst3Effects: new[] { Effect(1) }))
            }};
            pcm = new BufferedWaveProvider(new WaveFormat(rate, 16, 2))
                { BufferDuration = TimeSpan.FromSeconds(4), ReadFully = false };
            primed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var failureTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var blocked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var failed = false;
            try
            {
                await Vst3RealtimePreview.ProduceAsync(sequence, 0, 1, pcm, primed, failureTimeout.Token,
                    (chain, _, _) => Task.FromResult<IVst3StreamingSession>(
                        new BranchFailure(chain[0].Id == "1", blocked)));
            }
            catch (IOException) { failed = true; }
            catch (InvalidOperationException) { failed = true; }
            if (!failed || failureTimeout.IsCancellationRequested)
                throw new InvalidOperationException("Parallel route fault was swallowed or stalled.");

            // A downstream process that exits without consuming stdin must
            // release a producer whose token was captured before the filter.
            // The local feed token alone cannot release that producer.
            using var external = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            using var graph = CancellationTokenSource.CreateLinkedTokenSource(external.Token);
            using var filter = CancellationTokenSource.CreateLinkedTokenSource(graph.Token);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            async IAsyncEnumerable<byte[]> Blocked()
            {
                entered.TrySetResult(true);
                try { await Task.Delay(Timeout.InfiniteTimeSpan, graph.Token); }
                finally { exited.TrySetResult(true); }
                yield break;
            }
            var info = new System.Diagnostics.ProcessStartInfo(FfmpegMediaService.FindTool("ffmpeg"))
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            info.ArgumentList.Add("-version");
            failed = false;
            try
            {
                await foreach (var _ in Vst3RealtimePreview.RunFilter(Blocked(), info, rate,
                    filter, graph.Token, graph)) { }
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or OperationCanceledException)
            { failed = true; }
            if (!failed || !entered.Task.IsCompletedSuccessfully || !exited.Task.IsCompletedSuccessfully ||
                !graph.IsCancellationRequested || external.IsCancellationRequested)
                throw new InvalidOperationException("Downstream failure did not cancel captured upstream token before teardown.");
        }
        finally { File.Delete(path); }
    }

    private sealed class BranchFailure(bool block, TaskCompletionSource<bool> entered) : IVst3StreamingSession
    {
        public int Latency => 0;
        public async Task<byte[]> ProcessAsync(byte[] input, CancellationToken token)
        {
            if (block)
            {
                entered.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            await entered.Task.WaitAsync(token);
            throw new IOException("Injected routed chain failure");
        }
        public Task CompleteAsync(CancellationToken token) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class Delay : IVst3StreamingSession
    {
        private readonly byte[] _ring;
        private readonly Action _processed, _closed;
        private int _position;
        public int Latency { get; }
        public Delay(int latency, Action processed, Action closed)
        {
            Latency = latency;
            _ring = new byte[latency * 8];
            _processed = processed;
            _closed = closed;
        }
        public Task<byte[]> ProcessAsync(byte[] input, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _processed();
            if (Latency == 0) return Task.FromResult(input.ToArray());
            var output = new byte[input.Length];
            for (var i = 0; i < input.Length; i += 8)
            {
                Buffer.BlockCopy(_ring, _position, output, i, 8);
                Buffer.BlockCopy(input, i, _ring, _position, 8);
                _position = (_position + 8) % _ring.Length;
            }
            return Task.FromResult(output);
        }
        public Task CompleteAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _closed();
            return Task.CompletedTask;
        }
        public void Dispose() { }
    }
}
