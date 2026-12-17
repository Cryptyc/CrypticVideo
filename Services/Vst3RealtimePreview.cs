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
internal static partial class Vst3RealtimePreview
{
    private const int Rate = Vst3StreamingProtocol.Rate;
    private const int Block = Vst3StreamingProtocol.BlockFrames;
    private const int Bytes = Vst3StreamingProtocol.FrameBytes;
    private sealed class FailureSlot { internal Exception? First; }
    private static readonly ConditionalWeakTable<CancellationTokenSource, FailureSlot> Failures = new();
    private static void RememberFailure(CancellationTokenSource? owner, Exception error)
    {
        if (owner is null || error is OperationCanceledException) return;
        Interlocked.CompareExchange(ref Failures.GetValue(owner, _ => new FailureSlot()).First, error, null);
    }
    // Bound wet PCM queued ahead so live parameter changes are audible
    // sooner. Complex filters have their own additional internal buffering.
    internal const double LivePrimeSeconds = .20;
    internal const double LiveLookaheadSeconds = .60;
    private static readonly MasterAudioSettings NeutralMaster = new(LimiterEnabled: false);
    // The opt-in graph smoke test supplies a deterministic delay processor,
    // exercising the real FFmpeg and compensation pipeline without vendor DLLs.
    internal delegate Task<IVst3StreamingSession> SessionFactory(
        IReadOnlyList<Vst3EffectInstance> chain, double origin, CancellationToken token);
    internal delegate Task<IVst3StreamingSession> LayoutSessionFactory(
        IReadOnlyList<Vst3EffectInstance> chain, double origin, int channels, CancellationToken token);
    private static bool Active(IReadOnlyList<Vst3EffectInstance>? chain) =>
        Vst3EffectRules.Active(chain).Count != 0;
    private static bool NestedEffects(RenderClip clip) =>
        clip.NestedSequence is { } child && Vst3AudioPreparation.HasEffects(child);
    private static bool HasClipOrTrackEffects(RenderSequence sequence) =>
        sequence.Clips.Any(c => c.HasAudio && (Active(c.Vst3Effects) || NestedEffects(c))) ||
        sequence.AudioTracks?.Any(s => Active(s.Vst3Effects)) == true;

    public static bool CanStream(RenderSequence sequence)
    {
        if (!Vst3AudioPreparation.HasEffects(sequence)) return false;
        var budget = 24;
        return Eligible(sequence, 0, ref budget) &&
            AudioGraphAdmission.Estimate(sequence, null, streamPlugins: true, reference: true) <= 96;
    }

    internal static bool CanStreamWithinBudget(RenderSequence sequence, bool surround = false) => CanStream(sequence) &&
        AudioGraphAdmission.Shared.CanFitPrimary(AudioGraphAdmission.Estimate(sequence, null, true, true, surround));

    internal static bool CanStageReferenceWithinBudget(RenderSequence sequence) => CanStageReference(sequence) &&
        AudioGraphAdmission.Shared.CanFitPrimary(AudioGraphAdmission.Estimate(sequence, null, false, true));

    private static bool Eligible(RenderSequence sequence, int depth, ref int budget)
    {
        if (depth > 4) return false;
        var clips = TimelinePreviewGraph.ForAudio(sequence).Clips;
        var stages = clips.Count(c => Active(c.Vst3Effects)) +
            (sequence.AudioTracks?.Count(s => Active(s.Vst3Effects)) ?? 0) +
            (Active(sequence.MasterAudio?.Vst3Effects) ? 1 : 0) +
            (sequence.MasterAudio?.Buses is { } bank ? bank.Ids().Count(id => Active(bank.Get(id).Vst3Effects)) : 0);
        budget -= stages;
        if (budget < 0) return false;
        if ((HasClipOrTrackEffects(sequence) || AudioRoutingGraph.ActiveHere(sequence)) &&
            (clips.Any(c => c.TrackIndex < 0) ||
             clips.Select(c => c.TrackIndex).Distinct().Count() > RealtimeAudioMix.MaxStems ||
             clips.Count(c => Active(c.Vst3Effects) || NestedEffects(c)) > 12))
            return false;

        foreach (var clip in clips.Where(NestedEffects))
        {
            var child = clip.NestedSequence!;
            // Existing nested graph slicing uses frame grids. Retain the
            // prepared path for remapped/mixed-rate nested VST sources until
            // their sample-clock remapping is supported.
            bool Aligned(double time) => Math.Abs(time * child.FramesPerSecond -
                Math.Round(time * child.FramesPerSecond)) < 1e-4;
            if (clip.TimeRemap.Enabled || sequence.FrameRate != child.FrameRate ||
                !Aligned(clip.Start) || !Aligned(clip.SourceIn) || !Aligned(clip.Duration) ||
                clip.SourceIn < 0 || clip.SourceIn + clip.Duration > child.DurationSeconds + 1e-6 ||
                !Eligible(child, depth + 1, ref budget))
                return false;
        }
        return true;
    }

