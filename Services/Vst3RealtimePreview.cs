using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using NAudio.Wave;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Bounded streaming VST3 preview. Clip chains are compensated before
/// summing a track; track chains before summing the master; master chain before
/// publishing the PCM clock. No wet WAV or native callback IPC is required.</summary>
internal static class Vst3RealtimePreview
{
    private const int Rate = Vst3StreamingProtocol.Rate;
    private const int Block = Vst3StreamingProtocol.BlockFrames;
    private const int Bytes = Vst3StreamingProtocol.FrameBytes;
    private static readonly MasterAudioSettings NeutralMaster = new(LimiterEnabled: false);
    // The opt-in graph smoke test supplies a deterministic delay processor,
    // exercising the real FFmpeg and compensation pipeline without vendor DLLs.
    internal delegate Task<IVst3StreamingSession> SessionFactory(
        IReadOnlyList<Vst3EffectInstance> chain, double origin, CancellationToken token);
    private static bool Active(IReadOnlyList<Vst3EffectInstance>? chain) =>
        Vst3EffectRules.Active(chain).Count != 0;
    private static bool HasClipOrTrackEffects(RenderSequence sequence) =>
        sequence.Clips.Any(c => c.HasAudio && Active(c.Vst3Effects)) ||
        sequence.AudioTracks?.Any(s => Active(s.Vst3Effects)) == true;

    public static bool CanStream(RenderSequence sequence)
    {
        if (!Vst3AudioPreparation.HasEffects(sequence) ||
            sequence.Clips.Any(c => c.NestedSequence is { } child && Vst3AudioPreparation.HasEffects(child)))
            return false;
        // Master-only runs after the complete existing FFmpeg audio graph,
        // including sidechain and nested sources. Staged graphs retain the
        // existing prepared-stem path for cross-track ducking and nesting.
        if (!HasClipOrTrackEffects(sequence)) return Active(sequence.MasterAudio?.Vst3Effects);
        if (sequence.Clips.Any(c => c.NestedSequence is not null) ||
            sequence.AudioTracks?.Any(s => s.DuckingEnabled) == true)
            return false;
        var clips = TimelinePreviewGraph.ForAudio(sequence).Clips;
        return clips.All(c => c.TrackIndex >= 0) &&
            clips.Select(c => c.TrackIndex).Distinct().Count() <= 8 &&
            clips.Count(c => Active(c.Vst3Effects)) <= 12;
    }

    // Include plugin state, routing and automation, unlike FFmpeg-only
    // identity. Video-only edits may retain the existing worker generation.
    public static string Identity(RenderSequence sequence) =>
        PlaybackAudioIdentity.Of(sequence) + "\nVST3:" + JsonSerializer.Serialize(new
        {
            sequence.AudioAutomationStart,
            Clips = TimelinePreviewGraph.ForAudio(sequence).Clips
                .Where(c => Active(c.Vst3Effects)).Select(c => new
                { c.ClipId, c.TrackIndex, c.Start, c.Duration, c.Vst3Effects }),
            Tracks = sequence.AudioTracks?.Select(t => t.Vst3Effects),
            Master = sequence.MasterAudio?.Vst3Effects
        });

