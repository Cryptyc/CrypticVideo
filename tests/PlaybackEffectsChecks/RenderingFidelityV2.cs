using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Tests;

/// <summary>Real media, actual production still decoder and MP4 exporter.
/// A software-only result must never be presented as hardware acceptance.
/// The legacy eight-scene native parity matrix remains a separate gate.</summary>
internal static class RenderingFidelityV2
{
    private const int Width = RenderingFidelityService.Width;
    private const int Height = RenderingFidelityService.Height;
    private static readonly RenderingFidelityService.Limits EncodedLimits = new(10, 35, 10);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private sealed record Scene(string Name, EditorProject Project, long[] Frames,
        VideoColourSpace Output, bool Native, bool Audio);
    private sealed record Sample(long Frame, double Seconds, string ReferenceSha256,
        string PreviewSha256, string ReloadSha256, string DeliverySha256,
        RenderingFidelityService.Difference PreviewVsReference,
        RenderingFidelityService.Difference DeliveryVsReference,
        RenderingFidelityService.Difference PreviewVsDelivery, bool ReloadExact);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string Hash(byte[] pixels) => Convert.ToHexString(SHA256.HashData(pixels));
    private static string Hash(string text) => Hash(Encoding.UTF8.GetBytes(text));
    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static string Field(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.ToString() : "";
    private static long Integer(JsonElement element, string name) =>
        long.Parse(Field(element, name), CultureInfo.InvariantCulture);
    private static double Decimal(JsonElement element, string name) =>
        double.Parse(Field(element, name), CultureInfo.InvariantCulture);

    private static ProcessStartInfo Command(string tool, IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo
        {
            FileName = FfmpegMediaService.FindTool(tool), UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        return info;
    }

    private static async Task<string> TextAsync(string tool, CancellationToken token,
        params string[] arguments)
    {
        await using var child = await ChildProcess.StartScheduledAsync(Command(tool, arguments),
            "Fidelity 2.0 " + tool, token, GlobalResourceManager.Priority.Normal,
            executionLimit: TimeSpan.FromMinutes(3));
        var output = await child.Process.StandardOutput.ReadToEndAsync(child.ExecutionToken);
        await child.WaitForSuccessAsync("Fidelity 2.0 " + tool, child.ExecutionToken);
        return output;
    }

    private static async Task<MediaAsset> FixtureAsync(string folder, string name,
        int rate, VideoColourSpace profile, bool audio, CancellationToken token)
    {
        var hdr = VideoColourManagement.Hdr(profile);
        var path = Path.Combine(folder, name + (hdr ? ".mkv" : ".mp4"));
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin",
            "-filter_threads", "2", "-f", "lavfi", "-i",
            $"testsrc2=size={Width}x{Height}:rate={rate}:duration=4" };
        if (audio)
            args.AddRange(new[] { "-f", "lavfi", "-i", "sine=frequency=997:sample_rate=48000:duration=4",
                "-map", "0:v:0", "-map", "1:a:0", "-c:a", "aac", "-b:a", "192k" });
        else args.Add("-an");
        if (hdr)
            args.AddRange(new[] { "-vf", "zscale=pin=bt709:tin=bt709:min=bt709:rin=limited:" +
                "p=bt2020:t=" + VideoColourManagement.TransferTag(profile) +
                ":m=bt2020nc:r=limited:npl=203,format=yuv420p10le",
                "-c:v", "ffv1", "-pix_fmt", "yuv420p10le" });
        else args.AddRange(new[] { "-c:v", "libx264", "-preset", "fast", "-crf", "15", "-pix_fmt", "yuv420p" });
        args.AddRange(new[] { "-threads", "2", "-color_primaries", VideoColourManagement.PrimariesTag(profile),
            "-color_trc", VideoColourManagement.TransferTag(profile),
            "-colorspace", VideoColourManagement.MatrixTag(profile), "-color_range", "tv", "-y", path });
        await TextAsync("ffmpeg", token, args.ToArray());
        var asset = await FfmpegMediaService.ProbeAsync(path, token);
        Require(asset.HasVideo && asset.HasAudio == audio &&
            asset.Width == Width && asset.Height == Height &&
            Math.Abs(asset.FramesPerSecond - rate) < .001 &&
            asset.ColourInfo.Profile == profile && asset.ColourInfo.BitDepth == (hdr ? 10 : 8),
            "Generated fixture metadata is incorrect: " + name);
        return asset;
    }

    private static EditorProject Project(SequenceFrameRate rate, VideoColourSpace profile,
        params MediaAsset[] assets)
    {
        var project = new EditorProject
        {
            SequenceSettings = new SequenceSettings { Width = Width, Height = Height, FrameRate = rate },
            ColourSettings = new ColourManagementSettings(WorkingSpace: profile)
        };
        foreach (var asset in assets) project.Media.Add(asset);
        return project;
    }

    private static TimelineClip Add(EditorProject project, MediaAsset asset, int track,
        long start, long duration)
    {
        var rate = project.SequenceSettings.FrameRate;
        var clip = project.AddToTimeline(asset, track, SequenceTimecode.SecondsAt(start, rate));
        clip.Duration = SequenceTimecode.SecondsAt(duration, rate);
        return clip;
    }

    private static async Task<Scene[]> ScenesAsync(string folder, CancellationToken token)
    {
        var a = await FixtureAsync(folder, "sdr30-audio", 30, VideoColourSpace.Rec709, true, token);
        var b = await FixtureAsync(folder, "sdr24", 24, VideoColourSpace.Rec709, false, token);
        var c = await FixtureAsync(folder, "sdr60", 60, VideoColourSpace.Rec709, false, token);
        var pq = await FixtureAsync(folder, "pq24", 24, VideoColourSpace.Rec2020Pq, false, token);
        var hlg = await FixtureAsync(folder, "hlg30", 30, VideoColourSpace.Rec2020Hlg, false, token);
        var sdr = VideoColourSpace.Rec709;
        var fps = SequenceFrameRate.Fps30;
        var samples = new long[] { 0, 1, 29, 30, 31, 59, 60, 89 };
        var baseline = Project(fps, sdr, a);
        Add(baseline, a, 2, 0, 90);
        var temporal = Project(fps, sdr, a);
        var trails = Add(temporal, a, 2, 0, 90);
        trails.EffectStack.Add(new StackEffect("trails", StackEffectKind.MotionTrails, .65));
        trails.EffectStack.Add(new StackEffect("shutter", StackEffectKind.TemporalShutterBlur, .45));
        var mask = Project(fps, sdr, b, c);
        Add(mask, b, 2, 0, 90);
        var overlay = Add(mask, c, 1, 15, 60);
        overlay.Masks.Add(new ClipMask("tracked", ClipMaskShape.Ellipse, Width: .6, Height: .7,
            Feather: .025, Track: new[] { new MaskTrackPoint(0, .35, .5), new MaskTrackPoint(2, .7, .5) }));
        overlay.VideoTransition = VideoTransitionKind.WipeLeft;
        overlay.VideoFadeIn = .5;
        overlay.VideoFadeOut = .5;

        var mixed = Project(SequenceFrameRate.Fps59_94, sdr, b, c);
        Add(mixed, b, 2, 0, 60);
        Add(mixed, c, 2, 60, 120).SourceIn = .25;
        var nested = Project(SequenceFrameRate.Fps29_97, sdr, b, c);
        Add(nested, b, 2, 0, 90).Grade = new ColorGrade(Exposure: .2);
        var child = nested.ActiveSequence;
        var parent = nested.CreateSequence("Fidelity parent", nested.SequenceSettings);
        nested.SelectSequence(parent.Id);
        var nestedClip = nested.AddSequenceToTimeline(child, 2, 0);
        nestedClip.Duration = SequenceTimecode.SecondsAt(90, nested.SequenceSettings.FrameRate);
        Add(nested, c, 1, 30, 30).Opacity = .6;

        var pqProject = Project(SequenceFrameRate.Fps29_97, VideoColourSpace.Rec2020Pq, pq, c);
        Add(pqProject, pq, 2, 0, 90);
        Add(pqProject, c, 1, 30, 30).Opacity = .55;
        var hlgProject = Project(fps, VideoColourSpace.Rec2020Hlg, hlg, b);
        Add(hlgProject, hlg, 2, 0, 90);
        Add(hlgProject, b, 1, 30, 30).Opacity = .55;
        return new[]
        {
            new Scene("sdr-baseline-av", baseline, samples, sdr, true, true),
            new Scene("temporal-history", temporal, samples, sdr, false, true),
            new Scene("tracked-mask-wipe", mask, new long[] { 14, 15, 16, 22, 29, 60, 74, 75 }, sdr, false, false),
            new Scene("mixed-24-60-to-5994", mixed, new long[] { 0, 1, 58, 59, 60, 61, 120, 179 }, sdr, false, false),
            new Scene("nested-2997", nested, samples, sdr, false, false),
            new Scene("pq-mixed-hdr-sdr", pqProject, samples, VideoColourSpace.Rec2020Pq, false, false),
            new Scene("hlg-mixed-hdr-sdr", hlgProject, samples, VideoColourSpace.Rec2020Hlg, false, false)
        };
    }

    private static async Task<byte[][]> ReadDeliveryAsync(string path, Scene scene,
        RenderSequence sequence, CancellationToken token)
    {
        // Tone-map the decoded 10-bit delivery, not the original source.
        // Compare in a declared common SDR viewing space; this is not a
        // measurement of physical HDR display luminance.
        var filter = "format=bgra";
        if (VideoColourManagement.Hdr(scene.Output))
        {
            const string suffix = "format=yuv420p[vout];";
            var transform = VideoColourManagement.Final(scene.Output, VideoColourSpace.Rec709,
                sequence.ColourSettings ?? new ColourManagementSettings());
            Require(transform.EndsWith(suffix, StringComparison.Ordinal), "Unexpected HDR tone map");
            filter = transform[..^suffix.Length] + filter;
        }
        filter += ",select='" + string.Join("+", scene.Frames.Select(frame => "eq(n\\," + Number(frame) + ")")) + "'";
        var info = Command("ffmpeg", new[] { "-hide_banner", "-loglevel", "error", "-nostdin",
            "-threads", "2", "-filter_threads", "2", "-i", path, "-map", "0:v:0", "-an",
            "-vf", filter, "-fps_mode", "passthrough", "-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1" });
        await using var child = await ChildProcess.StartScheduledAsync(info, "Fidelity delivery decode",
            token, GlobalResourceManager.Priority.Normal, executionLimit: TimeSpan.FromMinutes(3));
        var stream = child.Process.StandardOutput.BaseStream;
        var frames = new byte[scene.Frames.Length][];
        for (var i = 0; i < frames.Length; i++)
        {
            frames[i] = new byte[RenderingFidelityService.FrameBytes];
            await stream.ReadExactlyAsync(frames[i], child.ExecutionToken);
        }
        Require(await stream.ReadAsync(new byte[1], child.ExecutionToken) == 0, "Extra delivery sample");
        await child.WaitForSuccessAsync("Delivery decode failed", child.ExecutionToken);
        return frames;
    }

    private static async Task<object> InspectDeliveryAsync(string path, Scene scene,
        RenderSequence sequence, CancellationToken token)
    {
        var json = await TextAsync("ffprobe", token, "-v", "error", "-count_frames",
            "-show_streams", "-of", "json", path);
        using var document = JsonDocument.Parse(json);
        var streams = document.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        var video = streams.Single(s => Field(s, "codec_type") == "video");
        var audio = streams.Where(s => Field(s, "codec_type") == "audio").ToArray();
        var frames = Integer(video, "nb_read_frames");
        var expected = SequenceTimecode.LastExclusive(sequence.DurationSeconds, sequence.FrameRate);
        var rate = sequence.FrameRate;
        var rational = Field(video, "avg_frame_rate").Split('/');
        Require(rational.Length == 2 &&
            long.Parse(rational[0], CultureInfo.InvariantCulture) * rate.Denominator ==
            long.Parse(rational[1], CultureInfo.InvariantCulture) * rate.Numerator,
            "Encoded rational frame rate differs");
        var videoStart = Decimal(video, "start_time");
        var videoEnd = videoStart + Decimal(video, "duration");
        var expectedEnd = SequenceTimecode.SecondsAt(expected, rate);
        Require(frames == expected && Math.Abs(videoStart) < .0001 &&
            Math.Abs(videoEnd - expectedEnd) < .0001, "Encoded frame count or video endpoint differs");
        Require(Field(video, "pix_fmt") == (VideoColourManagement.Hdr(scene.Output) ? "yuv420p10le" : "yuv420p") &&
            Field(video, "color_primaries") == VideoColourManagement.PrimariesTag(scene.Output) &&
            Field(video, "color_transfer") == VideoColourManagement.TransferTag(scene.Output) &&
            Field(video, "color_space") == VideoColourManagement.MatrixTag(scene.Output) &&
            Field(video, "color_range") == "tv" &&
            Integer(video, "width") == Width && Integer(video, "height") == Height,
            "Encoded delivery signalling or resolution differs");
        Require(audio.Length == (scene.Audio ? 1 : 0), "Unexpected audio stream count");
        double? audioStart = null, audioEnd = null;
        if (scene.Audio)
        {
            Require(Integer(audio[0], "sample_rate") == 48000 && Integer(audio[0], "channels") == 2,
                "Unexpected audio delivery format");
            audioStart = Decimal(audio[0], "start_time");
            audioEnd = audioStart + Decimal(audio[0], "duration");
            // AAC packet/priming tolerance; this short fixture checks
            // endpoints only, not cumulative long-duration A/V drift.
            const double packet = 1024d / 48000;
            Require(Math.Abs(audioStart.Value) <= packet &&
                Math.Abs(audioEnd.Value - videoEnd) <= packet + .0001, "A/V endpoint mismatch");
        }
        return new { Frames = frames, ExpectedFrames = expected, FrameRate = Field(video, "avg_frame_rate"),
            VideoStart = videoStart, VideoEnd = videoEnd, AudioStart = audioStart, AudioEnd = audioEnd,
            Colour = scene.Output.ToString(), PixelFormat = Field(video, "pix_fmt"),
            AudioEndpointToleranceSeconds = 1024d / 48000 };
    }

    private static async Task<byte[]> PreviewAsync(RenderSequence sequence, long frame, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        return await FfmpegTimelinePreviewPlayer.DecodeStillAsync(sequence,
            SequenceTimecode.SecondsAt(frame, sequence.FrameRate), PreviewDecodeMode.Software,
            deadline.Token) ?? throw new InvalidOperationException("Missing preview frame " + frame);
    }

    private static async Task<bool> RunSceneAsync(Scene scene, string folder, bool requireNative,
        CancellationToken token)
    {
        var path = Path.Combine(folder, scene.Name);
        Directory.CreateDirectory(path);
        var report = new Dictionary<string, object?>
        {
            ["Scene"] = scene.Name, ["Status"] = "Failed", ["RequestedFrames"] = scene.Frames,
            ["NativeRequired"] = scene.Native && requireNative,
            ["NativeStatus"] = scene.Native ? "Not requested" : "Outside this scene's native acceptance scope",
            ["Scope"] = "960x540 SDR monitor pixels; decoded MP4 with HDR tone mapped for comparison. Not physical HDR, long-run drift or memory certification."
        };
        var samples = new List<Sample>();
        report["Samples"] = samples;
        try
        {
            report["Stage"] = "capture";
            var snapshot = TimelineRenderService.Capture(scene.Project);
            var sourceHash = await RenderingFidelitySourceIdentity.FingerprintAsync(snapshot, true, token);
            report["MediaFingerprint"] = sourceHash;
            report["ReferenceGraphSha256"] = Hash(RenderingFidelityService.BuildFullReferenceGraph(snapshot, scene.Frames, false));

            report["Stage"] = "project round trip";
            var projectPath = Path.Combine(path, "fixture.crypticvideo");
            await ProjectFileService.SaveAsync(ProjectFileService.Capture(scene.Project,
                projectPath, false, 300, 300), projectPath, token);
            var restored = ProjectFileService.ToModel(await ProjectFileService.ReadAsync(projectPath, token), projectPath);
            var reloaded = TimelineRenderService.Capture(restored);
            var graphExact = RenderingFidelityService.BuildFullReferenceGraph(snapshot, scene.Frames, false) ==
                RenderingFidelityService.BuildFullReferenceGraph(reloaded, scene.Frames, false);
            report["ReloadGraphExact"] = graphExact;

            report["Stage"] = "reference";
            var reference = await RenderingFidelityService.RenderFullReferenceAsync(snapshot, scene.Frames, false, token);

            report["Stage"] = "delivery";
            var output = Path.Combine(path, "delivery.mp4");
            var hdr = VideoColourManagement.Hdr(scene.Output);
            var settings = new ExportSettings(output, hdr ? "libx265" : "libx264", Width, Height, 18000,
                Codec: hdr ? ExportVideoCodec.Hevc : ExportVideoCodec.H264, OutputColour: scene.Output);
            var exported = await TimelineRenderService.RenderAsync(snapshot, settings, null, token);
            report["ExportResult"] = exported;
            report["Delivery"] = await InspectDeliveryAsync(output, scene, snapshot, token);
            var decoded = await ReadDeliveryAsync(output, scene, snapshot, token);

            report["Stage"] = "pixel comparisons";
            // Seek in deliberately nonmonotonic order, including an adjacent
            // frame at a cut and a return to earlier media.
            for (var i = scene.Frames.Length - 1; i >= 0; i--)
            {
                var frame = scene.Frames[i];
                var preview = await PreviewAsync(snapshot, frame, token);
                var reload = await PreviewAsync(reloaded, frame, token);
                var gold = reference[frame];
                samples.Add(new Sample(frame, SequenceTimecode.SecondsAt(frame, snapshot.FrameRate),
                    Hash(gold), Hash(preview), Hash(reload), Hash(decoded[i]),
                    RenderingFidelityService.Compare(gold, preview, RenderingFidelityService.Limits.Software),
                    RenderingFidelityService.Compare(gold, decoded[i], EncodedLimits),
                    RenderingFidelityService.Compare(preview, decoded[i], EncodedLimits),
                    preview.AsSpan().SequenceEqual(reload)));
            }
            samples.Sort((a, b) => a.Frame.CompareTo(b.Frame));
            report["Stage"] = "native parity";
            var nativePassed = true;
            if (scene.Native && requireNative)
            {
                var audit = await RenderingFidelityService.RunAsync(snapshot, scene.Project.Media.ToArray(),
                    0, scene.Frames.Length, null, token, frameIndices: scene.Frames);
                report["NativeAudit"] = audit;
                report["NativeStatus"] = audit.Status;
                nativePassed = audit.NativeCompared && audit.NativePassed &&
                    audit.Frames.Select(f => f.Frame).SequenceEqual(scene.Frames);
            }

            report["Stage"] = "identity";
            var unchanged = await RenderingFidelitySourceIdentity.InputsUnchangedAsync(snapshot, sourceHash, token);
            report["InputsUnchanged"] = unchanged;
            var pass = unchanged && graphExact && nativePassed && samples.Count == scene.Frames.Length &&
                samples.All(s => s.ReloadExact && s.PreviewVsReference.Passed &&
                    s.DeliveryVsReference.Passed && s.PreviewVsDelivery.Passed);
            report["Status"] = pass ? (scene.Native && requireNative ? "PassedNativeAndSoftware" : "PassedSoftware") : "Failed";
            report["Stage"] = "complete";
            return pass;
        }
        catch (Exception ex)
        {
            report["Error"] = ex.ToString();
            return false;
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(path, "report.json"),
                JsonSerializer.Serialize(report, JsonOptions), CancellationToken.None);
            Console.WriteLine(scene.Name + ": " + report["Status"]);
        }
    }

