using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal static class AudioStemExportService
{
    internal sealed record Stem(string File, string Kind, string Id, string Name,
        int Channels, int? Track = null, string? Bus = null);

    internal static IReadOnlyList<Stem> Plan(RenderSequence sequence, bool tracks, bool buses,
        AudioDeliveryLayout layout)
    {
        var result = new List<Stem> { new("00-master.wav", "master", "Master", "Master",
            layout == AudioDeliveryLayout.Surround51 ? 6 : 2) };
        if (tracks)
        {
            var definitions = sequence.Tracks;
            var count = definitions?.Count ?? sequence.AudioTracks?.Count ?? 0;
            for (int i = 0; i < count; i++)
            {
                var name = definitions is not null ? definitions[i].Name : "Track " + (i + 1);
                result.Add(new($"track-{i + 1:00}-{SafeName(name)}.wav", "track",
                    definitions is not null ? definitions[i].Id : (i + 1).ToString(CultureInfo.InvariantCulture),
                    name, layout == AudioDeliveryLayout.Surround51 && NativeSurroundRouting.IsTrack(sequence, i) ? 6 : 2, Track: i));
            }
        }
        if (buses)
        {
            var bank = sequence.MasterAudio?.Buses ?? new MixerBusBank();
            int i = 0;
            foreach (var id in bank.Ids())
            {
                var name = bank.Name(id);
                result.Add(new($"bus-{++i:00}-{SafeName(name)}.wav", "submix",
                    id, name, layout == AudioDeliveryLayout.Surround51 && NativeSurroundRouting.IsBus(sequence, id) ? 6 : 2, Bus: id));
            }
        }
        return result;
    }

    private static string SafeName(string name)
    {
        // Portable Windows-safe ASCII names; the numeric prefix prevents
        // collisions even for identical custom names or reserved device names.
        var value = new string(name.Select(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_'
            ? c : '-').Take(48).ToArray()).Trim('-');
        return value.Length == 0 ? "audio" : value;
    }

    internal static async Task<string> ExportAsync(RenderSequence source, string parent,
        bool tracks, bool buses, AudioDeliveryLayout layout,
        IProgress<RenderProgress>? progress, CancellationToken token)
    {
        if (!Enum.IsDefined(layout) || !double.IsFinite(source.DurationSeconds) ||
            source.DurationSeconds <= 0 || source.DurationSeconds > 86400)
            throw new ArgumentException("Invalid audio delivery length or layout.");
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException(parent);
        if (layout == AudioDeliveryLayout.Surround51) NativeSurroundRouting.Validate(source);
        var master = source.MasterAudio ?? new MasterAudioSettings();
        // Master inserts are processed on the selected delivery layout.
        var plan = Plan(source, tracks, buses, layout);
        var frameCount = checked((long)Math.Round(source.DurationSeconds * 48000));
        var staging = Path.Combine(parent, ".crypticvideo-stems-" + Guid.NewGuid().ToString("N"));
        var destination = Path.Combine(parent, "Audio stems-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss",
            CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(staging);
        try
        {
            // Prepare each clip, track and submix chain once. Keep master
            // inserts out of the reusable snapshot, then apply them only to
            // the full master (never to a track or submix stem).
            await using var prepared = await Vst3AudioPreparation.PrepareAsync(source with
            {
                MasterAudio = master with { Vst3Effects = null }
            }, token, progress, surround: layout == AudioDeliveryLayout.Surround51);
            var mix = prepared.Sequence;
            for (int i = 0; i < plan.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var stem = plan[i];
                progress?.Report(new RenderProgress(i / (double)plan.Count,
                    "Exporting " + stem.Kind + ": " + stem.Name));
                var target = Path.Combine(staging, stem.File);
                if (stem.Kind == "master" && Vst3EffectRules.Active(master.Vst3Effects).Count > 0)
                {
                    await using var wet = await Vst3AudioPreparation.PrepareAsync(mix with
                    {
                        MasterAudio = (mix.MasterAudio ?? new MasterAudioSettings()) with
                            { Vst3Effects = master.Vst3Effects }
                    }, token, progress, surround: layout == AudioDeliveryLayout.Surround51);
                    await WriteAsync(wet.Sequence, target, layout, frameCount, token);
                }
                else
                {
                    var tapped = mix with
                    {
                        RoutingTrackTap = stem.Track, RoutingTap = stem.Bus,
                        RoutingTapPostFader = stem.Bus is not null
                    };
                    await WriteAsync(tapped, target, stem.Channels == 6 ? AudioDeliveryLayout.Surround51 :
                        AudioDeliveryLayout.Stereo, frameCount, token);
                }
            }
            await File.WriteAllTextAsync(Path.Combine(staging, "manifest.json"),
                JsonSerializer.Serialize(new
                {
                    Version = 1, SampleRate = 48000, Frames = frameCount,
                    Format = "WAV PCM 24-bit (RF64 when needed)", Layout = layout.ToString(),
                    Note = "Track and bus stems are post-fader taps; upstream and downstream stems overlap and must not all be summed. Master includes master processing. All files start at sequence zero.",
                    Stems = plan
                }, new JsonSerializerOptions { WriteIndented = true }), token);
            token.ThrowIfCancellationRequested();
            Directory.Move(staging, destination);
            progress?.Report(new RenderProgress(1, "Audio stems complete"));
            return destination;
        }
        catch
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static async Task VerifyAsync(string target, int channels, long frames, CancellationToken token)
    {
        var info = new ProcessStartInfo(FfmpegMediaService.FindTool("ffprobe"))
        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-v", "error", "-select_streams", "a:0", "-show_entries",
            "stream=channels,sample_rate,bits_per_sample,duration_ts,time_base,channel_layout", "-of", "json", target })
            info.ArgumentList.Add(arg);
        await using var child = await ChildProcess.StartScheduledAsync(info, "Audio stem verification", token,
            GlobalResourceManager.Priority.Visible);
        var result = await child.Process.StandardOutput.ReadToEndAsync(child.ExecutionToken);
        await child.WaitForSuccessAsync("Audio stem verification failed", child.ExecutionToken);
        using var document = JsonDocument.Parse(result);
        var stream = document.RootElement.GetProperty("streams")[0];
        if (stream.GetProperty("channels").GetInt32() != channels ||
            stream.GetProperty("sample_rate").GetString() != "48000" ||
            stream.GetProperty("bits_per_sample").GetInt32() != 24 ||
            stream.GetProperty("time_base").GetString() != "1/48000" ||
            stream.GetProperty("duration_ts").GetInt64() != frames ||
            (channels == 6 && stream.GetProperty("channel_layout").GetString() != "5.1"))
            throw new InvalidDataException("Audio stem channel format or sample count differs from its manifest.");
    }

    private static async Task WriteAsync(RenderSequence sequence, string target,
        AudioDeliveryLayout layout, long frames, CancellationToken token)
    {
        var audio = TimelinePreviewGraph.ForAudio(sequence);
        var settings = new ExportSettings("audio.mp4", "mpeg4", audio.Settings.Width,
            audio.Settings.Height, 8000, AudioLayout: layout);
        var graph = TimelineRenderService.BuildFilterGraph(audio, settings,
            includeVideo: false, padAudio: true);
        if (!graph.EndsWith("[aout]", StringComparison.Ordinal))
            throw new InvalidOperationException("Audio stem graph is missing its final pad.");
        graph = graph[..^6] + "[stemraw];[stemraw]apad=whole_len=" +
            frames.ToString(CultureInfo.InvariantCulture) + ",atrim=end_sample=" +
            frames.ToString(CultureInfo.InvariantCulture) + ",asetpts=PTS-STARTPTS[aout]";
        var script = Path.Combine(Path.GetTempPath(), "crypticvideo-stem-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            await File.WriteAllTextAsync(script, graph, token);
            var info = new ProcessStartInfo(FfmpegMediaService.FindTool("ffmpeg"))
            {
                RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
            };
            foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-threads", "1",
                "-filter_complex_threads", "1" }) info.ArgumentList.Add(arg);
            TimelineRenderService.AppendExportInputs(info, audio, prepareVideoClock: false);
            foreach (var arg in new[] { "-/filter_complex", script, "-map", "[aout]", "-vn",
                "-c:a", "pcm_s24le", "-ar", "48000", "-ac", settings.AudioChannels.ToString(CultureInfo.InvariantCulture),
                "-rf64", "auto", "-f", "wav", "-n", target }) info.ArgumentList.Add(arg);
            await using (var child = await ChildProcess.StartScheduledAsync(info, "Audio stem export", token,
                GlobalResourceManager.Priority.Visible, executionLimit: TimeSpan.FromHours(24)))
                await child.WaitForSuccessAsync("Audio stem export failed", child.ExecutionToken);
            token.ThrowIfCancellationRequested();
            if (!File.Exists(target) || new FileInfo(target).Length < checked(frames * settings.AudioChannels * 3 + 44))
                throw new IOException("Audio stem is shorter than its scheduled sample length.");
            await VerifyAsync(target, settings.AudioChannels, frames, token);
        }
        finally { Vst3HostClient.SafeDelete(script); }
    }
}
