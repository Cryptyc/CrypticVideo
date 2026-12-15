using System.Buffers.Binary;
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
    private sealed record PlaneError(double MeanAbsoluteError, int P95, int Maximum,
        double SignedBias, bool Passed);
    private sealed record HdrSample(long Frame, PlaneError Luma, PlaneError ChromaU, PlaneError ChromaV)
    {
        public bool Passed => Luma.Passed && ChromaU.Passed && ChromaV.Passed;
    }

    private sealed record Scene(string Name, EditorProject Project, long[] Frames,
        VideoColourSpace Output, bool Native, bool Audio, bool NativeGradeDelivery = false);
    private sealed record Sample(long Frame, double Seconds, string ReferenceSha256,
        string PreviewSha256, string ReloadSha256, string DeliverySha256,
        RenderingFidelityService.Difference PreviewVsReference,
        RenderingFidelityService.Difference DeliveryVsReference,
        RenderingFidelityService.Difference PreviewVsDelivery, bool ReloadExact,
        RenderingFidelityRegions.Result PreviewRegions, RenderingFidelityRegions.Result DeliveryRegions,
        RenderingFidelityRegions.Result PreviewDeliveryRegions, double PreviewMilliseconds);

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
        SequenceFrameRate rate, VideoColourSpace profile, bool audio, CancellationToken token,
        string? pattern = null)
    {
        var hdr = VideoColourManagement.Hdr(profile);
        var path = Path.Combine(folder, name + (hdr ? ".mkv" : ".mp4"));
        // Directly author 10-bit code values rather than expanding SDR.
        // Top half: legal-range grayscale ramp including HDR highlights.
        // Bottom half: moving high-luminance patches and wide-gamut chroma.
        var source = pattern ?? (hdr
            ? $"nullsrc=size={Width}x{Height}:rate={rate.Ffmpeg}:duration=4,format=yuv420p10le," +
                "geq=lum='if(lt(Y,H/2),64+876*X/(W-1),if(lt(mod(X+N*11,W),W/3),920,480))':" +
                "cb='if(lt(Y,H/2),512,if(lt(X,W/2),640,384))':" +
                "cr='if(lt(Y,H/2),512,if(lt(X,W/2),384,640))'," +
                "setparams=range=limited:color_primaries=bt2020:color_trc=" +
                VideoColourManagement.TransferTag(profile) + ":colorspace=bt2020nc"
            : $"testsrc2=size={Width}x{Height}:rate={rate.Ffmpeg}:duration=4");
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin",
            "-filter_threads", "2", "-f", "lavfi", "-i", source };
        if (audio)
            args.AddRange(new[] { "-f", "lavfi", "-i", "aevalsrc='0.12*sin(2*PI*997*t)*between(t,0.25,2.25)|" +
                "0.09*sin(2*PI*1703*t)*between(t,0.75,2.75)':s=48000:d=4",
                "-map", "0:v:0", "-map", "1:a:0", "-c:a", "aac", "-b:a", "192k" });
        else args.Add("-an");
        if (hdr)
            args.AddRange(new[] { "-c:v", "ffv1", "-pix_fmt", "yuv420p10le" });
        else
        {
            // Make the incoming 60 fps clip visually distinguishable at cuts and
            // mask boundaries, not just the same pattern sampled at a new rate.
            if (rate == SequenceFrameRate.Fps60 && pattern is null) args.AddRange(new[] { "-vf", "hflip,hue=h=60" });
            args.AddRange(new[] { "-c:v", "libx264", "-preset", "fast", "-crf", "15", "-pix_fmt", "yuv420p" });
        }
        args.AddRange(new[] { "-threads", "2", "-color_primaries", VideoColourManagement.PrimariesTag(profile),
            "-color_trc", VideoColourManagement.TransferTag(profile),
            "-colorspace", VideoColourManagement.MatrixTag(profile), "-color_range", "tv", "-y", path });
        await TextAsync("ffmpeg", token, args.ToArray());
        var asset = await FfmpegMediaService.ProbeAsync(path, token);
        Require(asset.HasVideo && asset.HasAudio == audio &&
            asset.Width == Width && asset.Height == Height &&
            Math.Abs(asset.FramesPerSecond - rate.Value) < .001 &&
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
        var a = await FixtureAsync(folder, "sdr30-audio", SequenceFrameRate.Fps30, VideoColourSpace.Rec709, true, token);
        var b = await FixtureAsync(folder, "sdr24", SequenceFrameRate.Fps24, VideoColourSpace.Rec709, false, token);
        var c = await FixtureAsync(folder, "sdr60", SequenceFrameRate.Fps60, VideoColourSpace.Rec709, false, token);
        var pq = await FixtureAsync(folder, "pq24", SequenceFrameRate.Fps24, VideoColourSpace.Rec2020Pq, false, token);
        var hlg = await FixtureAsync(folder, "hlg30", SequenceFrameRate.Fps30, VideoColourSpace.Rec2020Hlg, false, token);
        var ntsc24 = await FixtureAsync(folder, "sdr23976", SequenceFrameRate.Fps23_976, VideoColourSpace.Rec709, false, token);
        var ntsc30 = await FixtureAsync(folder, "sdr2997", SequenceFrameRate.Fps29_97, VideoColourSpace.Rec709, false, token);
        var dark = await FixtureAsync(folder, "known-dark", SequenceFrameRate.Fps30, VideoColourSpace.Rec709, false, token,
            $"color=c=0x202020:s={Width}x{Height}:r=30:d=4,drawbox=x=0:y=0:w=96:h=54:color=0x606060:t=fill");
        var white = await FixtureAsync(folder, "known-white", SequenceFrameRate.Fps30, VideoColourSpace.Rec709, false, token,
            $"color=c=white:s={Width}x{Height}:r=30:d=4");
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

        var fractional = Project(SequenceFrameRate.Fps59_94, sdr, ntsc24, ntsc30);
        Add(fractional, ntsc24, 2, 0, 90).SourceIn = .25;
        Add(fractional, ntsc30, 2, 90, 90).SourceIn = .125;
        var downsample = Project(SequenceFrameRate.Fps23_976, sdr, ntsc30);
        Add(downsample, ntsc30, 2, 0, 72).SourceIn = .25;
        var mixedNested = Project(SequenceFrameRate.Fps29_97, sdr, ntsc24);
        Add(mixedNested, ntsc24, 2, 0, 90);
        var mixedChild = mixedNested.ActiveSequence;
        var mixedParent = mixedNested.CreateSequence("Fractional parent",
            mixedNested.SequenceSettings with { FrameRate = SequenceFrameRate.Fps59_94 });
        mixedNested.SelectSequence(mixedParent.Id);
        mixedNested.AddSequenceToTimeline(mixedChild, 2, 0).Duration =
            SequenceTimecode.SecondsAt(180, SequenceFrameRate.Fps59_94);

        var known = Project(fps, sdr, dark, white);
        Add(known, dark, 2, 0, 90);
        var knownOverlay = Add(known, white, 1, 15, 60);
        knownOverlay.Masks.Add(new ClipMask("known ellipse", ClipMaskShape.Ellipse, Width: .35, Height: .5,
            Track: new[] { new MaskTrackPoint(0, .25, .5), new MaskTrackPoint(2, .75, .5) }));
        knownOverlay.VideoTransition = VideoTransitionKind.WipeLeft;
        knownOverlay.VideoFadeIn = .5;
        knownOverlay.VideoFadeOut = .5;

        var pqProject = Project(SequenceFrameRate.Fps29_97, VideoColourSpace.Rec2020Pq, pq, c);
        Add(pqProject, pq, 2, 0, 90);
        Add(pqProject, c, 1, 30, 30).Opacity = .55;
        var hlgProject = Project(fps, VideoColourSpace.Rec2020Hlg, hlg, b);
        Add(hlgProject, hlg, 2, 0, 90);
        Add(hlgProject, b, 1, 30, 30).Opacity = .55;
        // Real production graph, project round-trip and software delivery
        // exercise secondaries independently of the small AVExpr fixtures.
        var qualifier = SecondaryColourSlots.With(new ColorGrade(Secondary:
            new SecondaryColourCorrection(Hue: 350, HueWidth: 45, HueFeather: 30, HueShift: 30)),
            1, new SecondaryColourCorrection(Hue: 210, HueWidth: 40, HueFeather: 30, SaturationScale: .65));
        var secondarySdr = Project(fps, sdr, a);
        Add(secondarySdr, a, 2, 0, 90).Grade = qualifier;
        var combinedSdr = Project(fps, sdr, a);
        Add(combinedSdr, a, 2, 0, 90).Grade = qualifier with { Exposure = .1, Saturation = .92 };
        var secondaryPq = Project(SequenceFrameRate.Fps24, VideoColourSpace.Rec2020Pq, pq);
        Add(secondaryPq, pq, 2, 0, 72).Grade = qualifier;
        var secondaryHlg = Project(fps, VideoColourSpace.Rec2020Hlg, hlg);
        Add(secondaryHlg, hlg, 2, 0, 90).Grade = qualifier;
        var advancedSdr = Project(fps, sdr, a);
        var lutPath = Path.Combine(folder, "advanced-grade-fixture.cube");
        await File.WriteAllTextAsync(lutPath,
            "LUT_3D_SIZE 2\n0.02 0 0.03\n0.97 0 0.03\n0.02 0.96 0.03\n0.97 0.96 0.03\n" +
            "0.02 0 0.95\n0.97 0 0.95\n0.02 0.96 0.95\n0.97 0.96 0.95\n", token);
        var advancedClip = Add(advancedSdr, a, 2, 0, 90);
        advancedClip.Grade = qualifier with { Curves = new RgbCurves(MasterMid: .025, RedHigh: -.02),
            Wheels = new ThreeWayWheels(Lift: new ColorWheelValue(Level: .06)), CubeLutPath = lutPath };
        advancedClip.EffectStack.Add(new StackEffect("animated-grade", StackEffectKind.ColourLook, .5,
            Grade: qualifier with { Curves = new RgbCurves(BlueLow: .025) },
            AmountKeys: new[] { new StackAmountKeyframe(0, 0), new StackAmountKeyframe(2, 1) }));
        return new[]
        {
            new Scene("advanced-sdr-delivery", advancedSdr, samples, sdr, false, true, NativeGradeDelivery: true),
            new Scene("secondary-sdr", secondarySdr, samples, sdr, true, true),
            new Scene("secondary-sdr-primaries", combinedSdr, samples, sdr, true, true),
            new Scene("secondary-pq", secondaryPq, new long[] { 0, 1, 23, 24, 47, 48, 71 }, VideoColourSpace.Rec2020Pq, false, false),
            new Scene("secondary-hlg", secondaryHlg, samples, VideoColourSpace.Rec2020Hlg, false, false),
            new Scene("sdr-baseline-av", baseline, samples, sdr, true, true),
            new Scene("temporal-history", temporal, samples, sdr, false, true),
            new Scene("tracked-mask-wipe", mask, new long[] { 14, 15, 16, 22, 29, 60, 74, 75 }, sdr, false, false),
            new Scene("mixed-24-60-to-5994", mixed, new long[] { 0, 1, 58, 59, 60, 61, 120, 179 }, sdr, false, false),
            new Scene("nested-2997", nested, samples, sdr, false, false),
            new Scene("fractional-23976-2997-to-5994", fractional,
                new long[] { 0, 1, 2, 89, 90, 91, 120, 179 }, sdr, false, false),
            new Scene("fractional-2997-to-23976", downsample,
                new long[] { 0, 1, 2, 23, 24, 25, 48, 71 }, sdr, false, false),
            new Scene("nested-2997-to-5994", mixedNested,
                new long[] { 0, 1, 2, 59, 60, 61, 120, 179 }, sdr, false, false),
            new Scene("known-mask-wipe", known,
                new long[] { 14, 15, 16, 30, 45, 60, 74, 75 }, sdr, false, false),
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
        filter += "," + Selection(scene.Frames);
        var info = Command("ffmpeg", new[] { "-hide_banner", "-loglevel", "error", "-nostdin",
            "-threads", "2", "-filter_threads", "2", "-i", path, "-map", "0:v:0", "-an", "-vf", filter });
        return await ReadRawAsync(info, scene.Frames.Length, "bgra", RenderingFidelityService.FrameBytes, token);
    }

    private static string Selection(IEnumerable<long> frames) =>
        "select='" + string.Join("+", frames.Select(frame => "eq(n\\," + Number(frame) + ")")) + "'";

    private static async Task<byte[][]> ReadRawAsync(ProcessStartInfo info, int count,
        string pixelFormat, int frameBytes, CancellationToken token)
    {
        foreach (var arg in new[] { "-fps_mode", "passthrough", "-pix_fmt", pixelFormat,
            "-threads:v", "1", "-f", "rawvideo", "pipe:1" }) info.ArgumentList.Add(arg);
        await using var child = await ChildProcess.StartScheduledAsync(info, "Fidelity sample decode",
            token, GlobalResourceManager.Priority.Normal, executionLimit: TimeSpan.FromMinutes(3));
        var stream = child.Process.StandardOutput.BaseStream;
        var frames = new byte[count][];
        for (var i = 0; i < frames.Length; i++)
        {
            frames[i] = new byte[frameBytes];
            await stream.ReadExactlyAsync(frames[i], child.ExecutionToken);
        }
        Require(await stream.ReadAsync(new byte[1], child.ExecutionToken) == 0, "Extra delivery sample");
        await child.WaitForSuccessAsync("Delivery decode failed", child.ExecutionToken);
        return frames;
    }

    // 10-bit delivery is also checked before SDR tone mapping. Comparing
    // just BGRA8 could hide HDR code-value differences compressed by the
    // tone curve. The independent reference uses actual export input args.
    private static async Task<HdrSample[]> CheckHdrAsync(string path, Scene scene,
        RenderSequence sequence, ExportSettings settings, CancellationToken token)
    {
        var graph = TimelineRenderService.BuildFilterGraph(sequence, settings, includeAudio: false);
        const string terminal = "format=yuv420p10le[vout]";
        Require(graph.EndsWith(terminal, StringComparison.Ordinal),
            "HDR reference did not end with 10-bit delivery format");
        var script = Path.Combine(Path.GetDirectoryName(path)!, "hdr-reference-filter.txt");
        await File.WriteAllTextAsync(script, graph[..^terminal.Length] + "format=yuv420p10le[hdr_ref];" +
            "[hdr_ref]" + Selection(scene.Frames) + "[vout]", token);
        var reference = Command("ffmpeg", new[] { "-hide_banner", "-loglevel", "error", "-nostdin",
            "-filter_complex_threads", "2" });
        TimelineRenderService.AppendExportInputs(reference, sequence);
        foreach (var arg in new[] { "-/filter_complex", script, "-map", "[vout]", "-an" })
            reference.ArgumentList.Add(arg);
        var delivery = Command("ffmpeg", new[] { "-hide_banner", "-loglevel", "error", "-nostdin",
            "-threads", "2", "-filter_threads", "2", "-i", path, "-map", "0:v:0", "-an",
            "-vf", Selection(scene.Frames) });
        // 4:2:0 planar: Y has W*H samples, Cb and Cr each W*H/4.
        const int luma = Width * Height * 2, chroma = Width * Height / 2;
        var gold = await ReadRawAsync(reference, scene.Frames.Length, "yuv420p10le", luma + 2 * chroma, token);
        var actual = await ReadRawAsync(delivery, scene.Frames.Length, "yuv420p10le", luma + 2 * chroma, token);
        // Frame zero precedes the SDR overlay. Check the authored 10-bit
        // ramp against its independently specified code values, not just
        // another output of the same compositor.
        Require(scene.Frames[0] == 0, "HDR fixture must sample the initial ramp");
        FidelityRegionMetrics.CheckHdrRamp(gold[0]);
        FidelityRegionMetrics.CheckHdrRamp(actual[0]);
        return scene.Frames.Select((frame, i) => new HdrSample(frame,
            ComparePlane(gold[i].AsSpan(0, luma), actual[i].AsSpan(0, luma)),
            ComparePlane(gold[i].AsSpan(luma, chroma), actual[i].AsSpan(luma, chroma)),
            ComparePlane(gold[i].AsSpan(luma + chroma, chroma), actual[i].AsSpan(luma + chroma, chroma)))).ToArray();
    }

    private static PlaneError ComparePlane(ReadOnlySpan<byte> gold, ReadOnlySpan<byte> actual)
    {
        Require(gold.Length > 0 && gold.Length == actual.Length && gold.Length % 2 == 0, "Invalid 10-bit plane size");
        var histogram = new int[1024];
        long total = 0, bias = 0;
        var maximum = 0;
        for (var i = 0; i < gold.Length; i += 2)
        {
            int a = BinaryPrimitives.ReadUInt16LittleEndian(gold[i..]);
            int b = BinaryPrimitives.ReadUInt16LittleEndian(actual[i..]);
            Require(a <= 1023 && b <= 1023, "Non-10-bit sample in HDR plane");
            int delta = b - a, magnitude = Math.Abs(delta);
            histogram[magnitude]++;
            total += magnitude; bias += delta; maximum = Math.Max(maximum, magnitude);
        }
        int count = gold.Length / 2, threshold = (int)Math.Ceiling(.95 * count), cumulative = 0, p95 = 0;
        for (; p95 < histogram.Length; p95++)
        {
            cumulative += histogram[p95];
            if (cumulative >= threshold) break;
        }
        var mean = total / (double)count;
        // Provisional limits in actual 10-bit code values, per plane.
        return new PlaneError(mean, p95, maximum, bias / (double)count, mean <= 12 && p95 <= 50);
    }

    internal static void CheckHdrMetricContract()
    {
        byte[] zero = { 0, 0, 0, 0 };
        byte[] changed = { 0, 2, 255, 3 }; // 512, 1023; never truncate to 8-bit
        var exact = ComparePlane(zero, zero);
        var error = ComparePlane(zero, changed);
        Require(exact.Passed && exact.Maximum == 0 && !error.Passed &&
            error.Maximum == 1023 && error.P95 == 1023 && error.MeanAbsoluteError == 767.5,
            "10-bit code-value metric lost high bits");
        try
        {
            ComparePlane(zero, new byte[] { 0, 4, 0, 0 });
        }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Metric accepted an out-of-range 10-bit value");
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
        var ptsJson = await TextAsync("ffprobe", token, "-v", "error", "-select_streams", "v:0",
            "-show_frames", "-show_entries", "frame=best_effort_timestamp", "-of", "json", path);
        using var ptsDocument = JsonDocument.Parse(ptsJson);
        var timestamps = ptsDocument.RootElement.GetProperty("frames").EnumerateArray()
            .Select(f => Integer(f, "best_effort_timestamp")).ToArray();
        var timebase = Field(video, "time_base").Split('/');
        Require(timebase.Length == 2 && timestamps.LongLength == expected, "Missing video timestamps");
        var tick = double.Parse(timebase[0], CultureInfo.InvariantCulture) /
            double.Parse(timebase[1], CultureInfo.InvariantCulture);
        Require(double.IsFinite(tick) && tick > 0, "Invalid stream timebase");
        double maxPtsError = 0;
        for (var i = 0; i < timestamps.Length; i++)
        {
            Require(i == 0 || timestamps[i] > timestamps[i - 1], "Non-increasing presentation timestamps");
            maxPtsError = Math.Max(maxPtsError, Math.Abs(timestamps[i] * tick - SequenceTimecode.SecondsAt(i, rate)));
        }
        Require(maxPtsError <= tick + 1e-9, "Presentation timestamps do not follow the rational frame clock");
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
            MaxVideoPtsErrorSeconds = maxPtsError, VideoTimebase = Field(video, "time_base"),
            Colour = scene.Output.ToString(), PixelFormat = Field(video, "pix_fmt"),
            AudioEndpointToleranceSeconds = 1024d / 48000 };
    }

    private static async Task<byte[]> PreviewAsync(RenderSequence sequence, long frame, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        return await FfmpegTimelinePreviewPlayer.DecodeStillAsync(sequence,
            SequenceTimecode.SecondsAt(frame, sequence.FrameRate), PreviewDecodeMode.Software,
            deadline.Token, resolution: PreviewResolutionMode.Full) ??
            throw new InvalidOperationException("Missing preview frame " + frame);
    }

    // All generated fixtures contain a moving, nonuniform test pattern.
    // Do not let three identically black/flat renderers certify one another.
    internal static bool HasFixtureContent(ReadOnlySpan<byte> pixels)
    {
        if (pixels.Length != RenderingFidelityService.FrameBytes) return false;
        int low = 255, high = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            int luma = (pixels[i] + 2 * pixels[i + 1] + pixels[i + 2]) / 4;
            low = Math.Min(low, luma);
            high = Math.Max(high, luma);
        }
        return high - low >= 16;
    }

    private static async Task<bool> RunSceneAsync(Scene scene, string folder, bool requireNative,
        CancellationToken token)
    {
        var path = Path.Combine(folder, scene.Name);
        Directory.CreateDirectory(path);
        bool nativeDeliveryRequired = scene.NativeGradeDelivery && requireNative && NativeAdvancedGrade.Enabled;
        bool nativeRequired = (scene.Native && requireNative) || nativeDeliveryRequired;
        var report = new Dictionary<string, object?>
        {
            ["Scene"] = scene.Name, ["Status"] = "Failed", ["RequestedFrames"] = scene.Frames,
            ["NativeRequired"] = nativeRequired,
            ["NativeStatus"] = scene.Native || scene.NativeGradeDelivery ? "Not requested" : "Outside this scene's native acceptance scope",
            ["Scope"] = "960x540 SDR monitor pixels and decoded MP4; HDR also compared per 10-bit Y/Cb/Cr plane. Not physical HDR, long-run drift or memory certification."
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
            var reloadSourceHash = await RenderingFidelitySourceIdentity.FingerprintAsync(reloaded, true, token);
            report["ReloadMediaFingerprint"] = reloadSourceHash;
            var reloadInputsExact = sourceHash == reloadSourceHash;
            report["ReloadInputsExact"] = reloadInputsExact;

            report["Stage"] = "reference";
            var reference = await RenderingFidelityService.RenderFullReferenceAsync(snapshot, scene.Frames, false, token);

            report["Stage"] = "delivery";
            var output = Path.Combine(path, "delivery.mp4");
            var hdr = VideoColourManagement.Hdr(scene.Output);
            var settings = new ExportSettings(output, hdr ? "libx265" : "libx264", Width, Height, 18000,
                Codec: hdr ? ExportVideoCodec.Hevc : ExportVideoCodec.H264, OutputColour: scene.Output);
            var exported = await TimelineRenderService.RenderAsync(snapshot, settings, null, token);
            report["ExportResult"] = exported;
            Require(exported.Encoder == settings.Encoder && !exported.UsedGpu &&
                !exported.UsedGpuCompositing && !exported.UsedNativeGpuCompositing &&
                !exported.FellBack, "Delivery did not use the requested software encoder/compositor");
            report["Delivery"] = await InspectDeliveryAsync(output, scene, snapshot, token);
            if (scene.Audio)
            {
                report["Stage"] = "independent stereo signal and synchronisation";
                var sourceAudio = scene.Project.Media.Single(m => m.HasAudio).FilePath;
                report["AudioSignal"] = await FidelityRegionMetrics.CheckAudioAsync(sourceAudio, output, token);
            }
            var decoded = await ReadDeliveryAsync(output, scene, snapshot, token);
            var hdrPassed = true;
            if (hdr)
            {
                report["Stage"] = "10-bit HDR code-value comparison";
                var hdrSamples = await CheckHdrAsync(output, scene, snapshot, settings, token);
                report["HdrCodeValueSamples"] = hdrSamples;
                hdrPassed = hdrSamples.Length == scene.Frames.Length && hdrSamples.All(s => s.Passed);
            }

            report["Stage"] = "pixel comparisons";
            // Alternate tail and head rather than simply playing backwards.
            // Actual stills are uncached and at the fixed full-quality tier.
            for (var step = 0; step < scene.Frames.Length; step++)
            {
                int i = step % 2 == 0 ? scene.Frames.Length - 1 - step / 2 : step / 2;
                var frame = scene.Frames[i];
                var watch = Stopwatch.StartNew();
                var preview = await PreviewAsync(snapshot, frame, token);
                var elapsed = watch.Elapsed.TotalMilliseconds;
                var reload = await PreviewAsync(reloaded, frame, token);
                var gold = reference[frame];
                Require(HasFixtureContent(gold) && HasFixtureContent(preview) &&
                    HasFixtureContent(reload) && HasFixtureContent(decoded[i]),
                    "Missing or flat fixture content at frame " + frame);
                if (scene.Name == "known-mask-wipe")
                    foreach (var pixels in new[] { gold, preview, reload, decoded[i] })
                        FidelityRegionMetrics.CheckKnownMask(frame, pixels);
                var previewRegions = RenderingFidelityRegions.Compare(gold, preview, RenderingFidelityService.Limits.Software);
                var deliveryRegions = RenderingFidelityRegions.Compare(gold, decoded[i], EncodedLimits);
                var previewDeliveryRegions = RenderingFidelityRegions.Compare(preview, decoded[i], EncodedLimits);
                if (!previewRegions.Passed) RenderingFidelityRegions.WriteDiff(Path.Combine(path, $"frame-{frame}-preview.ppm"), gold, preview);
                if (!deliveryRegions.Passed) RenderingFidelityRegions.WriteDiff(Path.Combine(path, $"frame-{frame}-delivery.ppm"), gold, decoded[i]);
                if (!previewDeliveryRegions.Passed) RenderingFidelityRegions.WriteDiff(Path.Combine(path, $"frame-{frame}-preview-delivery.ppm"), preview, decoded[i]);
                samples.Add(new Sample(frame, SequenceTimecode.SecondsAt(frame, snapshot.FrameRate),
                    Hash(gold), Hash(preview), Hash(reload), Hash(decoded[i]),
                    RenderingFidelityService.Compare(gold, preview, RenderingFidelityService.Limits.Software),
                    RenderingFidelityService.Compare(gold, decoded[i], EncodedLimits),
                    RenderingFidelityService.Compare(preview, decoded[i], EncodedLimits),
                    preview.AsSpan().SequenceEqual(reload), previewRegions, deliveryRegions,
                    previewDeliveryRegions, elapsed));
            }
            samples.Sort((a, b) => a.Frame.CompareTo(b.Frame));
            // All test patterns move. Identical nonblack frames across all
            // sampled times also indicate a frozen clock or reused buffer.
            var motionPresent = samples.Select(s => s.ReferenceSha256).Distinct().Count() > 1 &&
                samples.Select(s => s.PreviewSha256).Distinct().Count() > 1 &&
                samples.Select(s => s.ReloadSha256).Distinct().Count() > 1 &&
                samples.Select(s => s.DeliverySha256).Distinct().Count() > 1;
            report["MotionPresent"] = motionPresent;
            report["ColdStillMilliseconds"] = new { Median = samples.Select(s => s.PreviewMilliseconds).OrderBy(x => x).ElementAt(samples.Count / 2),
                Maximum = samples.Max(s => s.PreviewMilliseconds) };
            // Exercise the existing bounded burst decoder used by scrub sessions.
            // A single process serves neighbouring frames, not a fresh lead-in
            // decode for each request. Compare every returned sample to a cold seek.
            if (scene.Name is "fractional-23976-2997-to-5994" or "fractional-2997-to-23976")
            {
                report["Stage"] = "bounded scrub burst benchmark";
                report["ScrubBurst"] = await CheckBurstAsync(snapshot,
                    scene.Name == "fractional-2997-to-23976" ? 60 : 117, token);
            }
            if (scene.Name == "temporal-history")
            {
                report["Stage"] = "independent effect activation";
                var plain = snapshot with { Clips = snapshot.Clips.Select(c => c with
                    { Effects = c.Effects with { EffectStack = Array.Empty<StackEffect>() },
                      SoftwareEffectStack = null }).ToArray() };
                var noEffect = await RenderingFidelityService.RenderFullReferenceAsync(plain, scene.Frames, false, token);
                var effectDelta = scene.Frames.Select(f =>
                    RenderingFidelityService.Compare(reference[f], noEffect[f], RenderingFidelityService.Limits.Software).MeanAbsoluteError).Max();
                report["TemporalEffectMaxMeanDelta"] = effectDelta;
                Require(effectDelta > .05, "Temporal effects did not change any sampled pixels");
            }
            report["Stage"] = "native parity";
            var nativePassed = true;
            if (scene.Native && requireNative)
            {
                var audit = await RenderingFidelityService.RunAsync(snapshot, scene.Project.Media.ToArray(),
                    0, scene.Frames.Length, null, token, frameIndices: scene.Frames,
                    spatialReportDirectory: path);
                report["NativeAudit"] = audit;
                report["NativeStatus"] = audit.NativeCompared && audit.NativeAdapter is null
                    ? "MissingAdapterIdentity (rebuild native module)" : audit.Status;
                nativePassed = audit.Status == "Passed" && audit.SoftwarePassed &&
                    audit.NativeCompared && audit.NativePassed && audit.NativeAdapter is not null &&
                    audit.MediaFingerprint == sourceHash &&
                    audit.RequestedFrames == scene.Frames.Length &&
                    audit.Frames.Select(f => f.Frame).SequenceEqual(scene.Frames) &&
                    audit.Frames.All(f => f.NativeRegions?.Passed == true &&
                        f.NativePreviewRegions?.Passed == true && f.SoftwareRegions?.Passed == true);
            }

            if (nativeDeliveryRequired)
            {
                report["Stage"] = "advanced native delivery parity";
                var nativeOutput = Path.Combine(path, "native-delivery.mp4");
                var oldOptIn = Environment.GetEnvironmentVariable(NativeGpuExportService.OptInVariable);
                try
                {
                    Environment.SetEnvironmentVariable(NativeGpuExportService.OptInVariable, "1");
                    var nativeExport = await NativeGpuExportService.RenderAsync(snapshot,
                        settings with { Destination = nativeOutput, Mode = ExportEncoderMode.HardwareOnly }, null, token);
                    Require(nativeExport.UsedNativeGpuCompositing && !nativeExport.FellBack,
                        "Advanced delivery did not actually use native GPU compositing");
                    var nativeFrames = await ReadDeliveryAsync(nativeOutput, scene, snapshot, token);
                    var nativeRegions = scene.Frames.Select((frame, i) =>
                        RenderingFidelityRegions.Compare(reference[frame], nativeFrames[i], EncodedLimits)).ToArray();
                    report["NativeExport"] = nativeExport;
                    report["NativeDeliveryRegions"] = nativeRegions;
                    nativePassed = nativeRegions.All(region => region.Passed);
                    report["NativeStatus"] = nativePassed ? "Passed" : "Failed";
                }
                finally { Environment.SetEnvironmentVariable(NativeGpuExportService.OptInVariable, oldOptIn); }
            }

            report["Stage"] = "identity";
            var unchanged = await RenderingFidelitySourceIdentity.InputsUnchangedAsync(snapshot, sourceHash, token);
            report["InputsUnchanged"] = unchanged;
            var pass = unchanged && graphExact && reloadInputsExact && nativePassed && hdrPassed && motionPresent && samples.Count == scene.Frames.Length &&
                samples.All(s => s.ReloadExact && s.PreviewVsReference.Passed &&
                    s.DeliveryVsReference.Passed && s.PreviewVsDelivery.Passed &&
                    s.PreviewRegions.Passed && s.DeliveryRegions.Passed && s.PreviewDeliveryRegions.Passed);
            report["Status"] = pass ? (nativeRequired ? "PassedNativeAndSoftware" : "PassedSoftware") : "Failed";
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

    private static async Task<object> CheckBurstAsync(RenderSequence sequence, long first, CancellationToken token)
    {
        const int count = 8;
        var frames = new Dictionary<int, byte[]>();
        var session = new ScrubDecoderSession(new ScrubDecoderSession.Window(checked((int)first), count),
            checked((int)first));
        int retargets = 0;
        var watch = Stopwatch.StartNew();
        double? firstMs = null;
        await FfmpegTimelinePreviewPlayer.DecodeStillBurstAsync(sequence,
            SequenceTimecode.SecondsAt(first, sequence.FrameRate), count, PreviewDecodeMode.Software,
            (i, pixels) =>
            {
                firstMs ??= watch.Elapsed.TotalMilliseconds;
                Require(frames.TryAdd(i, pixels), "Duplicate scrub frame");
                // Retarget the live bounded session twice without reopening
                // the input decoder or allocating another history window.
                if (i is 2 or 5)
                {
                    Require(session.TryRetarget(checked((int)first + (i == 2 ? 5 : 7))),
                        "Adjacent scrub retarget reopened its decoder");
                    retargets++;
                }
                return Task.CompletedTask;
            }, token, resolution: PreviewResolutionMode.Full,
            beforeRead: session.BeforeReadAsync, shouldRetain: session.ShouldRetain);
        session.Complete();
        var burstMs = watch.Elapsed.TotalMilliseconds;
        Require(frames.Count == count && retargets == 2, "Incomplete bounded scrub burst/retarget");
        watch.Restart();
        for (int i = 0; i < count; i++)
        {
            var cold = await PreviewAsync(sequence, first + i, token);
            Require(frames.TryGetValue(i, out var warm) &&
                RenderingFidelityService.Compare(cold, warm, RenderingFidelityService.Limits.Software).Passed,
                "Scrub burst differs from cold seek at " + (first + i));
        }
        return new { FirstFrame = first, Frames = count, RetargetsWithoutRestart = retargets, FirstFrameMilliseconds = firstMs,
            BurstMilliseconds = burstMs, ColdSeekMilliseconds = watch.Elapsed.TotalMilliseconds };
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
            ["HdrCodeValueLimits"] = new { MeanAbsoluteError = 12, P95 = 50 },
            ["ThresholdsProvisional"] = true
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(100));
        var token = deadline.Token;
        Console.WriteLine("Fidelity 2.0 reports: " + folder);
        try
        {
            await using (var ffmpeg = File.OpenRead(FfmpegMediaService.FindTool("ffmpeg")))
                summary["FfmpegSha256"] = Convert.ToHexString(await SHA256.HashDataAsync(ffmpeg, token));
            await using (var ffprobe = File.OpenRead(FfmpegMediaService.FindTool("ffprobe")))
                summary["FfprobeSha256"] = Convert.ToHexString(await SHA256.HashDataAsync(ffprobe, token));
            summary["ProcessArchitecture"] = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString();
            summary["RendererConfiguration"] = new { Width, Height, Preview = "Full", Decode = "Software",
                NativeBaseline = requireNative, Encoder = "Manual libx264/libx265", Proxy = false };
            summary["AppSha256"] = await FidelityRegionMetrics.FileHashAsync(typeof(TimelineRenderService).Assembly.Location, token);
            summary["NativeRuntimeHashes"] = await FidelityRegionMetrics.NativeHashesAsync(token);
            summary["WindowsGpuInventory"] = FidelityRegionMetrics.GpuInventory();
            var scenes = await ScenesAsync(folder, token);
            var results = new Dictionary<string, bool>();
            summary["Scenes"] = results;
            foreach (var scene in scenes)
            {
                token.ThrowIfCancellationRequested();
                using var sceneDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                sceneDeadline.CancelAfter(TimeSpan.FromMinutes(12));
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