    // Include plugin state, routing and automation, unlike FFmpeg-only
    // identity. Video-only edits may retain the existing worker generation.
    public static string Identity(RenderSequence sequence, bool surround = false) =>
        PlaybackAudioIdentity.Of(sequence, surround) + "\nVST3:" + JsonSerializer.Serialize(PluginIdentity(sequence));

    private static object PluginIdentity(RenderSequence sequence) => new
    {
        sequence.AudioAutomationStart,
        Clips = TimelinePreviewGraph.ForAudio(sequence).Clips
            .Where(c => Active(c.Vst3Effects) || NestedEffects(c)).Select(c => new
            {
                c.ClipId, c.TrackIndex, c.Start, c.Duration, c.SourceIn, c.Vst3Effects,
                Nested = NestedEffects(c) ? PluginIdentity(c.NestedSequence!) : null
            }),
        Tracks = sequence.AudioTracks?.Select(t => t.Vst3Effects),
        Master = sequence.MasterAudio?.Vst3Effects,
        Buses = sequence.MasterAudio?.Buses is { } bank ? bank.Ids().Select(id => new { Id = id, Effects = bank.Get(id).Vst3Effects }) : null
    };

    public static async Task ProduceAsync(RenderSequence sequence, double origin, double end,
        BufferedWaveProvider pcm, TaskCompletionSource<bool> primed, CancellationToken token,
        SessionFactory? factory = null, bool wholeLoop = false, Vst3LiveControls? live = null,
        StreamBusMeters? meters = null, bool surround = false, LayoutSessionFactory? layoutFactory = null)
    {
        if (pcm.WaveFormat.Channels != (surround ? 6 : 2)) throw new ArgumentException("VST3 output layout mismatch.");
        if (surround) NativeSurroundRouting.Validate(sequence);
        SessionFactory ForStage(string key, int channels) => layoutFactory is not null
            ? (chain, clock, ct) => layoutFactory(chain, clock, channels, ct)
            : factory is not null ? channels == 2 ? factory : throw new InvalidOperationException("Stereo test factory cannot process 5.1.")
            : (async (chain, clock, ct) => await Vst3StreamSession.OpenAsync(chain, clock, ct,
                live is null ? null : () => live.Chain(key), channels));
        if (!CanStream(sequence)) throw new InvalidOperationException("Unsupported streaming VST3 graph.");
        var warmStart = WarmStart(sequence, origin);
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(token);
        var source = Build(sequence, warmStart, end, Samples(end) - Samples(warmStart), ForStage, owner.Token, owner, meters, surround);
        await PublishOwned(source, Samples(origin) - Samples(warmStart), Samples(end) - Samples(origin),
            pcm, primed, wholeLoop, live is not null ? LiveLookaheadSeconds : 2.5, owner, token);
    }

    // A bounded warm-up supplies preceding programme to stateful effects
    // after a seek. Its output is discarded on the sample clock; it never
    // changes the requested video/audio origin. Not full-history restoration.
    internal static double WarmStart(RenderSequence sequence, double origin)
    {
        var fps = sequence.FramesPerSecond;
        var frame = Math.Round(origin * fps);
        return Math.Max(0, frame - Math.Ceiling(fps * 1.0)) / fps;
    }

    internal static bool CanStageReference(RenderSequence sequence)
    {
        var clips = TimelinePreviewGraph.ForAudio(sequence).Clips;
        return clips.All(c => c.TrackIndex >= 0) &&
            clips.Select(c => c.TrackIndex).Distinct().Count() <= RealtimeAudioMix.MaxStems &&
            AudioGraphAdmission.Estimate(sequence, null, streamPlugins: false, reference: true) <= 96;
    }

    // Reuse the persistent strip/master graph for FFmpeg-only reference
    // preview, not just VST3. No plug-in worker is started for these graphs.
    internal static async Task ProduceReferenceAsync(RenderSequence sequence, double origin,
        double end, BufferedWaveProvider pcm, TaskCompletionSource<bool> primed,
        bool wholeLoop, CancellationToken token, bool warmup = true, StreamBusMeters? meters = null)
    {
        if (Vst3AudioPreparation.HasEffects(sequence))
            throw new InvalidOperationException("Unprepared VST3 graph cannot use dry reference playback.");
        var warmStart = warmup ? WarmStart(sequence, origin) : origin;
        var frames = Samples(end) - Samples(warmStart);
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(token);
        var source = Build(sequence, warmStart, end, frames,
            (_, _) => (_, _, _) => throw new InvalidOperationException("Unexpected reference plugin."), owner.Token, owner, meters);
        await PublishOwned(source, Samples(origin) - Samples(warmStart), Samples(end) - Samples(origin),
            pcm, primed, wholeLoop, 2.5, owner, token);
    }