    public static async Task ProduceAsync(RenderSequence sequence, double origin, double end,
        BufferedWaveProvider pcm, TaskCompletionSource<bool> primed, CancellationToken token,
        SessionFactory? factory = null, bool wholeLoop = false, Vst3LiveControls? live = null)
    {
        SessionFactory ForStage(string key) => factory ??
            (async (chain, clock, ct) => await Vst3StreamSession.OpenAsync(chain, clock, ct,
                live is null ? null : () => live.Chain(key)));
        if (!CanStream(sequence)) throw new InvalidOperationException("Unsupported streaming VST3 graph.");
        var frames = Samples(end) - Samples(origin);
        if (frames <= 0) { primed.TrySetResult(false); return; }
        var source = Build(sequence, origin, end, frames, ForStage, token);
        await using var cursor = new Cursor(source, token);
        var output = new byte[Block * 4];
        var primeBytes = (int)(pcm.WaveFormat.AverageBytesPerSecond * .35);
        var maxBytes = (int)(pcm.WaveFormat.AverageBytesPerSecond * (wholeLoop ? 3.5 : 2.5));
        for (long at = 0; at < frames;)
        {
            while (pcm.BufferedBytes > maxBytes) await Task.Delay(5, token);
            var n = (int)Math.Min(Block, frames - at);
            var block = await cursor.ReadAsync(n);
            for (var i = 0; i < n * 2; i++)
            {
                var sample = BinaryPrimitives.ReadSingleLittleEndian(block.AsSpan(i * 4, 4));
                if (!float.IsFinite(sample)) sample = 0;
                var value = (short)Math.Clamp(Math.Round(Math.Clamp(sample, -1, 1) * 32768d),
                    short.MinValue, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(i * 2, 2), value);
            }
            pcm.AddSamples(output, 0, n * 4);
            at += n;
            if (!wholeLoop && pcm.BufferedBytes >= primeBytes) primed.TrySetResult(true);
        }
        // Advance the iterator once more to check FFmpeg exit, worker flush,
        // exact output size and upstream cleanup before reporting success.
        await cursor.CompleteAsync();
        primed.TrySetResult(pcm.BufferedBytes > 0);
    }

    private static long Samples(double time) => (long)Math.Round(time * Rate);

    private static IAsyncEnumerable<byte[]> Build(RenderSequence sequence, double origin,
        double end, long frames, Func<string, SessionFactory> forStage, CancellationToken token)
    {
        var master = sequence.MasterAudio ?? new MasterAudioSettings();
        var clock = sequence.AudioAutomationStart + origin;
        IAsyncEnumerable<byte[]> mixed;
        if (!HasClipOrTrackEffects(sequence))
            mixed = Dry(sequence, origin, end, token);
        else
        {
            var tracks = new List<IAsyncEnumerable<byte[]>>();
            var audible = TimelinePreviewGraph.ForAudio(sequence);
            foreach (var group in audible.Clips.GroupBy(c => c.TrackIndex).OrderBy(g => g.Key))
            {
                var index = group.Key;
                var strip = sequence.AudioTracks is { } strips && index < strips.Count
                    ? strips[index] : new AudioTrackSettings();
                var cleanStrip = strip with { Mute = false, Solo = false, Vst3Effects = null };
                IAsyncEnumerable<byte[]> track;
                if (group.Any(c => Active(c.Vst3Effects)))
                {
                    var sources = new List<IAsyncEnumerable<byte[]>>();
                    var dry = group.Where(c => !Active(c.Vst3Effects)).ToArray();
                    if (dry.Length > 0)
                        sources.Add(Dry(Isolate(audible, dry, index, new()), origin, end, token));
                    foreach (var clip in group.Where(c => Active(c.Vst3Effects)))
                    {
                        var isolated = Isolate(audible, new[] { clip }, index, new());
                        sources.Add(ClipChain(Dry(isolated, origin, end, token), clip,
                            origin, frames, forStage(Vst3LiveControls.ClipKey(clip)), token));
                    }
                    track = Mix(sources, frames, token);
                    track = Filter(track, AudioMixerFilterBuilder.TrackFilters(cleanStrip, clock), frames, token);
                }
                else
                    track = Dry(Isolate(audible, group.ToArray(), index, cleanStrip), origin, end, token);
                if (Active(strip.Vst3Effects))
                    track = Chain(track, Vst3EffectRules.Active(strip.Vst3Effects), clock, frames, forStage(Vst3LiveControls.TrackKey(index)), token);
                tracks.Add(track);
            }
            mixed = Mix(tracks, frames, token);
            mixed = Filter(mixed, AudioMixerFilterBuilder.MasterFilters(master).TrimEnd(','), frames, token);
        }
        return Active(master.Vst3Effects)
            ? Chain(mixed, Vst3EffectRules.Active(master.Vst3Effects), clock, frames, forStage(Vst3LiveControls.MasterKey), token)
            : mixed;
    }