    internal static async Task<int> RunAsync(string output, bool requireNative)
    {
        var folder = Path.Combine(Path.GetFullPath(output), "fidelity-v2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var summary = new Dictionary<string, object?>
        {
            ["Status"] = "Failed", ["Mode"] = requireNative ? "Native baseline and software matrix" : "Software only (not hardware acceptance)",
            ["Runtime"] = Environment.Version.ToString(), ["OS"] = Environment.OSVersion.ToString(),
            ["SoftwareLimits"] = RenderingFidelityService.Limits.Software, ["EncodedLimits"] = EncodedLimits,
            ["NativeLimits"] = RenderingFidelityService.Limits.Native,
            ["ThresholdsProvisional"] = true
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(45));
        var token = deadline.Token;
        Console.WriteLine("Fidelity 2.0 reports: " + folder);
        try
        {
            await using (var ffmpeg = File.OpenRead(FfmpegMediaService.FindTool("ffmpeg")))
                summary["FfmpegSha256"] = Convert.ToHexString(await SHA256.HashDataAsync(ffmpeg, token));
            var scenes = await ScenesAsync(folder, token);
            var results = new Dictionary<string, bool>();
            summary["Scenes"] = results;
            foreach (var scene in scenes)
            {
                token.ThrowIfCancellationRequested();
                using var sceneDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                sceneDeadline.CancelAfter(TimeSpan.FromMinutes(8));
                results[scene.Name] = await RunSceneAsync(scene, folder, requireNative, sceneDeadline.Token);
            }
            var pass = results.Count == scenes.Length && results.Values.All(p => p);
            summary["Status"] = pass ? (requireNative ? "PassedMatrixWithNativeBaseline" : "PassedSoftwareOnly") : "Failed";
            return pass ? 0 : 1;
        }
        catch (Exception ex)
        {
            summary["Error"] = ex.ToString();
            return 1;
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "summary.json"),
                JsonSerializer.Serialize(summary, JsonOptions), CancellationToken.None);
        }
    }
}