    // Managed faders/EQ/compression operate on a dry float stem. Spectral
    // denoise, if present, is a separate persistent FFmpeg filter after the
    // window decoder rather than being reset every decoder window.
    internal static async Task ProduceFloatStemAsync(RenderSequence stem, double origin,
        double end, BufferedWaveProvider pcm, TaskCompletionSource<bool> primed,
        CancellationToken token)
    {
        var track = stem.Clips.First().TrackIndex;
        var strip = stem.AudioTracks![track];
        var strips = stem.AudioTracks.Select(s => s with { NoiseReductionEnabled = false }).ToArray();
        var start = strip.NoiseReductionEnabled ? WarmStart(stem, origin) : origin;
        var frames = Samples(end) - Samples(start);
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(token);
        var source = Dry(stem with { AudioTracks = strips }, start, end, owner.Token);
        if (strip.NoiseReductionEnabled)
            source = Filter(source, AudioMixerFilterBuilder.TrackFilters(new AudioTrackSettings(
                NoiseReductionEnabled: true, NoiseReductionDb: strip.NoiseReductionDb)), frames, owner.Token, owner: owner);
        await PublishOwned(source, Samples(origin) - Samples(start), Samples(end) - Samples(origin),
            pcm, primed, false, 2.5, owner, token);
    }

    // Every producer and filter, including nested sequences, uses the same
    // graph lifetime. A local FFmpeg cancellation must reach an upstream
    // enumerator even if that enumerator captured its token at construction.
    private static async Task PublishOwned(IAsyncEnumerable<byte[]> source, long discard,
        long frames, BufferedWaveProvider pcm, TaskCompletionSource<bool> primed,
        bool wholeLoop, double lookahead, CancellationTokenSource owner, CancellationToken caller)
    {
        try { await PublishPcm(source, discard, frames, pcm, primed, wholeLoop, lookahead, owner.Token); }
        catch (Exception ex) when (!caller.IsCancellationRequested && owner.IsCancellationRequested)
        {
            if (Failures.TryGetValue(owner, out var slot) && Volatile.Read(ref slot.First) is { } root)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(root).Throw();
            if (ex is OperationCanceledException)
                throw new IOException("Audio graph cancelled after an upstream or downstream stage failed.", ex);
            throw;
        }
        finally
        {
            owner.Cancel();
            Failures.Remove(owner);
            ForkBudgets.Remove(owner);
        }
    }