    private static RenderSequence Isolate(RenderSequence sequence, IReadOnlyList<RenderClip> clips,
        int track, AudioTrackSettings strip) => sequence with
    {
        Clips = clips,
        AudioTracks = Enumerable.Range(0, Math.Max(track + 1, sequence.AudioTracks?.Count ?? 5))
            .Select(i => i == track ? strip : new AudioTrackSettings()).ToArray(),
        MasterAudio = NeutralMaster
    };

    private static async IAsyncEnumerable<byte[]> ClipChain(IAsyncEnumerable<byte[]> source,
        RenderClip clip, double origin, long total, SessionFactory factory,
        [EnumeratorCancellation] CancellationToken token)
    {
        // Exact timeline placement, including cuts inside a 512-frame block.
        // Run only inside the clip range (no noise/reverb outside the clip).
        var first = Math.Clamp(Samples(clip.Start) - Samples(origin), 0, total);
        var last = Math.Clamp(Samples(clip.Start + clip.Duration) - Samples(origin), first, total);
        var localClock = Math.Max(0, (Samples(origin) + first - Samples(clip.Start)) / (double)Rate);
        // Open every intersecting chain during initial lookahead, not at a
        // distant clip's first audible sample. Avoid a mid-playback DLL load.
        using var session = last > first
            ? await factory(Vst3EffectRules.Active(clip.Vst3Effects), localClock, token)
            : null;
        await using var cursor = new Cursor(source, token);
        await foreach (var block in Take(cursor, first, token)) yield return block;
        if (session is not null)
        {
            await foreach (var block in ProcessSession(Take(cursor, last - first, token),
                session, last - first, token))
                yield return block;
        }
        await foreach (var block in Take(cursor, total - last, token)) yield return block;
        await cursor.CompleteAsync();
    }

    private static async IAsyncEnumerable<byte[]> Take(Cursor cursor, long frames,
        [EnumeratorCancellation] CancellationToken token)
    {
        while (frames > 0)
        {
            token.ThrowIfCancellationRequested();
            var count = (int)Math.Min(Block, frames);
            yield return await cursor.ReadAsync(count);
            frames -= count;
        }
    }

    private static async IAsyncEnumerable<byte[]> Chain(IAsyncEnumerable<byte[]> source,
        IReadOnlyList<Vst3EffectInstance> chain, double clock, long frames, SessionFactory factory,
        [EnumeratorCancellation] CancellationToken token)
    {
        using var session = await factory(chain, clock, token);
        await foreach (var block in ProcessSession(source, session, frames, token))
            yield return block;
    }

    private static async IAsyncEnumerable<byte[]> ProcessSession(IAsyncEnumerable<byte[]> source,
        IVst3StreamingSession session, long frames, [EnumeratorCancellation] CancellationToken token)
    {
        var compensation = new Vst3DelayCompensation(frames, session.Latency);
        await using var cursor = new Cursor(source, token);
        for (long remaining = frames; remaining > 0;)
        {
            var count = (int)Math.Min(Block, remaining);
            var result = await session.ProcessAsync(await cursor.ReadAsync(count), token);
            var keep = compensation.Take(count);
            if (keep.Count > 0)
                yield return result.AsSpan(keep.Offset * Bytes, keep.Count * Bytes).ToArray();
            remaining -= count;
        }
        await cursor.CompleteAsync();
        while (compensation.FlushFrames is var count && count > 0)
        {
            var result = await session.ProcessAsync(new byte[count * Bytes], token);
            var keep = compensation.Take(count);
            if (keep.Count > 0)
                yield return result.AsSpan(keep.Offset * Bytes, keep.Count * Bytes).ToArray();
        }
        await session.CompleteAsync(token);
    }

