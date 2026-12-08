using System.Diagnostics;
using NAudio.Wave;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// VST3 stage plan: clip chain → built-in track filters → track chain →
/// ducking and master filters → master chain. All audio is 48kHz stereo
/// floating-point PCM, and processing is performed in a disposable worker
/// process, never in the Avalonia editor. An edited audio snapshot can be
/// previewed/exported with the same prepared stems. Video is NOT re-encoded
/// during plugin preparation.
/// </summary>
internal sealed class Vst3PreparedAudio : IAsyncDisposable
{
    private readonly string? _folder;
    public RenderSequence Sequence { get; }
    internal Vst3PreparedAudio(RenderSequence sequence, string? folder)
    {
        Sequence = sequence;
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
        sequence.Clips.Any(c => c.NestedSequence is { } child && HasEffects(child));

    internal static async Task<Vst3PreparedAudio> PrepareAsync(
        RenderSequence input, CancellationToken token,
        IProgress<RenderProgress>? progress = null)
    {
        if (!HasEffects(input))
            return new Vst3PreparedAudio(input, null);
        if (!Vst3HostClient.Available)
            throw new InvalidOperationException(
                "This project contains enabled VST3 effects, but the isolated " +
                "VST3 worker is not installed. Install the optional worker or " +
                "bypass the effects; export cannot silently omit them.");
        var workspace = Path.Combine(Path.GetTempPath(),
            "crypticvideo-vst3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        try
        {
            var result = await PrepareInnerAsync(input, workspace, token, progress);
            return new Vst3PreparedAudio(result, workspace);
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

    private static bool Heard(RenderClip clip, RenderSequence sequence) =>
        clip.HasAudio &&
        (clip.IsAudio || string.IsNullOrEmpty(clip.LinkGroupId) ||
         !sequence.Clips.Any(other => other.IsAudio &&
             other.LinkGroupId == clip.LinkGroupId));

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
        IProgress<RenderProgress>? progress)
    {
        // Nested sequences are mixed as their own audio-bearing render
        // sources. Their VST3 processing must be prepared before the parent
        // graph, otherwise the parent would silently render their dry audio.
        var clips = new List<RenderClip>(original.Clips.Count + 8);
        foreach (var clip in original.Clips)
        {
            token.ThrowIfCancellationRequested();
            if (clip.NestedSequence is { } nested && HasEffects(nested))
            {
                var prepared = await PrepareInnerAsync(nested, workspace,
                    token, progress);
                clips.Add(clip with { NestedSequence = prepared });
            }
            else clips.Add(clip);
        }

        var source = original with { Clips = clips };
        var suffix = 0;
        string Temp(string name) => Path.Combine(workspace,
            (++suffix).ToString("000") + "-" + name + ".wav");
        var extra = new List<RenderClip>();
        for (var i = 0; i < clips.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var clip = clips[i];
            var chain = Vst3EffectRules.Active(clip.Vst3Effects);
            if (chain.Count == 0 || !Heard(clip, source)) continue;
            progress?.Report(new RenderProgress(0,
                "Preparing clip VST3 effects: " + clip.Name));
            var start = clip.Start;
            var isolated = clip with
            {
                Start = 0, LinkGroupId = "", TrackIndex = 0,
                VideoFadeLead = 0, AudioFadeLead = 0
            };
            var dry = Temp("clip-dry");
            var wet = Temp("clip-wet");
            await MixToWavAsync(Isolate(original, new[] { isolated },
                clip.Duration), dry, token);
            await Vst3HostClient.ProcessWavAsync(dry, wet, chain, workspace,
                automationOrigin: 0, clip.Duration, token);
            Vst3HostClient.SafeDelete(dry);

            if (clip.IsAudio)
                clips[i] = Stem(wet, clip.TrackIndex, start, clip.Duration,
                    clip.LinkGroupId);
            else
            {
                clips[i] = clip with { HasAudio = false };
                extra.Add(Stem(wet, clip.TrackIndex, start, clip.Duration));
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
            if (live.Length == 0) continue;
            progress?.Report(new RenderProgress(0,
                "Preparing track VST3 effects: " +
                (source.Tracks is { } tracks && track < tracks.Count
                    ? tracks[track].Name : "Track " + (track + 1))));
            // Include track's EQ, gain, compression and automation *before*
            // VST3. Other bus gain is zeroed but ducking remains downstream
            // and therefore still reacts to the prepared track's samples.
            var dry = Temp("track-dry");
            var wet = Temp("track-wet");
            var busStrips = strips.Select((strip, index) =>
                index == track ? strip : new AudioTrackSettings()).ToArray();
            var bus = Isolate(source, live,
                source.DurationSeconds, busStrips);
            await MixToWavAsync(bus, dry, token);
            await Vst3HostClient.ProcessWavAsync(dry, wet, chain,
                workspace, automationOrigin: 0, source.DurationSeconds, token);
            Vst3HostClient.SafeDelete(dry);
            // A baked bus has already applied its own built-in strip controls.
            strips[track] = NeutralStrip(strips[track]);
            var hidden = source.Clips.Where(c => c.TrackIndex == track).Select(c =>
                c.IsAudio && c.HasAudio
                    ? null
                    : c.HasAudio ? c with { HasAudio = false } : c).Where(
                    c => c is not null).Select(c => c!).ToList();
            var untouched = source.Clips.Where(c => c.TrackIndex != track);
            hidden.AddRange(untouched);
            hidden.Add(Stem(wet, track, 0, source.DurationSeconds));
            source = source with { Clips = hidden.ToArray(),
                AudioTracks = strips.ToArray() };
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
            }, dry, token);
            await Vst3HostClient.ProcessWavAsync(dry, wet, master,
                workspace, automationOrigin: 0, source.DurationSeconds, token);
            Vst3HostClient.SafeDelete(dry);
            var audioIndex = source.Tracks is { } tracks
                ? Enumerable.Range(0, tracks.Count)
                    .Where(i => tracks[i].Kind == TimelineTrackKind.Audio)
                    .DefaultIfEmpty(strips.Length - 1).Last()
                : strips.Length - 1;
            audioIndex = Math.Max(0, audioIndex);
            var rendered = source.Clips.Where(c => !c.IsAudio)
                .Select(c => c with { HasAudio = false })
                .Append(Stem(wet, audioIndex, 0, source.DurationSeconds))
                .ToArray();
            source = source with
            {
                Clips = rendered,
                AudioTracks = strips.Select(_ => new AudioTrackSettings()).ToArray(),
                MasterAudio = NeutralMaster
            };
        }
        return source;
    }

    private static async Task MixToWavAsync(RenderSequence slice,
        string output, CancellationToken token)
    {
        using var admission = await GlobalResourceManager.Shared.AcquireAsync(
            GlobalResourceManager.Priority.Visible, 1, 1, token, "VST3 audio stem preparation");
        token = admission.Token;
        var script = Path.Combine(Path.GetTempPath(),
            "crypticvideo-vst3-graph-" + Guid.NewGuid().ToString("N") + ".txt");
        Process? process = null;
        try
        {
            await File.WriteAllTextAsync(script,
                TimelinePreviewGraph.AudioFilter(slice), token);
            process = FfmpegTimelinePreviewPlayer.StartProcess(slice, script,
                video: false, hardware: false, maxFrames: 0, floatAudio: true);
            using var cancellation = token.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            });
            var stderr = process.StandardError.ReadToEndAsync(token);
            await using (var target = new FileStream(output, FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 65536, useAsync: true))
            using (var wave = new WaveFileWriter(target,
                WaveFormat.CreateIeeeFloatWaveFormat(48000, 2)))
                await process.StandardOutput.BaseStream.CopyToAsync(wave, token);
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0)
            {
                var detail = await stderr;
                throw new InvalidOperationException(
                    "Audio stem FFmpeg failed: " +
                    detail[..Math.Min(1000, detail.Length)]);
            }
        }
        finally
        {
            if (process is not null)
            {
                try { await ChildProcess.StopAndWaitAsync(process); }
                finally { process.Dispose(); }
            }
            Vst3HostClient.SafeDelete(script);
        }
    }
}