    private static async Task PublishPcm(IAsyncEnumerable<byte[]> source, long discard,
        long frames, BufferedWaveProvider pcm, TaskCompletionSource<bool> primed,
        bool wholeLoop, double lookahead, CancellationToken token)
    {
        if (frames <= 0) { primed.TrySetResult(false); return; }
        var channels = pcm.WaveFormat.Channels;
        await using var cursor = new Cursor(source, token, channels);
        while (discard > 0)
        {
            var n = (int)Math.Min(Block, discard);
            await cursor.ReadAsync(n);
            discard -= n;
        }
        var output = new byte[Block * channels * 2];
        var floatOutput = pcm.WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat &&
            pcm.WaveFormat.BitsPerSample == 32;
        var primeBytes = (int)(pcm.WaveFormat.AverageBytesPerSecond * LivePrimeSeconds);
        var maxBytes = (int)(pcm.WaveFormat.AverageBytesPerSecond * (wholeLoop ? 3.5 : lookahead));
        for (long at = 0; at < frames;)
        {
            while (pcm.BufferedBytes > maxBytes) await Task.Delay(5, token);
            var n = (int)Math.Min(Block, frames - at);
            var block = await cursor.ReadAsync(n);
            if (floatOutput)
                pcm.AddSamples(block, 0, block.Length);
            else
            {
                for (var i = 0; i < n * channels; i++)
                {
                    var sample = BinaryPrimitives.ReadSingleLittleEndian(block.AsSpan(i * 4, 4));
                    if (!float.IsFinite(sample)) sample = 0;
                    var value = (short)Math.Clamp(Math.Round(Math.Clamp(sample, -1, 1) * 32768d),
                        short.MinValue, short.MaxValue);
                    BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(i * 2, 2), value);
                }
                pcm.AddSamples(output, 0, n * channels * 2);
            }
            at += n;
            if (!wholeLoop && pcm.BufferedBytes >= primeBytes) primed.TrySetResult(true);
        }
        await cursor.CompleteAsync();
        primed.TrySetResult(pcm.BufferedBytes > 0);
    }

    private static long Samples(double time) => (long)Math.Round(time * Rate);

    private static IAsyncEnumerable<byte[]> Build(RenderSequence sequence, double origin,
        double end, long frames, Func<string, int, SessionFactory> forStage, CancellationToken token,
        CancellationTokenSource owner, StreamBusMeters? meters = null, bool surround = false)
    {
        var masterChannels = surround ? 6 : 2;
        var master = sequence.MasterAudio ?? new MasterAudioSettings();
        var clock = sequence.AudioAutomationStart + origin;
        IAsyncEnumerable<byte[]> mixed;
        var routed = surround || AudioRoutingGraph.ActiveHere(sequence);
        if (!HasClipOrTrackEffects(sequence) && !CanStageReference(sequence) &&
            !(master.Buses is { } bank && bank.Ids().Any(id => Active(bank.Get(id).Vst3Effects))))
            mixed = Dry(sequence, origin, end, token, masterChannels);
        else
        {
            var tracks = new List<(int Index, AudioTrackSettings Strip, IAsyncEnumerable<byte[]> Source)>();
            var audible = TimelinePreviewGraph.ForAudio(sequence);
            foreach (var group in audible.Clips.GroupBy(c => c.TrackIndex).OrderBy(g => g.Key))
            {
                var index = group.Key;
                var strip = sequence.AudioTracks is { } strips && index < strips.Count
                    ? strips[index] : new AudioTrackSettings();
                var channels = surround && NativeSurroundRouting.IsTrack(sequence, index) ? 6 : 2;
                var neutral = channels == 6 ? new AudioTrackSettings(Routing: new TrackAudioRouting(MasterSpeaker: MixerSpeakerPosition.Source51)) : new AudioTrackSettings();
                var cleanStrip = strip with { Mute = false, Solo = false, DuckingEnabled = false, Vst3Effects = null };
                IAsyncEnumerable<byte[]> track;
                if (group.Any(c => Active(c.Vst3Effects) || NestedEffects(c)))
                {
                    var sources = new List<IAsyncEnumerable<byte[]>>();
                    var dry = group.Where(c => !Active(c.Vst3Effects) && !NestedEffects(c)).ToArray();
                    if (dry.Length > 0)
                        sources.Add(Dry(Isolate(audible, dry, index, neutral), origin, end, token, channels));
                    foreach (var clip in group.Where(c => Active(c.Vst3Effects) || NestedEffects(c)))
                    {
                        var isolated = Isolate(audible, new[] { clip }, index, neutral);
                        var input = NestedEffects(clip)
                            ? NestedInput(isolated, clip, origin, end, frames, forStage, token, owner, channels)
                            : Dry(isolated, origin, end, token, channels);
                        if (Active(clip.Vst3Effects))
                            input = ClipChain(input, clip, origin, frames,
                                forStage(Vst3LiveControls.ClipKey(clip), channels), token, channels);
                        sources.Add(input);
                    }
                    track = Mix(sources, frames, token, owner, channels);
                }
                else
                    track = Dry(Isolate(audible, group.ToArray(), index, neutral), origin, end, token, channels);
                // Keep stateful strip filters alive across all dry decoder
                // windows, whether or not this track has clip plug-ins.
                var filters = routed
                    ? (channels == 6 ? "aformat=channel_layouts=5.1" : AudioRoutingGraph.ChannelFilter(cleanStrip.Routing?.ChannelMapping ?? MixerChannelMapping.Stereo)) + "," + AudioMixerFilterBuilder.TrackInserts(cleanStrip)
                    : AudioMixerFilterBuilder.TrackFilters(cleanStrip, clock);
                if (filters != "anull") track = Filter(track, filters, frames, token, inputChannels: channels, owner: owner, outputChannels: channels);
                if (Active(strip.Vst3Effects) && (!routed || AudioRoutingGraph.NativeBeforeFader(strip)))
                    track = Chain(track, Vst3EffectRules.Active(strip.Vst3Effects), clock, frames, forStage(Vst3LiveControls.TrackKey(index), channels), token, channels);
                tracks.Add((index, strip, track));
            }
            if (routed)
                mixed = RouteStreams(sequence, tracks, clock, frames, forStage, token, owner, meters, surround);
            else
            {
            // Use the same detector selection and exact FFmpeg sidechain
            // compressor as the shared render graph, after VST3 track chains.
            var audioStart = sequence.Tracks?.Count(t => t.Kind == TimelineTrackKind.Video) ?? 3;
            var target = tracks.FindIndex(t => t.Index >= audioStart && t.Strip.DuckingEnabled);
            var detector = target < 0 ? -1 : tracks.FindLastIndex(t =>
                t.Index >= audioStart && t.Index != tracks[target].Index);
            if (detector >= 0)
            {
                var targetBus = tracks[target];
                var detectorBus = tracks[detector];
                var combined = Filter(Pair(targetBus.Source, detectorBus.Source, frames, token, owner),
                    DuckGraph(targetBus.Strip), frames, token, complex: true, inputChannels: 4, owner: owner);
                var buses = tracks.Where((_, i) => i != target && i != detector)
                    .Select(t => t.Source).Append(combined).ToArray();
                mixed = Mix(buses, frames, token, owner);
            }
            else
                mixed = Mix(tracks.Select(t => t.Source).ToArray(), frames, token, owner);
            }
            var masterFilters = AudioMixerFilterBuilder.MasterFilters(master).TrimEnd(',');
            if (masterFilters != "anull") mixed = Filter(mixed, masterFilters, frames, token, inputChannels: masterChannels, owner: owner, outputChannels: masterChannels);
        }
        return Active(master.Vst3Effects)
            ? Chain(mixed, Vst3EffectRules.Active(master.Vst3Effects), clock, frames, forStage(Vst3LiveControls.MasterKey, masterChannels), token, masterChannels)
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

    internal static string DuckGraph(AudioTrackSettings target) =>
        "[0:a]asplit=2[aa][bb];[aa]pan=stereo|c0=c0|c1=c1[target];" +
        "[bb]pan=stereo|c0=c2|c1=c3[detector];[detector]asplit=2[send][program];" +
        "[target][send]" + AudioMixerFilterBuilder.DuckingFilter(target) +
        "[ducked];[ducked][program]amix=inputs=2:duration=longest:normalize=0[aout]";

    private static async Task<T[]> ReadTogether<T>(IEnumerable<Func<CancellationToken, Task<T>>> operations,
        CancellationTokenSource cancel, CancellationTokenSource? owner = null)
    {
        var tasks = operations.Select(async operation =>
        {
            try { return await operation(cancel.Token).ConfigureAwait(false); }
            catch (Exception ex) { RememberFailure(owner, ex); owner?.Cancel(); cancel.Cancel(); throw; }
        }).ToArray();
        try { return await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch
        {
            var failure = tasks.SelectMany(t => t.Exception?.Flatten().InnerExceptions.AsEnumerable() ??
                Enumerable.Empty<Exception>()).FirstOrDefault(e => e is not OperationCanceledException);
            if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            throw;
        }
    }

    private static async IAsyncEnumerable<byte[]> Pair(IAsyncEnumerable<byte[]> target,
        IAsyncEnumerable<byte[]> detector, long frames, [EnumeratorCancellation] CancellationToken token,
        CancellationTokenSource? owner = null, int targetChannels = 2)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var targetBytes = targetChannels * 4;
        var combinedBytes = targetBytes + Bytes;
        await using var left = new Cursor(target, cancel.Token, targetChannels);
        await using var right = new Cursor(detector, cancel.Token);
        while (frames > 0)
        {
            var n = (int)Math.Min(Block, frames);
            var inputs = await ReadTogether(new Func<CancellationToken, Task<byte[]>>[]
                { _ => left.ReadAsync(n), _ => right.ReadAsync(n) }, cancel, owner);
            var block = new byte[n * combinedBytes];
            for (var i = 0; i < n; i++)
            {
                Buffer.BlockCopy(inputs[0], i * targetBytes, block, i * combinedBytes, targetBytes);
                Buffer.BlockCopy(inputs[1], i * Bytes, block, i * combinedBytes + targetBytes, Bytes);
            }
            yield return block;
            frames -= n;
        }
        await ReadTogether(new Func<CancellationToken, Task<bool>>[]
        {
            async _ => { await left.CompleteAsync(); return true; },
            async _ => { await right.CompleteAsync(); return true; }
        }, cancel, owner);
    }

    private static async IAsyncEnumerable<byte[]> Silence(long frames, [EnumeratorCancellation] CancellationToken token, int channels = 2)
    {
        while (frames > 0)
        {
            token.ThrowIfCancellationRequested();
            var n = (int)Math.Min(Block, frames);
            yield return new byte[n * channels * 4];
            frames -= n;
        }
        await Task.CompletedTask;
    }

    // Recursively render a child VST graph, feed its aligned float samples
    // through the parent's existing clip filter graph, then place the result
    // on the parent sample clock. No child wet file or entire-sequence buffer.
    private static async IAsyncEnumerable<byte[]> NestedInput(RenderSequence isolated,
        RenderClip clip, double origin, double end, long total, Func<string, int, SessionFactory> forStage,
        [EnumeratorCancellation] CancellationToken token, CancellationTokenSource owner, int channels = 2)
    {
        var first = Math.Clamp(Samples(clip.Start) - Samples(origin), 0, total);
        var last = Math.Clamp(Samples(clip.Start + clip.Duration) - Samples(origin), first, total);
        if (first == last)
        {
            await foreach (var silent in Silence(total, token, channels)) yield return silent;
            yield break;
        }
        var visible = TimelinePreviewGraph.Slice(isolated, origin, end - origin, videoClock: false).Clips.Single();
        var child = clip.NestedSequence!;
        var start = Math.Round((clip.SourceIn + Math.Max(0, origin - clip.Start)) *
            child.FramesPerSecond) / child.FramesPerSecond;
        var stop = Math.Min(child.DurationSeconds, start + visible.Duration);
        var childFrames = Samples(stop) - Samples(start);
        if (childFrames <= 0 || Math.Abs(childFrames - (last - first)) > 1)
            throw new InvalidDataException("Nested VST3 sample range is not aligned.");
        var childSource = Build(child, start, stop, childFrames,
            (key, count) => forStage(Vst3LiveControls.NestedPrefix(clip) + key, count), token, owner, surround: channels == 6);
        var parent = visible with
        {
            Start = 0, Duration = (last - first) / (double)Rate,
            SourceIn = 0, NestedSequence = null, Remap = null,
            IsAudio = true, HasAudio = true, LinkGroupId = "",
            SourcePath = "pipe:0", SourceAudioLayout = channels == 6 ? "5.1" : "stereo"
        };
        var parentGraph = TimelinePreviewGraph.AudioFilter(isolated with
        {
            Clips = new[] { parent }, DurationSeconds = parent.Duration,
            AudioAutomationStart = 0
        }, channels == 6);
        var input = Filter(childSource, parentGraph, last - first, token, complex: true, inputChannels: channels, owner: owner, outputChannels: channels);
        await using var cursor = new Cursor(input, token, channels);
        // Prime the nested worker before the parent begins its leading gap.
        var n = (int)Math.Min(Block, last - first);
        var primed = await cursor.ReadAsync(n);
        await foreach (var silent in Silence(first, token, channels)) yield return silent;
        yield return primed;
        await foreach (var block in Take(cursor, last - first - n, token)) yield return block;
        await cursor.CompleteAsync();
        await foreach (var silent in Silence(total - last, token, channels)) yield return silent;
    }

    private static async IAsyncEnumerable<byte[]> ClipChain(IAsyncEnumerable<byte[]> source,
        RenderClip clip, double origin, long total, SessionFactory factory,
        [EnumeratorCancellation] CancellationToken token, int channels = 2)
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
        await using var cursor = new Cursor(source, token, channels);
        await foreach (var block in Take(cursor, first, token)) yield return block;
        if (session is not null)
        {
            await foreach (var block in ProcessSession(Take(cursor, last - first, token),
                session, last - first, token, channels))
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
        [EnumeratorCancellation] CancellationToken token, int channels = 2)
    {
        using var session = await factory(chain, clock, token);
        await foreach (var block in ProcessSession(source, session, frames, token, channels))
            yield return block;
    }

    private static async IAsyncEnumerable<byte[]> ProcessSession(IAsyncEnumerable<byte[]> source,
        IVst3StreamingSession session, long frames, [EnumeratorCancellation] CancellationToken token, int channels = 2)
    {
        if (session.Channels != channels) throw new InvalidDataException("VST3 session layout mismatch.");
        var frameBytes = Vst3StreamingProtocol.BytesPerFrame(channels);
        var compensation = new Vst3AdaptiveDelay(frames, session.Latency, channels);
        await using var cursor = new Cursor(source, token, channels);
        for (long remaining = frames; remaining > 0;)
        {
            var count = (int)Math.Min(Block, remaining);
            var input = await cursor.ReadAsync(count);
            byte[] result;
            using (RendererProfiler.Measure("VST3 worker block IPC and DSP"))
                result = await session.ProcessAsync(input, token);
            byte[] wet;
            using (RendererProfiler.Measure("VST3 delay compensation"))
                wet = compensation.Map(result, session.Latency);
            if (wet.Length > 0) yield return wet;
            remaining -= count;
        }
        await cursor.CompleteAsync();
        var silence = new byte[Block * frameBytes];
        while (compensation.FlushFrames is var count && count > 0)
        {
            if (compensation.Processed >= frames + Vst3StreamingProtocol.MaxLatency)
                throw new InvalidDataException("VST3 latency flush exceeded bounded history.");
            var result = await session.ProcessAsync(count == Block ? silence : new byte[count * frameBytes], token);
            var wet = compensation.Map(result, session.Latency);
            if (wet.Length > 0) yield return wet;
        }
        await session.CompleteAsync(token);
    }

    private static async IAsyncEnumerable<byte[]> Mix(IReadOnlyList<IAsyncEnumerable<byte[]>> sources,
        long frames, [EnumeratorCancellation] CancellationToken token, CancellationTokenSource? owner = null, int channels = 2)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var cursors = sources.Select(s => new Cursor(s, cancel.Token, channels)).ToArray();
        var completed = false;
        try
        {
            while (frames > 0)
            {
                token.ThrowIfCancellationRequested();
                var n = (int)Math.Min(Block, frames);
                var inputs = await ReadTogether(cursors.Select(c =>
                    (Func<CancellationToken, Task<byte[]>>)(_ => c.ReadAsync(n))), cancel, owner);
                var sum = new byte[n * channels * 4];
                for (var i = 0; i < n * channels; i++)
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
            await ReadTogether(cursors.Select(c => (Func<CancellationToken, Task<bool>>)(async _ =>
            { await c.CompleteAsync(); return true; })), cancel, owner);
            completed = true;
        }
        finally
        {
            if (!completed) owner?.Cancel();
            cancel.Cancel();
            foreach (var cursor in cursors)
                try { await cursor.DisposeAsync(); }
                catch (Exception ex) when (!completed) { DiagnosticsLog.LogIgnored("Audio mixer cursor cleanup", ex); }
        }
    }

    private static async IAsyncEnumerable<byte[]> Dry(RenderSequence sequence, double origin,
        double end, [EnumeratorCancellation] CancellationToken token, int channels = 2)
    {
        var position = origin;
        while (position < end - .25 / sequence.FramesPerSecond)
        {
            token.ThrowIfCancellationRequested();
            var window = TimelinePreviewGraph.Slice(sequence, position,
                RealtimeAudioMix.WindowSeconds(sequence, position, end), videoClock: false);
            var next = Math.Min(end, position + window.DurationSeconds);
            var frames = Samples(next) - Samples(position);
            if (frames <= 0) throw new InvalidDataException("Empty streaming audio window.");
            var audio = TimelinePreviewGraph.ForAudio(window);
            var script = Path.Combine(Path.GetTempPath(), "crypticvideo-vst3-stream-graph-" +
                Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                await File.WriteAllTextAsync(script, TimelinePreviewGraph.AudioFilter(audio, channels == 6), token);
                using var process = FfmpegTimelinePreviewPlayer.StartProcess(audio, script,
                    video: false, hardware: false, maxFrames: 0, floatAudio: true, audioChannels: channels);
                using var cancel = token.Register(() => ChildProcess.Kill(process));
                var errors = ChildProcess.ReadTailAsync(process.StandardError, ChildProcess.ErrorTailChars);
                try
                {
                    await foreach (var block in ReadPcm(process.StandardOutput.BaseStream, frames, true, token, channels: channels))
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
        string filters, long frames, [EnumeratorCancellation] CancellationToken token,
        bool complex = false, int inputChannels = 2, CancellationTokenSource? owner = null, int outputChannels = 2)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var info = new ProcessStartInfo(FfmpegMediaService.FindTool("ffmpeg"))
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin",
            "-threads", "1", "-filter_threads", "1", "-filter_complex_threads", "1",
            "-f", "f32le", "-ar", "48000", "-ac", inputChannels.ToString() })
            info.ArgumentList.Add(arg);
        if (inputChannels is 4 or 6 or 8)
        {
            info.ArgumentList.Add("-channel_layout");
            info.ArgumentList.Add(inputChannels == 4 ? "quad" : inputChannels == 6 ? "5.1" : "7.1");
        }
        info.ArgumentList.Add("-i");
        info.ArgumentList.Add("pipe:0");
        var tail = "aresample=48000,apad=whole_len=" + frames +
            ",atrim=end_sample=" + frames + ",asetpts=PTS-STARTPTS";
        var script = Path.Combine(Path.GetTempPath(), "crypticvideo-audio-stage-" +
            Guid.NewGuid().ToString("N") + ".txt");
        var graph = StageFilterGraph(filters, tail, complex);
        info.ArgumentList.Add("-/filter_complex");
        info.ArgumentList.Add(script);
        info.ArgumentList.Add("-map");
        info.ArgumentList.Add("[vstout]");
        foreach (var arg in new[] { "-f", "f32le", "-acodec", "pcm_f32le", "-ar", "48000",
            "-ac", outputChannels.ToString(), "-channel_layout", outputChannels == 6 ? "5.1" : "stereo", "pipe:1" }) info.ArgumentList.Add(arg);
        var completed = false;
        try
        {
            await File.WriteAllTextAsync(script, graph, cancel.Token);
            await foreach (var block in RunFilter(source, info, frames, cancel, token, owner, outputChannels))
                yield return block;
            completed = true;
        }
        finally
        {
            if (!completed) owner?.Cancel();
            Vst3HostClient.SafeDelete(script);
        }
    }

    internal static string StageFilterGraph(string filters, string tail, bool complex) =>
        complex ? filters + ";[aout]" + tail + "[vstout]" :
            "[0:a]" + filters + "," + tail + "[vstout]";

    internal static async IAsyncEnumerable<byte[]> RunFilter(IAsyncEnumerable<byte[]> source,
        ProcessStartInfo info, long frames, CancellationTokenSource cancel,
        [EnumeratorCancellation] CancellationToken token, CancellationTokenSource? owner = null, int channels = 2)
    {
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
            catch (Exception ex)
            {
                // Capture the real native error before cancellation races
                // a downstream pipe read (important for latency recovery).
                RememberFailure(owner, ex);
                // Otherwise apad could conceal a crashed upstream plug-in
                // by synthesizing silence for the rest of the timeline.
                owner?.Cancel();
                ChildProcess.Kill(child.Process);
                throw;
            }
        }
        var feed = Feed();
        var completed = false;
        try
        {
            await foreach (var block in ReadPcm(child.Process.StandardOutput.BaseStream, frames, false, cancel.Token, feed, channels))
                yield return block;
            await child.Process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, cancel.Token);
            await feed;
            await child.WaitForSuccessAsync("VST3 streaming filter failed", cancel.Token);
            completed = true;
        }
        finally
        {
            // Critical: cancel captured upstream tokens before awaiting the
            // feeding task. Local cancellation alone cannot interrupt a
            // fanout's upstream MoveNextAsync or a native chain's pipe read.
            if (!completed) owner?.Cancel();
            cancel.Cancel();
            ChildProcess.Kill(child.Process);
            try { await feed; }
            catch (Exception ex) { DiagnosticsLog.LogIgnored("VST3 streaming filter input cleanup", ex); }
        }
    }

    private static async IAsyncEnumerable<byte[]> ReadPcm(Stream stream, long frames, bool allowShort,
        [EnumeratorCancellation] CancellationToken token, Task? upstream = null, int channels = 2)
    {
        var frameBytes = Vst3StreamingProtocol.BytesPerFrame(channels);
        while (frames > 0)
        {
            if (upstream is { IsCompleted: true, IsCompletedSuccessfully: false }) await upstream;
            var n = (int)Math.Min(Block, frames);
            var block = new byte[n * frameBytes];
            var read = 0;
            while (read < block.Length)
            {
                var count = await stream.ReadAsync(block.AsMemory(read), token);
                if (count == 0) break;
                read += count;
            }
            if (read != block.Length && upstream is not null)
                await upstream.WaitAsync(TimeSpan.FromSeconds(3), token);
            if (upstream is { IsCompleted: true, IsCompletedSuccessfully: false }) await upstream;
            if (read != block.Length &&
                (!allowShort || read % frameBytes != 0 || frames - read / frameBytes > Rate / 100))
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
        private readonly int _frameBytes;
        public Cursor(IAsyncEnumerable<byte[]> source, CancellationToken token, int channels = 2)
        {
            _source = source.GetAsyncEnumerator(token);
            _frameBytes = Vst3StreamingProtocol.BytesPerFrame(channels);
        }
        public async Task<byte[]> ReadAsync(int frames)
        {
            var output = new byte[frames * _frameBytes];
            for (var filled = 0; filled < output.Length;)
            {
                if (_offset == _chunk.Length)
                {
                    if (!await _source.MoveNextAsync())
                        throw new EndOfStreamException("VST3 graph ended before its scheduled sample.");
                    _chunk = _source.Current;
                    _offset = 0;
                    if (_chunk.Length == 0 || _chunk.Length % _frameBytes != 0)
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