    private static async IAsyncEnumerable<byte[]> Mix(IReadOnlyList<IAsyncEnumerable<byte[]>> sources,
        long frames, [EnumeratorCancellation] CancellationToken token)
    {
        var cursors = sources.Select(s => new Cursor(s, token)).ToArray();
        try
        {
            while (frames > 0)
            {
                token.ThrowIfCancellationRequested();
                var n = (int)Math.Min(Block, frames);
                var inputs = await Task.WhenAll(cursors.Select(c => c.ReadAsync(n)));
                var sum = new byte[n * Bytes];
                for (var i = 0; i < n * 2; i++)
                {
                    double value = 0;
                    foreach (var input in inputs)
                    {
                        var sample = BinaryPrimitives.ReadSingleLittleEndian(input.AsSpan(i * 4, 4));
                        if (float.IsFinite(sample)) value += sample;
                    }
                    BinaryPrimitives.WriteSingleLittleEndian(sum.AsSpan(i * 4, 4),
                        (float)Math.Clamp(value, -float.MaxValue, float.MaxValue));
                }
                yield return sum;
                frames -= n;
            }
            await Task.WhenAll(cursors.Select(c => c.CompleteAsync()));
        }
        finally
        {
            foreach (var cursor in cursors)
                await cursor.DisposeAsync();
        }
    }

    private static async IAsyncEnumerable<byte[]> Dry(RenderSequence sequence, double origin,
        double end, [EnumeratorCancellation] CancellationToken token)
    {
        var position = origin;
        while (position < end - .25 / sequence.FramesPerSecond)
        {
            token.ThrowIfCancellationRequested();
            var window = TimelinePreviewGraph.Slice(sequence, position,
                RealtimeAudioMix.WindowSeconds(sequence, position, end));
            var next = Math.Min(end, position + window.DurationSeconds);
            var frames = Samples(next) - Samples(position);
            if (frames <= 0) throw new InvalidDataException("Empty streaming audio window.");
            var audio = TimelinePreviewGraph.ForAudio(window);
            var script = Path.Combine(Path.GetTempPath(), "crypticvideo-vst3-stream-graph-" +
                Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                await File.WriteAllTextAsync(script, TimelinePreviewGraph.AudioFilter(audio), token);
                using var process = FfmpegTimelinePreviewPlayer.StartProcess(audio, script,
                    video: false, hardware: false, maxFrames: 0, floatAudio: true);
                using var cancel = token.Register(() => ChildProcess.Kill(process));
                var errors = ChildProcess.ReadTailAsync(process.StandardError, ChildProcess.ErrorTailChars);
                try
                {
                    await foreach (var block in ReadPcm(process.StandardOutput.BaseStream, frames, true, token))
                        yield return block;
                    await process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
                    await process.WaitForExitAsync(token);
                    if (process.ExitCode != 0)
                        throw new IOException(ChildProcess.Failure("VST3 source decoder failed", await errors));
                }
                finally
                {
                    ChildProcess.Kill(process);
                    await errors;
                    RendererProfiler.Finished(process);
                }
            }
            finally { Vst3HostClient.SafeDelete(script); }
            position = next;
        }
        // Slice refuses sub-quarter-frame windows. They are absorbed by
        // WindowSeconds; a residual indicates inconsistent frame geometry.
        if (Samples(position) != Samples(end))
            throw new InvalidDataException("Streaming VST3 source length differs from timeline.");
    }

