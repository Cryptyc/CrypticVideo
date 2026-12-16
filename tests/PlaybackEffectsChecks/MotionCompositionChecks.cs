using System.Text.Json;
using System.Diagnostics;
using SkiaSharp;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Tests;

internal static class MotionCompositionChecks
{
    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException("Motion composition: " + reason);
    }

    private static RenderSequence Fixture()
    {
        var project = new EditorProject();
        var title = new TitleGraphic(Text: "", Shapes: new[]
        {
            new MotionShape(Width: 900, Height: 500, Fill: "#80FF0000", StrokeWidth: 0),
            new MotionShape(Width: 500, Height: 300, Fill: "#800000FF", StrokeWidth: 0)
        }, Composition: new MotionComposition(new LayeredMotionSettings(Stagger: 0,
            Entrance: .1, Preset: MotionEntrancePreset.Fade, Exit: MotionExitPreset.None), 2, 0));
        var clip = project.AddTitle(title, 0, 0);
        clip.Duration = 2;
        return TimelineRenderService.Capture(project);
    }

    internal static async Task PixelsAsync(string ffmpeg, bool native)
    {
        var sequence = Fixture();
        const int width = 960, height = 540;
        var settings = new ExportSettings("motion-fixture.mp4", "mpeg4", width, height, 1000);
        var timer = Stopwatch.StartNew();
        async Task<byte[]> Render(RenderSequence scene, double time, VideoColourSpace profile = VideoColourSpace.Rec709)
        {
            // Compare at the real original timeline clock, then check a
            // window beginning at that clock separately.
            var graph = TimelineRenderService.BuildFilterGraph(scene, settings with { OutputColour = profile }, includeAudio: false);
            var info = new ProcessStartInfo(ffmpeg)
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var arg in new[] { "-v", "error", "-nostdin", "-filter_complex_threads", "2" }) info.ArgumentList.Add(arg);
            TimelineRenderService.AppendExportInputs(info, scene);
            foreach (var arg in new[] { "-filter_complex", graph, "-map", "[vout]", "-ss",
                time.ToString("R", System.Globalization.CultureInfo.InvariantCulture), "-frames:v", "1",
                "-threads", "1", "-pix_fmt", profile == VideoColourSpace.Rec709 ? "bgra" : "yuv420p10le",
                "-f", "rawvideo", "-" }) info.ArgumentList.Add(arg);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var streams = SoftwareMaskStreams.Prepare(info, timeout.Token, out _, out _);
            using var child = Process.Start(info) ?? throw new InvalidOperationException("Cannot start FFmpeg.");
            streams?.Attach(child);
            using var data = new MemoryStream();
            var errors = child.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await child.StandardOutput.BaseStream.CopyToAsync(data, timeout.Token);
                await child.WaitForExitAsync(timeout.Token);
                Require(child.ExitCode == 0, "FFmpeg: " + await errors);
                Require(data.Length == (long)width * height * (profile == VideoColourSpace.Rec709 ? 4 : 3),
                    "unexpected SDR/HDR frame bytes");
                return data.ToArray();
            }
            finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
        }
        var reference = await Render(sequence, 1);
        var center = (height / 2 * width + width / 2) * 4;
        Require(reference[center] > 100 && reference[center + 2] > 40 && reference[center + 3] == 255,
            "group alpha/colour compositing lost the overlapping shapes");
        Require(reference[0] < 8 && reference[1] < 8 && reference[2] < 8, "transparent group produced opaque artwork outside shapes");
        var sliced = await Render(TimelinePreviewGraph.Slice(sequence, 1, .25), 0);
        Require(Enumerable.Range(0, 4).All(i => Math.Abs(reference[center + i] - sliced[center + i]) <= 3),
            "group preview slice changed static pixels");
        foreach (var profile in new[] { VideoColourSpace.Rec2020Pq, VideoColourSpace.Rec2020Hlg })
        {
            var hdr = sequence with { ColourSettings = new ColourManagementSettings(WorkingSpace: profile) };
            var bytes = await Render(hdr, 1, profile);
            Require(!bytes.AsSpan().SequenceEqual(new byte[bytes.Length]), "empty HDR frame");
        }
        var artwork = new TitleGraphic(Text: "", Shapes: new[] {
            new MotionShape(Width: 900, Height: 500, Fill: "#80FF0000", StrokeWidth: 0),
            new MotionShape(Width: 500, Height: 300, Fill: "#800000FF", StrokeWidth: 0)
        }, Composition: new MotionComposition(new LayeredMotionSettings(Stagger: 0,
            Entrance: .1, Preset: MotionEntrancePreset.Fade, Exit: MotionExitPreset.None), 2, 0));
        using (var exactTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(2)))
        {
            var exact = await MotionFullResolutionPreview.RenderAsync(artwork,
                sequence.Settings with { Width = width, Height = height }, 1, exactTimeout.Token, ffmpeg);
            using var png = SKBitmap.Decode(exact);
            Require(png is not null && png.Width == width && png.Height == height &&
                png.GetPixel(0, 0).Alpha == 0 && png.GetPixel(width / 2, height / 2).Alpha is >= 190 and <= 193,
                "exact browser inspection lost full-size transparent composition");
        }
        var allHidden = artwork with { Composition = artwork.Composition! with
            { Settings = artwork.Composition.Settings with { Overrides = new[] {
                new MotionLayerOverride(0, Visible: false), new MotionLayerOverride(1, Opacity: 0) } } } };
        var invisible = MotionCompositionService.Capture(allHidden, sequence.Settings, 2, "invisible");
        Require(invisible.Clips.Count == 2 && invisible.Clips.All(c => c.Effects.Opacity == 0),
            "invisible group lost authored leaves");
        using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2)))
        {
            var png = await MotionFullResolutionPreview.RenderAsync(allHidden,
                sequence.Settings with { Width = width, Height = height }, 1, timeout.Token, ffmpeg);
            using var bitmap = SKBitmap.Decode(png);
            Require(bitmap is not null && bitmap.GetPixel(width/2,height/2).Alpha == 0,
                "invisible group inspection was not transparent");
        }
        var hiddenTracks = TimelineTrack.Defaults().ToArray();
        hiddenTracks[sequence.Clips.Single().TrackIndex] = hiddenTracks[sequence.Clips.Single().TrackIndex] with { Visible = false };
        var hiddenScene = sequence with { Tracks = hiddenTracks };
        var hiddenFrame = await Render(hiddenScene, 1);
        Require(hiddenFrame.Where((_, i) => i % 4 != 3).All(v => v <= 3),
            "hidden grouped title left pixels or unconnected FFmpeg output");
        // A final-parent proof must reject a changed parent even though
        // the child artwork is identical. Run without any native hardware.
        var proofDirectory=Path.Combine(Path.GetTempPath(),"cv-motion-parent-test-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(proofDirectory);
        var oldFfmpegDirectory=Environment.GetEnvironmentVariable("CRYPTICVIDEO_FFMPEG_DIR");
        try
        {
            Environment.SetEnvironmentVariable("CRYPTICVIDEO_FFMPEG_DIR",Path.GetDirectoryName(Path.GetFullPath(ffmpeg)));
            using var proofTimeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await MotionParentParity.ValidateAsync(sequence,sequence,settings,proofDirectory,proofTimeout.Token);
            var changedParent=sequence.Clips.Single();
            var changedScene=sequence with { Clips=new[]{changedParent with
                { Effects=changedParent.Effects with { Opacity=.25 } }} };
            bool rejected=false;
            try { await MotionParentParity.ValidateAsync(sequence,changedScene,settings,proofDirectory,proofTimeout.Token); }
            catch(InvalidDataException) { rejected=true; }
            Require(rejected,"final-parent proof accepted a changed parent");
            Require(!Directory.EnumerateFiles(proofDirectory).Any(),"parent parity leaked scratch files");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CRYPTICVIDEO_FFMPEG_DIR",oldFfmpegDirectory);
            Directory.Delete(proofDirectory,true);
        }
        Console.WriteLine($"Motion graphics software pixel checks: {timer.Elapsed.TotalMilliseconds:0} ms");
        if (!native) return;
        Require(NativeGpuDecoder.IsInstalled, "Windows rebuilt native runtime is required");
        var names = new[] { NativeMotionCompositionPlan.OptInVariable,
            "CRYPTICVIDEO_EXPERIMENTAL_NATIVE_VECTOR_RASTER", "CRYPTICVIDEO_REQUIRE_NATIVE_VECTOR_RASTER",
            NativeMotionCompositionPreparation.OptInVariable, NativeMotionResidentPlan.OptInVariable,
            NativeGpuExportService.OptInVariable, NativeGpuExportService.HdrOptInVariable,
            NativeMotionHdrQualification.OptInVariable, "CRYPTICVIDEO_FFMPEG_DIR" };
        var old = names.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            foreach (var name in names[..^1]) Environment.SetEnvironmentVariable(name, "1");
            Environment.SetEnvironmentVariable(names[^1], Path.GetDirectoryName(Path.GetFullPath(ffmpeg)));
            // First qualify the existing flattened and intermediate routes.
            Environment.SetEnvironmentVariable(NativeMotionResidentPlan.OptInVariable, null);
            Environment.SetEnvironmentVariable(NativeMotionHdrQualification.OptInVariable,null);
            timer.Restart();
            var plan = GpuCompositePlan.Build(sequence, Array.Empty<MediaAsset>());
            using (var renderer = NativeGpuCompositor.Open(plan, width, height))
            {
            var (times, layers) = plan.Evaluate(1);
            Require(renderer.Render(times, layers, 0, out _) == NativeGpuCompositor.FrameStatus.Presented,
                "native vector render did not present");
            var frame = renderer.CaptureFrame(0, width, height);
            Require(Enumerable.Range(0, 4).All(i => Math.Abs(reference[center + i] - frame[center + i]) <= 12),
                "native grouped vector raster differs from software at overlap");
            double sum = 0;
            for (var i = 0; i < frame.Length; i++) sum += Math.Abs(frame[i] - reference[i]);
            var mae = sum / frame.Length;
            Require(mae < 5, $"native/software full-frame error {mae:0.###}");
            Console.WriteLine($"Native vector render/open/capture: {timer.Elapsed.TotalMilliseconds:0} ms; mean absolute error {mae:0.###}");
            }

            // Exercise the actual isolated worker and mandatory reference proof.
            using var stagingTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var originalParent = sequence.Clips.Single();
            var effects = originalParent.Effects with { Opacity = .65, PositionX = 18 };
            var grouped = sequence with { Clips = new[] { originalParent with { Effects = effects } } };
            string stagedPath;
            await using (var prepared = await NativeMotionCompositionPreparation.PrepareAsync(
                grouped, settings, null, stagingTimeout.Token))
            {
                Require(prepared.PreparedGroups == 1, "isolated native group failed qualification");
                var replacement = prepared.Sequence.Clips.Single();
                stagedPath = replacement.SourcePath;
                Require(replacement.NestedSequence is null && replacement.Effects == effects &&
                    replacement.SourceIn == originalParent.SourceIn && File.Exists(stagedPath),
                    "isolated staging lost parent effects, clock or source lifetime");
                var expected = await Render(grouped, 1);
                var actual = await Render(prepared.Sequence, 1);
                Require(expected.Zip(actual, (a, b) => Math.Abs(a - b)).Average() < 5,
                    "isolated SDR parent output differs from software");
                foreach (var profile in new[] { VideoColourSpace.Rec2020Pq, VideoColourSpace.Rec2020Hlg })
                {
                    var colour = new ColourManagementSettings(WorkingSpace: profile);
                    var hdrExpected = await Render(grouped with { ColourSettings = colour }, 1, profile);
                    var hdrActual = await Render(prepared.Sequence with { ColourSettings = colour }, 1, profile);
                    double difference = 0;
                    for (var i = 0; i < hdrExpected.Length; i += 2)
                        difference += Math.Abs(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(hdrExpected.AsSpan(i, 2)) -
                            System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(hdrActual.AsSpan(i, 2)));
                    Require(difference / (hdrExpected.Length / 2) < 20, "isolated HDR parent output differs from software");
                }
            }
            Require(!File.Exists(stagedPath), "isolated group temporary file survived disposal");
            Console.WriteLine("PASS isolated native staging and SDR/PQ/HLG parent parity");

            Environment.SetEnvironmentVariable(NativeMotionResidentPlan.OptInVariable, "1");
            var live = GpuCompositePlan.Build(grouped, Array.Empty<MediaAsset>());
            Require(live.HasResidentMotion && live.Layers.Count == 3, "resident plan did not preserve group topology");
            timer.Restart();
            using (var renderer = NativeGpuCompositor.Open(live, width, height))
            {
                foreach (var time in new[] { 0d, .1, .5, 1, 1.9, .5 })
                {
                    var evaluated = live.Evaluate(time);
                    var wait = Stopwatch.StartNew();
                    while (renderer.Render(evaluated.Times, evaluated.Layers, 0, out _) ==
                        NativeGpuCompositor.FrameStatus.Busy)
                    {
                        Require(wait.Elapsed < TimeSpan.FromSeconds(5), "resident compositor remained busy");
                        await Task.Delay(10, stagingTimeout.Token);
                    }
                    var frame = renderer.CaptureFrame(0, width, height);
                    var expected = await Render(grouped, time);
                    Require(frame.Zip(expected, (a, b) => Math.Abs(a - b)).Average() < 5,
                        $"resident group differs from software at {time:0.###} s");
                    Require(Math.Abs(frame[center] - expected[center]) <= 12 &&
                        Math.Abs(frame[center + 2] - expected[center + 2]) <= 12,
                        "resident parent opacity was not applied once after child composition");
                }
            }
            Console.WriteLine($"Resident native preview and software reference checks: {timer.Elapsed.TotalMilliseconds:0} ms");

            // Exercise actual native-only delivery (no isolated RGBA staging
            // or software compositor fallback accepted). Native export's own
            // mandatory decoded output parity gate is independent of this test.
            Environment.SetEnvironmentVariable(NativeMotionCompositionPreparation.OptInVariable, null);
            var folder = Path.Combine(Path.GetTempPath(), "cv-motion-native-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                foreach (var profile in new[] { VideoColourSpace.Rec709, VideoColourSpace.Rec2020Pq, VideoColourSpace.Rec2020Hlg })
                {
                    using var exportTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                    var delivery = settings with { Destination = Path.Combine(folder, profile + ".mp4"),
                        Codec = profile == VideoColourSpace.Rec709 ? ExportVideoCodec.H264 : ExportVideoCodec.Hevc,
                        Mode = ExportEncoderMode.HardwareOnly, OutputColour = profile, VideoBitrateKbps = 12000 };
                    var scene = grouped with { ColourSettings = new ColourManagementSettings(WorkingSpace: profile) };
                    if (profile != VideoColourSpace.Rec709)
                    {
                        bool refused = false;
                        try { _ = GpuCompositePlan.BuildHdrMonitor(scene, Array.Empty<MediaAsset>(), width, height); }
                        catch (NotSupportedException) { refused = true; }
                        Require(refused, "unqualified resident HDR confidence monitor was admitted");
                        Environment.SetEnvironmentVariable(NativeMotionHdrQualification.OptInVariable,"1");
                        try
                        {
                            var monitor=GpuCompositePlan.BuildHdrMonitor(scene,Array.Empty<MediaAsset>(),width,height);
                            using var qualified=NativeGpuCompositor.OpenHdrMonitor(monitor,width,height,exportTimeout.Token);
                            var evaluated=monitor.Evaluate(1);
                            Require(qualified.Render(evaluated.Times,evaluated.Layers,0,out _)==NativeGpuCompositor.FrameStatus.Presented,
                                "qualified HDR monitor failed to render");
                            qualified.DiscardFrame(0);
                        }
                        finally { Environment.SetEnvironmentVariable(NativeMotionHdrQualification.OptInVariable,null); }
                        var deliveryPlan = GpuCompositePlan.Build(scene, Array.Empty<MediaAsset>(),
                            nativeHdr: true, exactFramePlayback: true, deliveryCanvas: true,
                            deliveryWidth: width, deliveryHeight: height);
                        Require(deliveryPlan.HasResidentMotion && deliveryPlan.NativeHdrProfile == profile &&
                            deliveryPlan.HdrSourceProfiles().All(p => p == 0),
                            "HDR delivery converted individual child sources");
                    }
                    timer.Restart();
                    var result = await NativeGpuExportService.RenderAsync(scene, delivery, null, exportTimeout.Token);
                    Require(result.UsedNativeGpuCompositing && !result.FellBack && File.Exists(delivery.Destination),
                        "resident delivery fell back from native GPU");
                    Console.WriteLine($"PASS resident native {profile} delivery: {timer.Elapsed.TotalMilliseconds:0} ms");
                }
            }
            finally { Directory.Delete(folder, recursive: true); }
        }
        finally
        {
            for (var i = 0; i < names.Length; i++) Environment.SetEnvironmentVariable(names[i], old[i]);
        }
    }

    public static void Contracts()
    {
        var title = new TitleGraphic(Text: "A\u0301 👩‍🚀 B");
        Require(MotionCompositionService.UnitCount(title.Text, MotionTextUnit.Grapheme) == 3,
            "grapheme cluster split");
        Require(MotionCompositionService.UnitCount(title.Text, MotionTextUnit.Word) == 3, "word count");
        var recipe = new LayeredMotionSettings(MotionTextUnit.Grapheme, .15, .4, 80);
        var layers = MotionCompositionService.Plan(title, recipe, 4, 30, .2);
        Require(layers.Length == 3 && layers[0].Start == 0 &&
            layers.All(l => Math.Abs(l.Start + l.Duration - 4) < 1e-9), "common end/frame alignment");
        Require(layers.Select(l => l.Graphic.TextUnitIndex).SequenceEqual(new[] { 0, 1, 2 }),
            "logical indices");
        foreach (var layer in layers)
        {
            var reopened = JsonSerializer.Deserialize<TitleGraphic>(JsonSerializer.Serialize(layer.Graphic))!;
            Require(reopened == layer.Graphic, "layer metadata lost in JSON");
            GraphicOverlayService.Validate(reopened);
        }
        var project = new EditorProject();
        while (project.VideoTrackCount < layers.Length) project.InsertTrack(TimelineTrackKind.Video);
        project.LockedTracks[1] = true;
        try
        {
            MotionCompositionService.Insert(project, 0, 1, layers);
            throw new Exception("locked destination accepted");
        }
        catch (InvalidOperationException) { Require(project.Clips.Count == 0, "partial insertion"); }
        project.LockedTracks[1] = false;
        var clips = MotionCompositionService.Insert(project, 0, 1, layers);
        Require(clips.Length == layers.Length && clips[0].TrackIndex == 2 && clips[^1].TrackIndex == 0,
            "layer order");
        Require(clips.All(c => c.Keyframes.Count == 2 && c.VideoFadeIn > 0), "editable motion keys");
        try
        {
            MotionCompositionService.Insert(project, 0, 1, layers);
            throw new Exception("overlap accepted");
        }
        catch (InvalidOperationException) { Require(project.Clips.Count == layers.Length, "partial overlap insertion"); }
        Require(MotionGraphicsTemplateLibrary.BuiltIns().Where(t => t.Composition is not null)
            .All(MotionGraphicsTemplateLibrary.Valid), "built-in layered template rejected");
        var grouped = new EditorProject();
        var artwork = new TitleGraphic(Text: "ONE TWO", Composition:
            new MotionComposition(new LayeredMotionSettings(MotionTextUnit.Word,
                Overrides: new[] { new MotionLayerOverride(1, X: 30, Opacity: .5) }), 4, .2));
        GraphicOverlayService.Validate(artwork);
        var parent = grouped.AddTitle(artwork, 0, 0);
        parent.Duration = 4;
        parent.Opacity = .8;
        var reopenedTitle = JsonSerializer.Deserialize<TitleGraphic>(JsonSerializer.Serialize(artwork))!;
        Require(reopenedTitle.Composition?.Settings.Overrides?.Single().X == 30, "layer overrides lost");
        var snapshot = TimelineRenderService.Capture(grouped);
        var child = snapshot.Clips.Single().NestedSequence!;
        Require(child.TransparentComposition && child.Clips.Count == 2 &&
            child.Clips[1].Effects.PositionX == 30 && child.Clips[1].Effects.Opacity == .5,
            "single clip composition did not expand to independent render layers");
        Require(snapshot.Clips.Single().Effects.Opacity == .8, "group opacity lost");
        var window = TimelinePreviewGraph.Slice(snapshot, 1, .5);
        Require(window.Clips.Single().NestedSequence!.TransparentComposition, "preview lost alpha contract");
        var output = new ExportSettings("composition-test.mp4", "mpeg4", 960, 540, 1000);
        var filter = TimelineRenderService.BuildFilterGraph(snapshot, output, includeAudio: false);
        Require(filter.Contains("black@0") && filter.Contains("format=bgra[n0_vout]"),
            "grouped composition output is not transparent");
        var mutable = new[] { new MotionLayerOverride(0, X: 10) };
        parent.Title = artwork with { Composition = new MotionComposition(
            new LayeredMotionSettings(MotionTextUnit.Word, Overrides: mutable), 4, .2) };
        var saved = TimelineClipState.Capture(parent);
        mutable[0] = mutable[0] with { X = 50 };
        Require(saved.Restore().Title!.Composition!.Settings.Overrides!.Single().X == 10,
            "undo snapshot shares mutable composition data");
        Require(TimelineClipState.Capture(parent).Title!.Composition!.Settings.Overrides!.Single().X == 50,
            "changed composition was not detected");
        var nativeRejected = false;
        try { NativeHdrNestedPlan.Flatten(snapshot); }
        catch (NotSupportedException) { nativeRejected = true; }
        Require(nativeRejected, "native HDR flattened transparent composition");
        var animated = MotionCompositionService.Plan(new TitleGraphic(Text: "TEST"),
            new LayeredMotionSettings(Preset: MotionEntrancePreset.Pop, Exit: MotionExitPreset.Shrink), 4, 30, .3);
        Require(MotionCompositionService.Keys(animated.Single()).Count(k => k.Property == ClipKeyframeProperty.Zoom) == 4,
            "entrance/exit key generation");
        var keyed = new LayeredMotionSettings(MotionTextUnit.Whole, Overrides: new[]
        {
            new MotionLayerOverride(0, Blend: ClipBlendMode.Screen,
                Mask: new MotionLayerMask(MotionLayerMaskKind.Ellipse),
                Keys: new[] { new ClipKeyframe(ClipKeyframeProperty.PositionY, 0, 20),
                    new ClipKeyframe(ClipKeyframeProperty.PositionY, 1, -20, KeyframeEasing.Bezier) })
        });
        var authored = MotionCompositionService.Plan(new TitleGraphic(Text: "TEST"), keyed, 4, 30, .2).Single();
        Require(authored.Graphic.RasterMask is null && authored.DynamicMask("test")?.Shape == ClipMaskShape.Ellipse &&
            authored.Placement.Blend == ClipBlendMode.Screen &&
            MotionCompositionService.Keys(authored).Last().Time == 4, "layer mask/blend/curve lost");
        Require(Math.Abs(ClipKeyframeMath.EvaluateSorted(0, MotionCompositionService.Keys(authored), 2)) < 1e-8,
            "normalized custom curve did not replace preset");
        var blend = BlendFilterBuilder.Composite(ClipBlendMode.Screen, 1, "x=0:y=0:", 960, 540,
            "30", "4", "eval=frame:format=auto:repeatlast=0:eof_action=pass", transparentBase: true);
        Require(blend.Contains("maskedmerge") && blend.Contains("[blendbackmask1]"), "transparent backdrop blend correction");
        var flatProject = new EditorProject();
        var neutral = flatProject.AddTitle(new TitleGraphic(Text: "AV office", Composition:
            new MotionComposition(new LayeredMotionSettings(MotionTextUnit.Word), 4, .2)), 0, 0);
        neutral.Duration = 4;
        var flatSnapshot = TimelineRenderService.Capture(flatProject);
        var native = NativeMotionCompositionPlan.Flatten(flatSnapshot, requireOptIn: false);
        Require(native.Clips.Count == 2 && native.Clips.All(c => c.IsStillImage && c.NestedSequence is null),
            "native neutral group expansion");
        var rejected = false;
        try { NativeMotionCompositionPlan.Flatten(flatSnapshot with { Clips = new[] {
            flatSnapshot.Clips[0] with { Effects = new ClipEffects(Opacity: .5) } } }, requireOptIn: false); }
        catch (NotSupportedException) { rejected = true; }
        Require(rejected, "non-neutral group admitted to flattened native path");
        var fixture = Fixture();
        var source = TimelineNestedGraph.LeafInputs(fixture).First().SourcePath;
        var png = File.ReadAllBytes(source);
        Require(png.AsSpan(37, 4).SequenceEqual("cvGr"u8), "native vector recipe missing from generated artwork");
        using var bitmap = SKBitmap.Decode(source);
        Require(bitmap is not null && bitmap.Width == 1920, "private recipe broke ordinary PNG decoding");
        var movingMask = new MotionLayerMask(Feather: .05, CenterKeys: new[]
        {
            new MaskTrackPoint(0, .25, .5), new MaskTrackPoint(1, .75, .5)
        });
        Require(MotionLayerMask.Valid(movingMask), "animated feathered mask rejected");
        var dynamicMask = movingMask.ToClipMask(4, "test");
        Require(ClipMask.IsValid(dynamicMask, 4) && Math.Abs(dynamicMask.CenterAt(2).X - .5) < 1e-8,
            "mask clock did not scale with the layer");
        Require(!MotionLayerMask.Valid(movingMask with { CenterKeys = new[] { new MaskTrackPoint(1, .5, .5),
            new MaskTrackPoint(0, .5, .5) } }), "unordered mask keys accepted");
        var group = snapshot.Clips.Single();
        Require(NativeMotionCompositionPreparation.Eligible(group, group.NestedSequence!,
            new ExportSettings("fixture.mp4", "mpeg4", 1920, 1080, 1000)),
            "non-neutral group cannot enter isolated native staging");
        Require(!NativeMotionCompositionPreparation.Eligible(group, group.NestedSequence!,
            new ExportSettings("fixture.mp4", "mpeg4", 1080, 1920, 1000)),
            "unsupported staging canvas accepted");
        Require(MotionCompositionService.UnitCount("A\u2067ב\u2069B", MotionTextUnit.Grapheme) == 3,
            "bidi format controls consumed animated graphemes");
        var isolate = "A \u2067אב\u2069 B";
        if (MotionTextLayout.TryResolveIcuLevels(isolate, out var levels))
            Require((levels[3] & 1) == 1 && (levels[4] & 1) == 1 &&
                (levels[0] & 1) == 0 && (levels[^1] & 1) == 0, "ICU isolate embedding levels");
        Require(MotionTextLayout.VisualOrder(new byte[] { 0, 1, 1, 0 }).SequenceEqual(new[] { 0, 2, 1, 3 }),
            "bidirectional visual level order");
        using (var paint = new SKPaint { Typeface = SKTypeface.Default, TextSize = 92 })
        using (var layout = new MotionTextLayout(paint, "Arial"))
        {
            var mixed = "ABC שלום 123";
            var shaped = layout.Shape(mixed, 0);
            Require(shaped.Width > 0 && shaped.Runs.SelectMany(run => run.Clusters)
                .All(cluster => cluster >= 0 && cluster < mixed.Length), "glyph cluster indices lost through fallback");
            if (OperatingSystem.IsWindows())
                Require(MotionTextLayout.Itemize(mixed).Any(run => (run.Level & 1) != 0),
                    "Windows itemizer failed to resolve RTL text");
            foreach (var text in new[] { isolate, "مرحبا 123 (ABC)", "A\u0301 हिन्दी 👩‍🚀",
                "שלום English 42 — مرحبا", "日本語 Latin Ελληνικά" })
            {
                var line = layout.Shape(text, 0);
                Require(line.Width > 0 && line.Runs.All(run =>
                    run.Glyphs.Length == run.Points.Length && run.Glyphs.Length == run.Clusters.Length &&
                    run.Clusters.All(cluster => cluster >= 0 && cluster < text.Length) &&
                    run.Points.All(point => float.IsFinite(point.X) && float.IsFinite(point.Y))),
                    "complex text shaping lost valid glyph/cluster coordinates");
                Require(layout.Wrap(text, 0, 150).Length > 0, "complex paragraph wrapping returned no lines");
            }
        }
        Require(MotionPreviewBlend.Channel(ClipBlendMode.Subtract, 192, 64) == 128 &&
            MotionPreviewBlend.Channel(ClipBlendMode.SoftLight, 192, 64) == 166 &&
            MotionPreviewBlend.Channel(ClipBlendMode.Add, 192, 64) == 255 &&
            MotionPreviewBlend.Channel(ClipBlendMode.ColorBurn, 192, 64) == 3,
            "FFmpeg blend channel arithmetic");
        var emptyBackdrop = new byte[4];
        var premulSource = new byte[] { 50, 20, 10, 128 };
        MotionPreviewBlend.Composite(emptyBackdrop, premulSource, ClipBlendMode.Subtract);
        Require(emptyBackdrop.SequenceEqual(premulSource), "blend erased source over a transparent backdrop");
        var opaqueBackdrop = new byte[] { 192, 64, 128, 255 };
        MotionPreviewBlend.Composite(opaqueBackdrop, new byte[] { 64, 192, 64, 255 }, ClipBlendMode.Subtract);
        Require(opaqueBackdrop.SequenceEqual(new byte[] { 128, 0, 64, 255 }), "subtract preview did not match render semantics");
        var oldResident = Environment.GetEnvironmentVariable(NativeMotionResidentPlan.OptInVariable);
        try
        {
            Environment.SetEnvironmentVariable(NativeMotionResidentPlan.OptInVariable, "1");
            var resident = GpuCompositePlan.Build(snapshot, Array.Empty<MediaAsset>());
            Require(resident.HasResidentMotion && resident.Layers.Select(l => l.MotionRole)
                .SequenceEqual(new[] { 1, 1, 2 }), "resident group boundary was flattened");
            Require(resident.SourcePaths[0].StartsWith(NativeMotionResidentPlan.ChildPrefix) &&
                resident.SourcePaths[^1].StartsWith(NativeMotionResidentPlan.ParentPrefix),
                "native bindings lost group roles");
            var shifted = snapshot with { DurationSeconds = 5, Clips = new[] {
                snapshot.Clips.Single() with { Start = 1, SourceIn = 1, Duration = 2 } } };
            var trimmed = GpuCompositePlan.Build(shifted, Array.Empty<MediaAsset>());
            Require(trimmed.Evaluate(.5).Times.All(t => t < 0) &&
                trimmed.Evaluate(1.5).Times.All(t => t >= 0) &&
                trimmed.Evaluate(3).Times.All(t => t < 0), "resident trim leaked child outside group");
            var originalFrame = resident.Evaluate(1.5);
            var trimmedFrame = trimmed.Evaluate(1.5);
            Require(originalFrame.Layers[1].Transform == trimmedFrame.Layers[1].Transform &&
                originalFrame.Layers[1].Colour == trimmedFrame.Layers[1].Colour,
                "resident trim restarted authored child transform or opacity");
            Require(!NativeMotionResidentPlan.Root(shifted, 960, 540).Clips.Any(c => c.NestedSequence is not null),
                "resident planning surrogate retained recursive video");
        }
        finally { Environment.SetEnvironmentVariable(NativeMotionResidentPlan.OptInVariable, oldResident); }
        var shapeA = new MotionShape(Width: 200);
        var shapeB = new MotionShape(Width: 300);
        var authoredTitle = new TitleGraphic(Text: "Title", Shapes: new[] { shapeA, shapeB },
            Composition: new MotionComposition(new LayeredMotionSettings(Stagger: 0,
                Overrides: new[] { new MotionLayerOverride(0, X: 50), new MotionLayerOverride(2, Y: 60) }), 4, .2));
        var reordered = MotionCompositionService.MigrateArtwork(authoredTitle,
            authoredTitle with { Shapes = new[] { shapeB, shapeA } });
        Require(reordered.Composition!.Settings.Overrides!.Single(o=>o.X==50).Index==1 &&
            reordered.Composition.Settings.Overrides.Single(o=>o.Y==60).Index==2,
            "reordering shape transferred override to wrong artwork");
        var deleted = MotionCompositionService.MigrateArtwork(reordered,
            reordered with { Shapes = new[] { reordered.Shapes![0] } });
        Require(deleted.Composition!.Settings.Overrides!.Count==1 &&
            deleted.Composition.Settings.Overrides.Single().Index==1,
            "deleted shape retained orphaned override");
        var fastRecipe = new LayeredMotionSettings(Entrance: .49, Exit: MotionExitPreset.None);
        var fastTitle = new TitleGraphic(Text: "Fast", Composition: new MotionComposition(fastRecipe,.5,0));
        GraphicOverlayService.Validate(fastTitle);
        Require(MotionCompositionService.Plan(fastTitle with { Composition = null },fastRecipe,.5,60,0).Length==1,
            "30 FPS recipe validation rejected a valid 60 FPS composition");
        var lane = MotionCompositionService.Plan(new TitleGraphic(Text: "Lane"),
            new LayeredMotionSettings(Preset: MotionEntrancePreset.Slide, Overrides: new[] {
                new MotionLayerOverride(0, ReplacedLanes: new[] { ClipKeyframeProperty.PositionY }) }),
            4, 60, .2).Single();
        Require(!MotionCompositionService.Keys(lane).Any(k=>k.Property==ClipKeyframeProperty.PositionY),
            "explicit empty lane resurrected preset animation");
        var words = new TitleGraphic(Text: "First second",
            Composition: new MotionComposition(new LayeredMotionSettings(MotionTextUnit.Word,
                Overrides: new[] { new MotionLayerOverride(1, X: 80) }),4,.2));
        var changed = MotionCompositionService.MigrateArtwork(words, words with { Text = "Different text" });
        Require(changed.Composition!.Settings.Overrides!.Count==0,
            "changed segmented text retained unrelated overrides");
        var styled = TitleStyleLibrary.Apply(new TitleGraphic(Layout: TitleLayout.Top),
            reordered with { ShapedTypography = true });
        Require(styled.ShapedTypography && styled.Composition == reordered.Composition &&
            styled.Shapes == reordered.Shapes && styled.Layout == reordered.Layout,
            "style replaced structural composition metadata");
        foreach(var canvas in new[]{new SequenceSettings { Width=8192,Height=128 },
            new SequenceSettings { Width=128,Height=8192 },new SequenceSettings { Width=8192,Height=8192 },
            new SequenceSettings { Width=3840,Height=2160 }})
        {
            var raster=GraphicOverlayService.TitleCanvas(canvas);
            var logical=GraphicOverlayService.TitleLayoutCanvas(canvas);
            Require(raster.Width<=GraphicOverlayService.MaximumArtworkDimension &&
                raster.Height<=GraphicOverlayService.MaximumArtworkDimension &&
                (long)raster.Width*raster.Height*4*MotionCompositionService.MaxLayers<=GraphicOverlayService.MaximumCompositionRasterBytes &&
                Math.Abs(raster.Width/(double)raster.Height/logical.Width*logical.Height-1)<.02,
                "extreme artwork raster exceeded its bound or distorted the canvas");
        }
        // Black/white/neutral Rec.2020 code patches independently check
        // packed DXGI channel ordering and limited-range YUV conversion.
        foreach(var (word,y,u,v) in new[]{(0xC0000000u,64,512,512),(0xFFFFFFFFu,940,512,512),
            (0xC00003FFu,294,387,960),(0xFFF00000u,116,960,476)})
        {
            var packed=new byte[16];
            for(int i=0;i<4;i++)System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(packed.AsSpan(i*4),word);
            var yuv=new byte[12];
            NativeMotionHdrQualification.ConvertToYuv420(packed,yuv,2,2);
            int Code(int at)=>System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(yuv.AsSpan(at,2));
            Require(Enumerable.Range(0,4).All(i=>Math.Abs(Code(i*2)-y)<=1) &&
                Math.Abs(Code(8)-u)<=1 && Math.Abs(Code(10)-v)<=1,"HDR packed signal conversion mismatch");
        }
        // A nearly all-black frame must not hide one missing bright glyph.
        const int sparseWidth=128,sparseHeight=128;
        var sparsePacked=new byte[sparseWidth*sparseHeight*4];
        var sparseActual=new byte[sparseWidth*sparseHeight*3];
        NativeMotionHdrQualification.ConvertToYuv420(sparsePacked,sparseActual,sparseWidth,sparseHeight);
        var sparseExpected=sparseActual.ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(sparseExpected.AsSpan(100,2),940);
        Require(HdrScopeMath.PassesTenBitYuv420Parity(sparseExpected,sparseActual,sparseWidth,sparseHeight) &&
            !NativeMotionHdrQualification.PassesSignalParity(sparseExpected,sparseActual,sparseWidth,sparseHeight),
            "HDR proof diluted a missing glyph over black canvas");
        Require(NativeMotionHdrQualification.PassesSignalParity(sparseExpected,sparseExpected,sparseWidth,sparseHeight),
            "HDR proof rejected identical sparse artwork");
        // A child entrance lasting 1s is retained from source .6s to .9s.
        // Its witness must lie in the retained interval, not at .5s.
        var witnessParent=snapshot.Clips.Single();
        var witnessChild=witnessParent.NestedSequence!;
        witnessChild=witnessChild with { Clips=witnessChild.Clips.Select(c=>c with
            { Start=0,Duration=4,VideoFadeIn=1,VideoFadeOut=0,Keyframes=Array.Empty<ClipKeyframe>() }).ToArray() };
        var witnessScene=snapshot with { DurationSeconds=4,Clips=new[]{witnessParent with
            { Start=2,SourceIn=.6,Duration=.3,NestedSequence=witnessChild }} };
        Require(NativeMotionResidentPlan.ParityFrames(witnessScene,960,540).Any(f=>f==64 || f==65),
            "trimmed incoming fade lost its visible midpoint witness");
        Require(MotionParentParity.Witnesses(witnessScene,960,540).Any(f=>f==64 || f==65),
            "final-parent proof lost nested visible fade witness");
        MotionTypographyReferenceChecks.Run();
        var wrapped = "abc אבג   123";
        if (MotionTextLayout.TryResolveIcuLevels(wrapped, 0, 10, out var lineLevels))
            Require(lineLevels.Length==10 && lineLevels[^1]==0,
                "ICU line-level whitespace was not reset");
        Console.WriteLine("PASS advanced motion composition contracts");
    }
}
