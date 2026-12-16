using System.Buffers.Binary;
using System.Diagnostics;
using CrypticVideo.Models;
using CrypticVideo.Services;
using NAudio.Wave;

namespace CrypticVideo.Tests;

/// <summary>Opt-in generated-media integration: actual FFmpeg decoder,
/// strip/master graph, bounded PCM queue and synthetic native sessions.
/// Hardware endpoint test is separate and explicitly opt-in.</summary>
internal static class AudioStreamingIntegration
{
    private const int Rate = 48000;
    private const int Impulse = 12000;
    private static RenderClip Clip(string path, double start, string id) =>
        new("impulse", path, 3, start, .5, 0, new ClipEffects(), true, true, "",
            Array.Empty<ClipKeyframe>(), VideoTransitionKind.None, 0, 0,
            AudioTransitionKind.None, 0, 0, ClipId: id);
    private static RenderSequence Sequence(IReadOnlyList<RenderClip> clips, double duration) =>
        new(clips, duration, SequenceSettings.Default,
            Enumerable.Range(0, 5).Select(_ => new AudioTrackSettings()).ToArray(),
            new MasterAudioSettings(LimiterEnabled: false));
    private static string Fixture()
    {
        var path = Path.Combine(Path.GetTempPath(), "cryptic-audio-integration-" +
            Guid.NewGuid().ToString("N") + ".wav");
        var data = new byte[Rate / 2 * 8];
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(Impulse * 8, 4), .25f);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(Impulse * 8 + 4, 4), .125f);
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2));
        writer.Write(data, 0, data.Length);
        return path;
    }
    private static void Check(bool value, string message)
    { if (!value) throw new InvalidOperationException(message); }

    private static BufferedWaveProvider Buffer() =>
        new(new WaveFormat(Rate, 16, 2))
        { BufferDuration = TimeSpan.FromSeconds(4), ReadFully = false };
    private static TaskCompletionSource<bool> Ready() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<byte[]> DrainAsync(BufferedWaveProvider pcm, Task producer,
        int frames, CancellationToken token)
    {
        var data = new byte[checked(frames * 4)];
        var offset = 0;
        while (offset < data.Length)
        {
            token.ThrowIfCancellationRequested();
            if (producer.IsFaulted || producer.IsCanceled) await producer;
            var take = Math.Min(data.Length - offset, pcm.BufferedBytes);
            take -= take % 4;
            if (take > 0) offset += pcm.Read(data, offset, take);
            else if (producer.IsCompleted)
                throw new EndOfStreamException("Audio producer ended before its scheduled length.");
            else await Task.Delay(2, token);
        }
        await producer.WaitAsync(token);
        Check(pcm.BufferedBytes == 0, "Producer emitted excess samples.");
        return data;
    }

    private static void Impulses(byte[] pcm, params int[] expected)
    {
        var hits = new HashSet<int>();
        for (var i = 0; i < pcm.Length / 4; i++)
        {
            var left = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i * 4, 2));
            var right = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i * 4 + 2, 2));
            if (Math.Abs((int)left) <= 8 && Math.Abs((int)right) <= 8) continue;
            Check(Math.Abs(left - 8192) <= 8 && Math.Abs(right - 4096) <= 8,
                "Unexpected amplitude at sample " + i);
            hits.Add(i);
        }
        Check(hits.SetEquals(expected), "Timeline impulse positions differ: " + string.Join(",", hits));
    }

    private static async Task CheckFullReferenceAsync(string path, CancellationToken token)
    {
        var sequence = Sequence(new[] { Clip(path, 0, "reference") }, 1);
        var strips = sequence.AudioTracks!.ToArray();
        strips[3] = strips[3] with { GainAutomation = new[] {
            new AudioAutomationPoint(0, 0), new AudioAutomationPoint(.5, -6) } };
        sequence = sequence with { AudioTracks = strips };
        var audio = TimelinePreviewGraph.ForAudio(sequence);
        var script = Path.Combine(Path.GetTempPath(), "cryptic-reference-integration-" +
            Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            await File.WriteAllTextAsync(script, AudioReferencePolicy.BuildGraph(audio, false), token);
            using var process = FfmpegTimelinePreviewPlayer.StartProcess(audio, script,
                video: false, hardware: false, maxFrames: 0);
            using var cancellation = token.Register(() => ChildProcess.Kill(process));
            var errors = process.StandardError.ReadToEndAsync(token);
            using var stream = new MemoryStream();
            await process.StandardOutput.BaseStream.CopyToAsync(stream, token);
            await process.WaitForExitAsync(token);
            Check(process.ExitCode == 0, "Full reference graph failed: " + await errors);
            Check(stream.Length == Rate * 4, "Full reference graph changed scheduled sample count");
            var expected = stream.ToArray();
            var buffer = Buffer(); var ready = Ready();
            var producer = Vst3RealtimePreview.ProduceReferenceAsync(sequence, 0, 1,
                buffer, ready, false, token);
            var staged = await DrainAsync(buffer, producer, Rate, token);
            Check(await ready.Task, "Staged comparison failed to prime");
            for (var i = 0; i < expected.Length; i += 2)
            {
                var a = BinaryPrimitives.ReadInt16LittleEndian(expected.AsSpan(i, 2));
                var b = BinaryPrimitives.ReadInt16LittleEndian(staged.AsSpan(i, 2));
                Check(Math.Abs((int)a - b) <= 2, "Staged/reference automation sample differs at " + i / 4);
            }
        }
        finally { Vst3HostClient.SafeDelete(script); }
    }

    public static async Task RunAsync()
    {
        var path = Fixture();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var token = timeout.Token;
            // Five edits force a 60 s window boundary; the fourth impulse
            // falls AFTER the boundary although its clip starts before it.
            var starts = new[] { 0d, 15, 30, 59.8, 60.4 };
            var longSequence = Sequence(starts.Select((s, i) => Clip(path, s, "c" + i)).ToArray(), 61);
            Check(RealtimeAudioMix.WindowSeconds(longSequence, 0, 61) < 61, "Fixture did not force a window");
            var pcm = Buffer(); var ready = Ready();
            var producer = Vst3RealtimePreview.ProduceReferenceAsync(longSequence, 0, 61,
                pcm, ready, false, token);
            var result = await DrainAsync(pcm, producer, 61 * Rate, token);
            Check(await ready.Task, "Long reference graph never primed");
            Impulses(result, starts.Select(s => (int)Math.Round(s * Rate) + Impulse).ToArray());

            await CheckFullReferenceAsync(path, token);

            var effect = new Vst3EffectInstance("variable", "fake.vst3", new string('0', 32), "variable");
            var sequence = Sequence(new[] { Clip(path, 0, "dynamic") with
                { Vst3Effects = new[] { effect } } }, 1);
            var instances = 0;
            var disposed = 0;
            pcm = Buffer(); ready = Ready();
            producer = Vst3RealtimePreview.ProduceAsync(sequence, 0, 1, pcm, ready, token,
                (_, _, _) =>
                {
                    instances++;
                    return Task.FromResult<IVst3StreamingSession>(new VariableDelay(() => disposed++));
                });
            result = await DrainAsync(pcm, producer, Rate, token);
            Impulses(result, Impulse);
            Check(instances == 1 && disposed == 1, "Latency transition recreated or leaked native session");

            var stemRoot = Path.Combine(Path.GetTempPath(), "cryptic-stem-integration-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stemRoot);
            try
            {
                var stemSequence = Sequence(new[] { Clip(path, 0, "stem") }, 1);
                var stemStrips = stemSequence.AudioTracks!.ToArray();
                stemStrips[3] = new AudioTrackSettings(Routing: new TrackAudioRouting(
                    Output: MixerDestination.Dialogue));
                stemSequence = stemSequence with { AudioTracks = stemStrips,
                    MasterAudio = new MasterAudioSettings(LimiterEnabled: false,
                        Buses: new MixerBusBank(Dialogue: new MixerBusSettings(MasterSpeaker: MixerSpeakerPosition.Center))) };
                var output = await AudioStemExportService.ExportAsync(stemSequence, stemRoot,
                    true, true, AudioDeliveryLayout.Surround51, null, token);
                Check(File.Exists(Path.Combine(output, "manifest.json")), "Missing stem manifest");
                using var masterWave = new WaveFileReader(Path.Combine(output, "00-master.wav"));
                Check(masterWave.WaveFormat.Channels == 6 && masterWave.WaveFormat.BitsPerSample == 24 &&
                    masterWave.Length == Rate * 6 * 3, "Surround WAV format/length differs");
                using var dialogue = new WaveFileReader(Path.Combine(output, "bus-01-Dialogue.wav"));
                Check(dialogue.WaveFormat.Channels == 2 && dialogue.Length == Rate * 2 * 3,
                    "Stereo bus stem format/length differs");
            }
            finally { Directory.Delete(stemRoot, recursive: true); }

            // Fault and cancellation must propagate through downstream
            // FFmpeg stages rather than becoming padded silence.
            sequence = sequence with { MasterAudio = new MasterAudioSettings() };
            foreach (var cancel in new[] { false, true })
            {
                using var source = CancellationTokenSource.CreateLinkedTokenSource(token);
                var entered = Ready(); var closed = 0;
                pcm = Buffer(); ready = Ready();
                var job = Vst3RealtimePreview.ProduceAsync(sequence, 0, 1, pcm, ready, source.Token,
                    (_, _, _) => Task.FromResult<IVst3StreamingSession>(
                        new FaultSession(cancel, entered, () => Interlocked.Increment(ref closed))));
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                if (cancel) source.Cancel();
                var failed = false;
                try { await job.WaitAsync(TimeSpan.FromSeconds(10), token); }
                catch (OperationCanceledException) when (cancel && source.IsCancellationRequested) { failed = true; }
                catch (IOException) when (!cancel) { failed = true; }
                catch (InvalidOperationException) when (!cancel) { failed = true; }
                Check(failed && closed == 1, "Fault/cancellation was swallowed or session leaked");
            }
        }
        finally { File.Delete(path); }
    }

    public static async Task RunDeviceAsync()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows audio endpoint required.");
        var path = Fixture();
        try
        {
            var sequence = Sequence(new[] { Clip(path, 0, "endpoint") }, 1);
            using var player = new FfmpegTimelinePreviewPlayer();
            var done = Ready(); var frames = 0;
            player.GpuFrameDue += (_, _) =>
            {
                Interlocked.Increment(ref frames);
                return Task.FromResult(true);
            };
            player.SegmentFinished += (_, _) => done.TrySetResult(true);
            player.PlaybackFailed += (_, error) => done.TrySetException(new InvalidOperationException(error));
            var watch = Stopwatch.StartNew();
            try
            {
                player.Play(sequence, 0, default, gpuFirst: true);
                Check(await done.Task.WaitAsync(TimeSpan.FromSeconds(30)), "Endpoint playback failed");
                Check(frames > 0 && watch.Elapsed.TotalSeconds >= .9, "Endpoint clock completed early");
            }
            finally
            {
                player.Stop();
                await player.DrainPlaybackAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        finally { File.Delete(path); }
    }

    private sealed class VariableDelay(Action disposed) : IVst3StreamingSession
    {
        private readonly byte[] _history = new byte[512 * 8];
        private long _processed;
        private int _blocks;
        public int Latency { get; private set; } = 128;
        public Task<byte[]> ProcessAsync(byte[] input, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (++_blocks == 6) Latency = 192;
            if (_blocks == 12) Latency = 128;
            var output = new byte[input.Length];
            for (var i = 0; i < input.Length / 8; i++, _processed++)
            {
                System.Buffer.BlockCopy(input, i * 8, _history, (int)(_processed % 512) * 8, 8);
                if (_processed >= Latency)
                    System.Buffer.BlockCopy(_history, (int)((_processed - Latency) % 512) * 8, output, i * 8, 8);
            }
            return Task.FromResult(output);
        }
        public Task CompleteAsync(CancellationToken token) => Task.CompletedTask;
        public void Dispose() => disposed();
    }

    private sealed class FaultSession(bool block, TaskCompletionSource<bool> entered,
        Action disposed) : IVst3StreamingSession
    {
        public int Latency => 0;
        public async Task<byte[]> ProcessAsync(byte[] input, CancellationToken token)
        {
            entered.TrySetResult(true);
            if (block) await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new IOException("Injected VST3 processor failure");
        }
        public Task CompleteAsync(CancellationToken token) => Task.CompletedTask;
        public void Dispose() => disposed();
    }
}
