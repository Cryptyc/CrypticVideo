using System.Diagnostics;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// VST3 stage plan: clip chain → built-in track filters → track chain →
/// ducking and master filters → master chain. Intermediates are 48kHz stereo
/// or discrete 5.1 float PCM, and native processing uses a disposable worker
/// process, never in the Avalonia editor. An edited audio snapshot can be
/// previewed/exported with the same prepared stems. Video is NOT re-encoded
/// during plugin preparation.
/// </summary>
internal sealed class Vst3PreparedAudio : IAsyncDisposable
{
    private readonly string? _folder;
    public RenderSequence Sequence { get; }
    public long RecoveredFrames { get; }
    internal Vst3PreparedAudio(RenderSequence sequence, string? folder, long recoveredFrames = 0)
    {
        Sequence = sequence;
        RecoveredFrames = recoveredFrames;
        _folder = folder;
    }
    public ValueTask DisposeAsync()
    {
        if (_folder is not null)
        {
            try { Directory.Delete(_folder, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return ValueTask.CompletedTask;
    }
}

internal static class Vst3AudioPreparation
{
    internal static bool HasEffects(RenderSequence sequence) =>
        sequence.Clips.Any(c => c.HasAudio &&
            Vst3EffectRules.Active(c.Vst3Effects).Count > 0) ||
        sequence.AudioTracks?.Any(s => Vst3EffectRules.Active(
            s.Vst3Effects).Count > 0) == true ||
        Vst3EffectRules.Active(sequence.MasterAudio?.Vst3Effects).Count > 0 ||
        (sequence.MasterAudio?.Buses is { } bank && bank.Ids().Any(id =>
            Vst3EffectRules.Active(bank.Get(id).Vst3Effects).Count > 0)) ||
        sequence.Clips.Any(c => c.NestedSequence is { } child && HasEffects(child));

    internal static bool HasStatefulRestoration(RenderSequence sequence) =>
        sequence.Clips.Any(c => c.HasAudio && (DialogueCleanupFilterBuilder.RequiresContinuousHistory(c.Effects.DialogueCleanup) ||
            c.NestedSequence is { } child && HasStatefulRestoration(child)));

    internal static async Task<Vst3PreparedAudio> PrepareAsync(
        RenderSequence input, CancellationToken token,
        IProgress<RenderProgress>? progress = null, bool prepareRestoration = false, bool surround = false, bool recoverPreview = false)
    {
        if (surround) NativeSurroundRouting.Validate(input);
        if (!HasEffects(input) && !(prepareRestoration && HasStatefulRestoration(input)))
            return new Vst3PreparedAudio(input, null);
        if (HasEffects(input) && !Vst3HostClient.Available)
            throw new InvalidOperationException(
                "This project contains enabled VST3 effects, but the isolated " +
                "VST3 worker is not installed. Install the optional worker or " +
                "bypass the effects; export cannot silently omit them.");
        var workspace = Path.Combine(Path.GetTempPath(),
            "crypticvideo-vst3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        try
        {
            long recovered = 0;
            var result = await PrepareInnerAsync(input, workspace, token, progress, prepareRestoration, surround,
                recoverPreview, frames => recovered = checked(recovered + frames));
            return new Vst3PreparedAudio(result, workspace, recovered);
        }
        catch
        {
            try { Directory.Delete(workspace, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static readonly MasterAudioSettings NeutralMaster = new(
        GainDb: 0, LimiterEnabled: false, LoudnessNormalizeEnabled: false);

    private static AudioTrackSettings NeutralStrip(AudioTrackSettings original) =>
        new(Mute: original.Mute, Solo: original.Solo,
            DuckingEnabled: original.DuckingEnabled,
            DuckThresholdDb: original.DuckThresholdDb,
            DuckRatio: original.DuckRatio,
            DuckAttackMs: original.DuckAttackMs,
            DuckReleaseMs: original.DuckReleaseMs);

    internal static AudioTrackSettings RestorePreparedStrip(AudioTrackSettings original)
    {
        var beforeFader = AudioRoutingGraph.NativeBeforeFader(original);
        return NeutralStrip(original) with
        {
            GainDb = beforeFader ? original.GainDb : 0,
            Pan = beforeFader ? original.Pan : 0,
            GainAutomation = beforeFader ? original.GainAutomation : null,
            PanAutomation = beforeFader ? original.PanAutomation : null,
            Routing = original.Routing is { } route
                ? route with { ChannelMapping = MixerChannelMapping.Stereo } : null
        };
    }

    internal static bool Heard(RenderClip clip, RenderSequence sequence) =>
        clip.HasAudio &&
        (clip.IsAudio || string.IsNullOrEmpty(clip.LinkGroupId) ||
         !sequence.Clips.Any(other => other.IsAudio &&
             other.LinkGroupId == clip.LinkGroupId));

    internal static RenderClip SuppressLinkedEmbeddedAudio(RenderClip clip, RenderSequence sequence) =>
        clip.HasAudio && !Heard(clip, sequence) ? clip with { HasAudio = false } : clip;

    private static RenderClip Stem(string path, int track, double start,
        double duration, string linkGroupId = "") =>
        new("VST3 audio stem", path, track, start, duration, 0,
            new ClipEffects(), true, true, linkGroupId,
            Array.Empty<ClipKeyframe>(), VideoTransitionKind.None, 0, 0,
            AudioTransitionKind.None, 0, 0);

    private static RenderSequence Isolate(RenderSequence sequence,
        IReadOnlyList<RenderClip> clips, double duration,
        IReadOnlyList<AudioTrackSettings>? strips = null)
        => sequence with
        {
            Clips = clips, DurationSeconds = duration,
            AudioTracks = strips, MasterAudio = NeutralMaster,
            Tracks = null, AudioAutomationStart = 0
        };

    private static async Task<RenderSequence> PrepareInnerAsync(
        RenderSequence original, string workspace, CancellationToken token,
        IProgress<RenderProgress>? progress, bool prepareRestoration, bool surround,
        bool recoverPreview, Action<long> reportRecovery)
    {
        // Nested sequences are mixed as their own audio-bearing render
        // sources. Their VST3 processing must be prepared before the parent
        // graph, otherwise the parent would silently render their dry audio.
        var clips = new List<RenderClip>(original.Clips.Count + 8);
        foreach (var originalClip in original.Clips)
        {
            // Freeze linked-audio suppression before replacing track clips with
            // wet stems. A later render must never resurrect the original embedded
            // stream because its linked audio companion was bounced away.
            var clip = SuppressLinkedEmbeddedAudio(originalClip, original);
            token.ThrowIfCancellationRequested();
            if (clip.NestedSequence is { } nested && (HasEffects(nested) ||
                prepareRestoration && HasStatefulRestoration(nested)))
            {
                var prepared = await PrepareInnerAsync(nested, workspace,
                    token, progress, prepareRestoration, surround && NativeSurroundRouting.IsTrack(original, clip.TrackIndex), recoverPreview, reportRecovery);
                clips.Add(clip with { NestedSequence = prepared });
            }
            else clips.Add(clip);
        }

        var source = original with { Clips = clips };
        // Each recursive sequence needs its own namespace. Sibling and
        // parent bounces must never overwrite or delete a child wet stem.
        string Temp(string name) => Path.Combine(workspace,
            Guid.NewGuid().ToString("N") + "-" + name + ".wav");
        var extra = new List<RenderClip>();
        for (var i = 0; i < clips.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var clip = clips[i];
            var chain = Vst3EffectRules.Active(clip.Vst3Effects);
            var restore = prepareRestoration && DialogueCleanupFilterBuilder.RequiresContinuousHistory(clip.Effects.DialogueCleanup);
            if ((!restore && chain.Count == 0) || !Heard(clip, source)) continue;
            progress?.Report(new RenderProgress(0,
                "Preparing continuous clip audio: " + clip.Name));
            var start = clip.Start;
            var isolated = clip with
            {
                Start = 0, LinkGroupId = "", TrackIndex = 0,
                VideoFadeLead = 0, AudioFadeLead = 0
            };
            var dry = Temp("clip-dry");
            var wet = Temp("clip-wet");
            var native = surround && NativeSurroundRouting.IsTrack(original, clip.TrackIndex);
            var isolatedStrips = native ? new[] { new AudioTrackSettings(Routing:
                new TrackAudioRouting(MasterSpeaker: MixerSpeakerPosition.Source51)) } : null;
            await MixToWavAsync(Isolate(original, new[] { isolated },
                clip.Duration, isolatedStrips), dry, token, native);
            if (chain.Count > 0)
            {
                reportRecovery(await Vst3HostClient.ProcessWavAsync(dry, wet, chain, workspace,
                    automationOrigin: 0, clip.Duration, token, native ? 6 : 2, recoverPreview));
                Vst3HostClient.SafeDelete(dry);
            }
            else wet = dry; // Already processed continuously by the complete clip graph.

            if (clip.IsAudio)
                clips[i] = Stem(wet, clip.TrackIndex, start, clip.Duration,
                    clip.LinkGroupId) with { SourceAudioLayout = native ? "5.1" : "stereo" };
            else
            {
                clips[i] = clip with { HasAudio = false };
                extra.Add(Stem(wet, clip.TrackIndex, start, clip.Duration) with { SourceAudioLayout = native ? "5.1" : "stereo" });
            }
        }
        clips.AddRange(extra);
        source = original with { Clips = clips.ToArray() };
        var strips = (source.AudioTracks ??
            Enumerable.Range(0, source.Tracks?.Count ?? 5)
                .Select(_ => new AudioTrackSettings()).ToArray()).ToArray();
        for (var track = 0; track < strips.Length; track++)
        {
            token.ThrowIfCancellationRequested();
            var chain = Vst3EffectRules.Active(strips[track].Vst3Effects);
            if (chain.Count == 0) continue;
            var live = source.Clips.Where(c => c.TrackIndex == track &&
                Heard(c, source)).ToArray();
            if (live.Length == 0)
            {
                // This inactive chain has no input and must not be discovered
                // again when the prepared snapshot is handed to another stage.
                strips[track] = strips[track] with { Vst3Effects = null };
                continue;
            }
            progress?.Report(new RenderProgress(0,
                "Preparing track VST3 effects: " +
                (source.Tracks is { } tracks && track < tracks.Count
                    ? tracks[track].Name : "Track " + (track + 1))));
            // Include track's EQ, gain, compression and automation *before*
            // VST3. Other bus gain is zeroed but ducking remains downstream
            // and therefore still reacts to the prepared track's samples.
            var dry = Temp("track-dry");
            var wet = Temp("track-wet");
            // Preserve legacy post-fader native chains unless this track
            // actually has a pre-fader send. Speaker-only routing cannot
            // change the processing order or drop the explicit destination.
            var originalStrip = strips[track];
            var native = surround && NativeSurroundRouting.IsTrack(source, track);
            var beforeFader = AudioRoutingGraph.NativeBeforeFader(originalStrip);
            var stageStrip = originalStrip with
            {
                Mute = false, Solo = false, DuckingEnabled = false,
                Routing = new TrackAudioRouting(ChannelMapping:
                    originalStrip.Routing?.ChannelMapping ?? MixerChannelMapping.Stereo,
                    MasterSpeaker: native ? MixerSpeakerPosition.Source51 : MixerSpeakerPosition.FrontStereo)
            };
            if (beforeFader) stageStrip = stageStrip with
            {
                GainDb = 0, Pan = 0, GainAutomation = null, PanAutomation = null
            };
            var busStrips = strips.Select((strip, index) =>
                index == track ? stageStrip : new AudioTrackSettings()).ToArray();
            var bus = Isolate(source, live,
                source.DurationSeconds, busStrips) with { AudioAutomationStart = source.AudioAutomationStart };
            await MixToWavAsync(bus, dry, token, native);
            reportRecovery(await Vst3HostClient.ProcessWavAsync(dry, wet, chain,
                workspace, automationOrigin: source.AudioAutomationStart, source.DurationSeconds, token, native ? 6 : 2, recoverPreview));
            Vst3HostClient.SafeDelete(dry);
            // A baked bus has already applied its own built-in strip controls.
            strips[track] = RestorePreparedStrip(originalStrip);
            var hidden = source.Clips.Where(c => c.TrackIndex == track).Select(c =>
                c.IsAudio && c.HasAudio
                    ? null
                    : c.HasAudio ? c with { HasAudio = false } : c).Where(
                    c => c is not null).Select(c => c!).ToList();
            var untouched = source.Clips.Where(c => c.TrackIndex != track);
            hidden.AddRange(untouched);
            hidden.Add(Stem(wet, track, 0, source.DurationSeconds) with { SourceAudioLayout = native ? "5.1" : "stereo" });
            source = source with { Clips = hidden.ToArray(),
                AudioTracks = strips.ToArray() };
        }

        source = source with { AudioTracks = strips.ToArray() };
        // Bounce bus inserts in dependency order. The dry branch is consumed
        // by a muted original bus; a neutral synthetic track carries the
        // time-aligned wet signal through its bus fader to the next bus.
        if (source.MasterAudio?.Buses is { } bank && bank.Ids().Any(id =>
                Vst3EffectRules.Active(bank.Get(id).Vst3Effects).Count > 0) && TimelineRenderService.HasAudio(source))
        {
            var order = bank.Ordered() ?? throw new InvalidOperationException("Invalid mixer bus graph.");
            foreach (var id in order)
            {
                token.ThrowIfCancellationRequested();
                var settings = bank.Get(id);
                var chain = Vst3EffectRules.Active(settings.Vst3Effects);
                if (settings.Mute || chain.Count == 0 || !AudioRoutingGraph.ConnectedBuses(source).Contains(id)) continue;
                progress?.Report(new RenderProgress(0, "Preparing submix VST3 effects: " + bank.Name(id)));
                var native = surround && NativeSurroundRouting.IsBus(source, id);
                var dry = Temp("submix-dry");
                var wet = Temp("submix-wet");
                await MixToWavAsync(source with
                {
                    RoutingTap = id, RoutingTapPostFader = false, RoutingTrackTap = null,
                    MasterAudio = NeutralMaster with { Buses = bank }
                }, dry, token, native);
                reportRecovery(await Vst3HostClient.ProcessWavAsync(dry, wet, chain, workspace,
                    automationOrigin: source.AudioAutomationStart, source.DurationSeconds, token, native ? 6 : 2, recoverPreview));
                Vst3HostClient.SafeDelete(dry);
                var index = strips.Length;
                var solo = strips.Any(s => s.Solo);
                strips = strips.Append(new AudioTrackSettings(Solo: solo, GainDb: settings.GainDb,
                    Routing: new TrackAudioRouting(OutputBusId: settings.OutputBusId, MasterSpeaker: native ? MixerSpeakerPosition.Source51 : settings.MasterSpeaker,
                        SurroundPan: settings.SurroundPan))).ToArray();
                bank = bank.Set(id, settings with { Mute = true, Vst3Effects = null });
                var wetTracks = (source.PreparedBusTracks ?? new Dictionary<string, int>())
                    .ToDictionary(pair => pair.Key, pair => pair.Value);
                wetTracks[id] = index;
                source = source with
                {
                    Clips = source.Clips.Append(Stem(wet, index, 0, source.DurationSeconds) with { SourceAudioLayout = native ? "5.1" : "stereo" }).ToArray(),
                    AudioTracks = strips,
                    OriginalAudioStripCount = source.OriginalAudioStripCount ?? index,
                    PreparedBusTracks = wetTracks,
                    MasterAudio = source.MasterAudio! with { Buses = bank }
                };
            }
            // No enabled insert may survive preparation, including muted buses.
            source = source with { MasterAudio = source.MasterAudio! with { Buses = bank.WithoutPlugins() } };
        }

        var master = Vst3EffectRules.Active(source.MasterAudio?.Vst3Effects);
        if (master.Count > 0 && TimelineRenderService.HasAudio(source))
        {
            progress?.Report(new RenderProgress(0,
                "Preparing master bus VST3 effects…"));
            var dry = Temp("master-dry");
            var wet = Temp("master-wet");
            await MixToWavAsync(source with
            {
                MasterAudio = source.MasterAudio is { } mix
                    ? mix with { Vst3Effects = null } : NeutralMaster
            }, dry, token, surround);
            reportRecovery(await Vst3HostClient.ProcessWavAsync(dry, wet, master,
                workspace, automationOrigin: source.AudioAutomationStart, source.DurationSeconds, token, surround ? 6 : 2, recoverPreview));
            Vst3HostClient.SafeDelete(dry);
            var audioIndex = source.Tracks is { } tracks
                ? Enumerable.Range(0, tracks.Count)
                    .Where(i => tracks[i].Kind == TimelineTrackKind.Audio)
                    .DefaultIfEmpty(strips.Length - 1).Last()
                : strips.Length - 1;
            audioIndex = Math.Max(0, audioIndex);
            var rendered = source.Clips.Where(c => !c.IsAudio)
                .Select(c => c with { HasAudio = false })
                .Append(Stem(wet, audioIndex, 0, source.DurationSeconds) with { SourceAudioLayout = surround ? "5.1" : "stereo" })
                .ToArray();
            source = source with
            {
                Clips = rendered,
                AudioTracks = strips.Select((_, i) => surround && i == audioIndex
                    ? new AudioTrackSettings(Routing: new TrackAudioRouting(MasterSpeaker: MixerSpeakerPosition.Source51))
                    : new AudioTrackSettings()).ToArray(),
                MasterAudio = NeutralMaster, PreparedBusTracks = null, OriginalAudioStripCount = null
            };
        }
        return source with
        {
            Clips = source.Clips.Select(c => c with { Vst3Effects = null }).ToArray(),
            AudioTracks = source.AudioTracks?.Select(s => s with { Vst3Effects = null }).ToArray(),
            MasterAudio = source.MasterAudio is { } preparedMaster ? preparedMaster with
            {
                Vst3Effects = null, Buses = preparedMaster.Buses?.WithoutPlugins()
            } : null
        };
    }

    private static async Task MixToWavAsync(RenderSequence slice,
        string output, CancellationToken token, bool surround = false)
    {
        var script = Path.Combine(Path.GetTempPath(),
            "crypticvideo-vst3-graph-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            var frames = Vst3PcmWave.Frames(slice.DurationSeconds);
            Vst3PcmWave.CheckFreeSpace(output, frames, surround ? 6 : 2);
            var graph = TimelinePreviewGraph.AudioFilter(slice, surround);
            if (!graph.EndsWith("[aout]", StringComparison.Ordinal))
                throw new InvalidDataException("VST3 audio graph has no final output.");
            // Match the worker contract on an integer sample clock, including
            // non-integer frame rates and short decoded source tails.
            var length = frames.ToString(System.Globalization.CultureInfo.InvariantCulture);
            graph = graph[..^6] + "[vstraw];[vstraw]apad=whole_len=" + length +
                ",atrim=end_sample=" + length + ",asetpts=PTS-STARTPTS[aout]";
            await File.WriteAllTextAsync(script, graph, token);
            await using var child = await ChildProcess.StartScheduledTrackedAsync(
                () => FfmpegTimelinePreviewPlayer.StartProcess(slice, script,
                    video: false, hardware: false, maxFrames: 0, floatAudio: true, audioChannels: surround ? 6 : 2),
                "VST3 audio stem preparation", token, GlobalResourceManager.Priority.Visible,
                drainErrors: false, executionLimit: TimeSpan.FromHours(24));
            token = child.ExecutionToken;
            var process = child.Process;
            var stderr = process.StandardError.ReadToEndAsync(token);
            await using (var target = new FileStream(output, FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                Vst3PcmWave.WriteHeader(target, frames, surround ? 6 : 2);
                await process.StandardOutput.BaseStream.CopyToAsync(target, token);
            }
            await process.WaitForExitAsync(token);
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
            {
                var detail = await stderr;
                throw new InvalidOperationException(
                    "Audio stem FFmpeg failed: " +
                    detail[..Math.Min(1000, detail.Length)]);
            }
            await stderr;
            Vst3PcmWave.Validate(output, frames, surround ? 6 : 2);
        }
        finally
        {
            Vst3HostClient.SafeDelete(script);
        }
    }
}