    private static async IAsyncEnumerable<byte[]> Filter(IAsyncEnumerable<byte[]> source,
        string filters, long frames, [EnumeratorCancellation] CancellationToken token)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var info = new ProcessStartInfo(FfmpegMediaService.FindTool("ffmpeg"))
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin",
            "-threads", "1", "-filter_threads", "1",
            "-f", "f32le", "-ar", "48000", "-ac", "2", "-i", "pipe:0",
            "-af", filters + ",aresample=48000,apad=whole_len=" + frames +
                ",atrim=end_sample=" + frames + ",asetpts=PTS-STARTPTS",
            "-f", "f32le", "-acodec", "pcm_f32le", "-ar", "48000", "-ac", "2", "pipe:1" })
            info.ArgumentList.Add(arg);
        using var child = ChildProcess.Start(info, "VST3 streaming mixer filters", cancel.Token);
        // Drain and feed concurrently: both anonymous pipes are bounded and
        // neither may wait for the other to finish the entire sequence.
        async Task Feed()
        {
            try
            {
                using var stdin = child.Process.StandardInput.BaseStream;
                await foreach (var block in source.WithCancellation(cancel.Token))
                    await stdin.WriteAsync(block, cancel.Token);
                await stdin.FlushAsync(cancel.Token);
            }
            catch
            {
                // Otherwise apad could conceal a crashed upstream plug-in
                // by synthesizing silence for the rest of the timeline.
                ChildProcess.Kill(child.Process);
                throw;
            }
        }
        var feed = Feed();
        try
        {
            await foreach (var block in ReadPcm(child.Process.StandardOutput.BaseStream, frames, false, cancel.Token, feed))
                yield return block;
            await child.Process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, cancel.Token);
            await feed;
            await child.WaitForSuccessAsync("VST3 streaming filter failed", cancel.Token);
        }
        finally
        {
            cancel.Cancel();
            ChildProcess.Kill(child.Process);
            try { await feed; }
            catch (Exception ex) { DiagnosticsLog.LogIgnored("VST3 streaming filter input cleanup", ex); }
        }
    }

    private static async IAsyncEnumerable<byte[]> ReadPcm(Stream stream, long frames, bool allowShort,
        [EnumeratorCancellation] CancellationToken token, Task? upstream = null)
    {
        while (frames > 0)
        {
            if (upstream is { IsCompleted: true, IsCompletedSuccessfully: false }) await upstream;
            var n = (int)Math.Min(Block, frames);
            var block = new byte[n * Bytes];
            var read = 0;
            while (read < block.Length)
            {
                var count = await stream.ReadAsync(block.AsMemory(read), token);
                if (count == 0) break;
                read += count;
            }
            if (upstream is { IsCompleted: true, IsCompletedSuccessfully: false }) await upstream;
            if (read != block.Length &&
                (!allowShort || read % Bytes != 0 || frames - read / Bytes > Rate / 100))
                throw new EndOfStreamException("Incomplete streaming VST3 PCM source.");
            yield return block;
            frames -= n;
        }
    }

    // Assemble arbitrary frame-aligned chunks into exact requests without
    // dropping the remainder of a compensated or decoder-boundary block.
    private sealed class Cursor : IAsyncDisposable
    {
        private readonly IAsyncEnumerator<byte[]> _source;
        private byte[] _chunk = Array.Empty<byte>();
        private int _offset;
        public Cursor(IAsyncEnumerable<byte[]> source, CancellationToken token) =>
            _source = source.GetAsyncEnumerator(token);
        public async Task<byte[]> ReadAsync(int frames)
        {
            var output = new byte[frames * Bytes];
            for (var filled = 0; filled < output.Length;)
            {
                if (_offset == _chunk.Length)
                {
                    if (!await _source.MoveNextAsync())
                        throw new EndOfStreamException("VST3 graph ended before its scheduled sample.");
                    _chunk = _source.Current;
                    _offset = 0;
                    if (_chunk.Length == 0 || _chunk.Length % Bytes != 0)
                        throw new InvalidDataException("Invalid streaming PCM alignment.");
                }
                var n = Math.Min(output.Length - filled, _chunk.Length - _offset);
                Buffer.BlockCopy(_chunk, _offset, output, filled, n);
                _offset += n;
                filled += n;
            }
            return output;
        }
        public async Task CompleteAsync()
        {
            if (_offset != _chunk.Length || await _source.MoveNextAsync())
                throw new InvalidDataException("VST3 graph exceeded its scheduled sample length.");
        }
        public ValueTask DisposeAsync() => _source.DisposeAsync();
    }
}
