using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using CrypticVideo.Models;
using CrypticVideo.Services;

if (SubjectInferenceWorker.IsMode(args))
{
    Environment.ExitCode=SubjectInferenceWorker.Run();
    return;
}
if (NativeOpticalFlowTracker.IsMode(args))
{
    Environment.ExitCode=NativeOpticalFlowTracker.Run();
    return;
}
if (NativeExportWorker.IsMode(args))
{
    Environment.ExitCode = NativeExportWorker.Run();
    return;
}

if (args.Length == 0)
{
    CrypticVideo.Tests.ProfessionalUsabilityChecks.Contracts();
    CrypticVideo.Tests.MotionCompositionChecks.Contracts();
}
if (args.Length > 0 && args[0] == "--motion-graphics-smoke")
{
    try
    {
        if (args.Length is < 2 or > 3 || args.Length == 3 && args[2] != "--native")
            throw new ArgumentException("Usage: --motion-graphics-smoke <ffmpeg executable> [--native]");
        CrypticVideo.Tests.MotionCompositionChecks.Contracts();
        await CrypticVideo.Tests.MotionCompositionChecks.PixelsAsync(args[1], args.Length == 3);
    }
    catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
    return;
}
CrypticVideo.Tests.SubjectRotoscopeChecks.Contracts();
CrypticVideo.Tests.DenseSubjectChecks.Contracts();
CrypticVideo.Tests.AdvancedKeyframeChecks.Contracts();
if (args.Length > 0 && args[0] == "--advanced-keyframe-smoke")
{
    try
    {
        if (args.Length != 2) throw new ArgumentException("Usage: --advanced-keyframe-smoke <ffmpeg executable>");
        await CrypticVideo.Tests.AdvancedKeyframeChecks.PixelsAsync(args[1]);
    }
    catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
    return;
}
CrypticVideo.Tests.SecondaryColourChecks.Contracts();
if (args.Length > 0 && args[0] == "--secondary-colour-smoke")
{
    try
    {
        if (args.Length != 2)
            throw new ArgumentException("Usage: --secondary-colour-smoke <ffmpeg executable>");
        await CrypticVideo.Tests.SecondaryColourChecks.PixelsAsync(args[1]);
        Console.WriteLine("PASS HSL secondary colour pixel qualification");
    }
    catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
    return;
}
CrypticVideo.Tests.NativePrerenderSmoke.ContractChecks();
CrypticVideo.Tests.NativePrerenderP1Checks.Contracts();
if (args.Length > 0 && args[0] == "--native-prerender-p1-smoke")
{
    try
    {
        if (args.Length != 2)
            throw new ArgumentException("Usage: --native-prerender-p1-smoke <1080p30-SDR.mp4>");
        await CrypticVideo.Tests.NativePrerenderP1Checks.HardwareAsync(args[1]);
        Console.WriteLine("PASS native alpha intermediate and GPU playback qualification");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("FAIL native pre-render P1 qualification: " + ex);
        Environment.ExitCode = 1;
    }
    return;
}
if (args.Length > 0 && args[0] == "--native-prerender-smoke")
{
    try
    {
        if (args.Length != 2)
            throw new ArgumentException("Usage: --native-prerender-smoke <1080p30-SDR.mp4>");
        await CrypticVideo.Tests.NativePrerenderSmoke.RunAsync(args[1]);
        Console.WriteLine("PASS required native GPU pre-render hardware acceptance");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("FAIL native GPU pre-render: " + ex);
        Environment.ExitCode = 1;
    }
    return;
}

// Opt-in real-media fidelity matrix; dispatch before the ordinary checks.
if (args.Length > 0 && args[0] == "--fidelity-v2")
{
    try
    {
        if (args.Length is < 2 or > 3 || (args.Length == 3 && args[2] != "--software-only"))
            throw new ArgumentException("Usage: --fidelity-v2 <report-directory> [--software-only]");
        Environment.ExitCode = await CrypticVideo.Tests.RenderingFidelityV2.RunAsync(
            args[1], requireNative: args.Length == 2);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("FAIL Rendering Fidelity 2.0: " + ex);
        Environment.ExitCode = 1;
    }
    return;
}

if (args.Length > 0 && args[0] == "--timeline-vfr-smoke")
{
    try
    {
        if (args.Length != 2) throw new ArgumentException("Usage: --timeline-vfr-smoke <generated sparse VFR fixture>");
        await TimelineVfrSmoke.RunAsync(args[1]);
        Console.WriteLine("PASS real VFR floor, adjacent stepping and verified decode reuse");
    }
    catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
    return;
}

if (args.Length > 0 && args[0] == "--timeline-bench")
{
    try
    {
        if (args.Length != 2) throw new ArgumentException("Usage: --timeline-bench <report.json>");
        TimelinePerformanceBenchmark.Run(args[1]);
    }
    catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
    return;
}

// Dispatch isolated stress workers before running the ordinary regression suite.
if (ReliabilityStress.IsMode(args))
{
    Environment.ExitCode = await ReliabilityStress.RunAsync(args);
    return;
}

if (args.Length > 0 && args[0] == "--media-search-scene-smoke")
{
    try
    {
        if (args.Length != 2) throw new ArgumentException("Usage: --media-search-scene-smoke <two-shot video with cut at 1s>");
        var asset = await FfmpegMediaService.ProbeAsync(Path.GetFullPath(args[1]));
        var cuts = await IntelligentMediaSearch.DetectScenesAsync(asset, CancellationToken.None);
        if (cuts.Length != 1 || Math.Abs(cuts[0].Time - 1) > .05)
            throw new InvalidOperationException("Expected one scene change at 1s.");
        Console.WriteLine("PASS FFmpeg scene detection");
    }
    catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
    return;
}

if (args.Length > 0 && args[0] == "--native-export-p1")
{
    try
    {
        await CrypticVideo.Tests.NativeExportP1Checks.RunAsync(args.Skip(1).ToArray());
        Console.WriteLine("PASS native GPU export P1 acceptance");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("FAIL native GPU export P1 acceptance: " + ex);
        Environment.ExitCode = 1;
    }
    return;
}

if (args.Length > 0 && args[0] == "--native-export-smoke")
{
    try
    {
        if (args.Length < 2 || args.Skip(2).Any(a => a is not ("--av1" or "--benchmark")))
            throw new ArgumentException("Usage: --native-export-smoke <tagged-video-with-audio.mp4> [--av1] [--benchmark]");
        await CrypticVideo.Tests.NativeExportSmoke.RunAsync(args[1],
            av1: args.Contains("--av1"), benchmark: args.Contains("--benchmark"));
        Console.WriteLine("PASS native GPU export hardware acceptance");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("FAIL native GPU export hardware acceptance: " + ex);
        Environment.ExitCode = 1;
    }
    return;
}

if (args.Length > 0 && args[0] == "--subject-model-smoke")
{
    try
    {
        if(args.Length!=3)throw new ArgumentException("Usage: --subject-model-smoke <trusted self-contained model.onnx> <video with subject>");
        var before=SubjectModelCache.Stats;
        var model=await SubjectModelCache.ValidateAsync(Path.GetFullPath(args[1]),CancellationToken.None);
        var first=await SubjectIsolationService.IsolateAsync(args[2],0,model,CancellationToken.None);
        var second=await SubjectIsolationService.IsolateAsync(args[2],0,model,CancellationToken.None);
        var after=SubjectModelCache.Stats;
        if(after.Loads!=before.Loads+1 || after.Hits<before.Hits+2 ||
            !first.Vertices.SequenceEqual(second.Vertices) || !first.RingCounts.SequenceEqual(second.RingCounts))
            throw new InvalidOperationException("Subject session was not reused or inference was nondeterministic.");
        var rejected=false;
        try {SubjectModelCache.Use(model with {Sha256=new string('0',64)},CancellationToken.None,_=>true);}
        catch(InvalidOperationException){rejected=true;}
        if(!rejected || SubjectModelCache.Stats.Resident)
            throw new InvalidOperationException("Changed model fingerprint did not retire the cached session.");
        Console.WriteLine("PASS local model validation, repeat inference, cache reuse and fingerprint invalidation");
    }
    catch(Exception ex){Console.Error.WriteLine("FAIL subject model acceptance: "+ex);Environment.ExitCode=1;}
    finally {SubjectModelCache.Clear();}
    return;
}

if (args.Length > 0 && args[0] == "--expanded-effects-smoke")
{
    try
    {
        if (args.Length != 2)
            throw new ArgumentException("Usage: --expanded-effects-smoke <ffmpeg executable>");
        await ExpandedVideoEffectsChecks.RunFfmpegAsync(args[1]);
        Console.WriteLine("PASS expanded video effect FFmpeg acceptance");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("FAIL expanded video effect FFmpeg acceptance: " + ex);
        Environment.ExitCode = 1;
    }
    return;
}

// This headless console harness is intentionally opt-in. It exercises the
// same production frame-identity, keyframe and undo paths used by the GUI,
// without Avalonia windows, FFmpeg launches or an automated CI workflow.
var passed = 0;
var total = 0;
void Check(string name, Action test)
{
    total++;
    try
    {
        test();
        Console.WriteLine("PASS " + name);
        passed++;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine("FAIL " + name + ": " + error);
        Environment.ExitCode = 1;
    }
}

void Expect(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

void Near(double actual, double expected, string message) =>
    Expect(Math.Abs(actual - expected) < 1e-6,
        $"{message}: expected {expected}, observed {actual}");

Check("assisted rough-cut frame plans are idempotent at fractional rates", () =>
{
    foreach (var fps in new[] { 24d, 25d, 30000d / 1001, 60000d / 1001, 60d })
    {
        var duration = 100.5 / fps;
        var input = new[] { new SmartEditRange(3 / fps, 17 / fps, "first"),
            new SmartEditRange(23 / fps, duration, "last") };
        var frames = SmartEditingService.PlanFrames(input, duration, fps);
        Expect(frames.Length == 2 && frames[0].First == 3 && frames[0].End == 17 &&
            frames[1].First == 23 && frames[1].End == 100, "frame rounding or tail bounds");
        var roundTrip = SmartEditingService.Merge(input, duration, fps);
        Expect(SmartEditingService.PlanFrames(roundTrip, duration, fps).SequenceEqual(frames), "repeated rounding drift");
    }
});

Check("assisted source snapshots reject changed linked media and offsets", () =>
{
    string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".mp4");
    string audioPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".wav");
    try
    {
        File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
        File.WriteAllBytes(audioPath, new byte[] { 4, 5, 6 });
        var project = new EditorProject();
        var video = new MediaAsset { FilePath = path, HasVideo = true, DurationSeconds = 20 };
        var audio = new MediaAsset { FilePath = audioPath, HasAudio = true, DurationSeconds = 20 };
        project.Media.Add(video); project.Media.Add(audio);
        var first = project.AddToTimeline(video, 2, 0);
        var second = project.AddToTimeline(audio, 4, 0);
        first.LinkGroupId = second.LinkGroupId = "linked";
        first.Duration = second.Duration = 5;
        var snapshot = new AssistedSourceGuard.Snapshot(project, project.ActiveSequence, first);
        Expect(snapshot.Current(project), "valid group rejected");
        var audioSnapshot = new AssistedSourceGuard.Snapshot(project, project.ActiveSequence, second);
        audioSnapshot.RequireOriginalAudio(); // silent linked picture is compatible
        video.HasAudio = true;
        bool rejectedAudio = false;
        try { audioSnapshot.RequireOriginalAudio(); }
        catch (InvalidOperationException) { rejectedAudio = true; }
        Expect(rejectedAudio, "independent embedded soundtrack accepted");
        first.SuppressEmbeddedAudio = true;
        audioSnapshot.RequireOriginalAudio();
        first.SuppressEmbeddedAudio = false;
        video.HasAudio = false;
        second.SourceIn = .5;
        Expect(!snapshot.Current(project), "changed linked offset accepted");
        second.SourceIn = 0;
        var frames = SmartEditingService.PlanFrames(new[] { new SmartEditRange(1, 2, "cut") }, 5, project.FrameRate);
        var result = SmartEditingService.AssembleFrames(project, project.ActiveSequenceId, first.Id, frames, "Cut");
        Expect(result.Clips.Count == 2 && result.Clips.All(c => Math.Abs(c.Duration - 1) < 1e-7), "linked assembly");
        File.AppendAllText(audioPath, "changed");
        Expect(!snapshot.Current(project), "changed linked recording accepted");
    }
    finally { File.Delete(path); File.Delete(audioPath); }
});

Check("visual candidate caps preserve separated shots and source windows", () =>
{
    var asset = new MediaAsset { DurationSeconds = 100, HasVideo = true };
    var hits = Enumerable.Range(0, 20).Select(i =>
        new IntelligentMediaSearch.Hit(asset, 5 + i * .01, "visual", "duplicate", 1 - i * .01))
        .Append(new IntelligentMediaSearch.Hit(asset, 30, "visual", "separate", .5))
        .Append(new IntelligentMediaSearch.Hit(asset, 80, "visual", "separate", .4)).ToArray();
    var all = IntelligentMediaSearch.DiverseVisualCandidates(hits, 3, 3);
    Expect(all.Length == 3, "nearby samples exhausted candidate limit");
    var trimmed = IntelligentMediaSearch.DiverseVisualCandidates(hits, 3, 2, (25, 90));
    Expect(trimmed.Length == 2 && trimmed.All(h => h.Time >= 25), "out-of-window samples retained");
});

Check("reframe position curves remain inside animated zoom envelopes between samples", () =>
{
    const double duration = 4;
    var proposed = Enumerable.Range(0, 17)
        .Select(i => new MaskTrackPoint(i / 4d, .9, -.8)).ToArray();
    var variants = new[]
    {
        new[] { new ClipKeyframe(ClipKeyframeProperty.Zoom, 0, 2, KeyframeEasing.EaseIn),
            new ClipKeyframe(ClipKeyframeProperty.Zoom, 1.13, 1, KeyframeEasing.EaseOut),
            new ClipKeyframe(ClipKeyframeProperty.Zoom, duration, 2) },
        new[] { new ClipKeyframe(ClipKeyframeProperty.Zoom, 0, 2, KeyframeEasing.Hold),
            new ClipKeyframe(ClipKeyframeProperty.Zoom, 1.13, 1, KeyframeEasing.Hold),
            new ClipKeyframe(ClipKeyframeProperty.Zoom, 1.19, 2) },
        new[] { new ClipKeyframe(ClipKeyframeProperty.Zoom, 0, 2, KeyframeEasing.Bezier)
            { BezierOut = -.35, BezierIn = -.35, BezierTimeOut = .1, BezierTimeIn = .8 },
            new ClipKeyframe(ClipKeyframeProperty.Zoom, duration, 2) },
        new[] { new ClipKeyframe(ClipKeyframeProperty.Zoom, .2, 2, KeyframeEasing.Hold),
            new ClipKeyframe(ClipKeyframeProperty.Zoom, 1.130001, 1, KeyframeEasing.Hold),
            new ClipKeyframe(ClipKeyframeProperty.Zoom, 1.130003, 2) },
        Array.Empty<ClipKeyframe>()
    };
    foreach (var zoom in variants)
    {
        var plan = AutomaticReframePlanning.SafePanKeys(proposed, duration, 2, zoom,
            960, 540, 540, 540, 24, 100);
        var x = plan.Select(p => new ClipKeyframe(ClipKeyframeProperty.PositionX, p.Time, p.X)).ToArray();
        var y = plan.Select(p => new ClipKeyframe(ClipKeyframeProperty.PositionY, p.Time, p.Y)).ToArray();
        foreach (var key in zoom)
            Expect(plan.Any(p => ClipKeyframeMath.TimeSlot(p.Time) == ClipKeyframeMath.TimeSlot(key.Time)),
                "authored zoom boundary was discarded");
        foreach (var key in zoom)
        foreach (var time in new[] { Math.BitDecrement(key.Time), key.Time, Math.BitIncrement(key.Time) })
        {
            if (time < 0 || time > duration) continue;
            double z = ClipKeyframeMath.EvaluateSorted(2, zoom, time);
            Expect(Math.Abs(ClipKeyframeMath.EvaluateSorted(0, x, time)) <= (960 * z - 540) / 2 + 1e-6 &&
                Math.Abs(ClipKeyframeMath.EvaluateSorted(0, y, time)) <= (540 * z - 540) / 2 + 1e-6,
                "one-sided Hold boundary exposes canvas");
        }
        foreach (var rate in SequenceFrameRate.Standard)
        for (long frame = 0; frame <= Math.Ceiling(duration * rate.Value); frame++)
        {
            double time = Math.Min(duration, frame / rate.Value);
            double z = ClipKeyframeMath.EvaluateSorted(2, zoom, time);
            double px = ClipKeyframeMath.EvaluateSorted(0, x, time);
            double py = ClipKeyframeMath.EvaluateSorted(0, y, time);
            Expect(Math.Abs(px) <= (960 * z - 540) / 2 + 1e-6 &&
                Math.Abs(py) <= (540 * z - 540) / 2 + 1e-6, "interpolated pan exposes canvas");
        }
        Expect(plan.Any(p => Math.Abs(p.X) > 1), "useful horizontal pan discarded");
    }

    // A narrow Bezier trough exists between the ordinary quarter-second samples.
    var narrow = new[]
    {
        new ClipKeyframe(ClipKeyframeProperty.Zoom, 0, 2),
        new ClipKeyframe(ClipKeyframeProperty.Zoom, 1.01, 2, KeyframeEasing.Bezier)
            { BezierOut = -.35, BezierIn = -.35 },
        new ClipKeyframe(ClipKeyframeProperty.Zoom, 1.09, 2),
        new ClipKeyframe(ClipKeyframeProperty.Zoom, duration, 2)
    };
    var safe = AutomaticReframePlanning.SafePanKeys(proposed, duration, 2, narrow,
        960, 540, 540, 540, 24, 100);
    Expect(safe.Any(p => p.Time > 1.01 && p.Time < 1.09), "Bezier extremum omitted");
    var safeY = safe.Select(p => new ClipKeyframe(ClipKeyframeProperty.PositionY, p.Time, p.Y)).ToArray();
    for (int i = 0; i <= 1000; i++)
    {
        double time = 1.01 + .08 * i / 1000;
        double z = ClipKeyframeMath.EvaluateSorted(2, narrow, time);
        Expect(Math.Abs(ClipKeyframeMath.EvaluateSorted(0, safeY, time)) <=
            (540 * z - 540) / 2 + 1e-6, "subframe Bezier dip violated");
    }
    bool underfillRejected = false, budgetRejected = false;
    try { AutomaticReframePlanning.SafePanKeys(proposed, duration, .75, Array.Empty<ClipKeyframe>(),
        960, 540, 540, 540, 24, 100); }
    catch (InvalidOperationException) { underfillRejected = true; }
    try { AutomaticReframePlanning.SafePanKeys(proposed, duration, 2, narrow,
        960, 540, 540, 540, 24, 2); }
    catch (InvalidOperationException) { budgetRejected = true; }
    Expect(underfillRejected && budgetRejected, "uncertifiable plan was admitted");
});

Check("reframe certificates use integer fit geometry and output pixel margins", () =>
{
    var proposed = new[] { new MaskTrackPoint(0, 1, -1), new MaskTrackPoint(2, 1, -1) };
    foreach (var dimensions in new[] { (1080, 1920), (1002, 1334), (1920, 1080), (1080, 1080) })
    {
        var settings = new SequenceSettings { Width = dimensions.Item1, Height = dimensions.Item2 };
        var space = settings.FitWithin(FfmpegMediaService.PreviewWidth, FfmpegMediaService.PreviewHeight);
        var fit = MaskGeometry.FittedRasterSize(CanvasFit.Fill, 1918, 1082, space.Width, space.Height);
        var envelopes = AutomaticReframePlanning.RenderEnvelopes(settings, 1918, 1082);
        Expect(envelopes.Length >= 2, "preview and delivery geometries not checked");
        foreach (var output in ExportProfiles.Resolutions.Append(new ExportResolution(settings.Width, settings.Height, "sequence")))
        {
            var canvas = settings.FitWithin(output.Width, output.Height);
            var gpu = GpuDeliveryGeometry.Create(settings, output.Width, output.Height, 1918, 1082, CanvasFit.Fill);
            var raster = envelopes.Single(e => e.Width == canvas.Width && e.Height == canvas.Height);
            Expect(gpu.RasterWidth == raster.FillWidth && gpu.RasterHeight == raster.FillHeight,
                "native and reframe fit diverged");
        }
        var zoom = new[] { new ClipKeyframe(ClipKeyframeProperty.Zoom, 0, 1.17, KeyframeEasing.EaseIn),
            new ClipKeyframe(ClipKeyframeProperty.Zoom, .91, 1.003, KeyframeEasing.Hold),
            new ClipKeyframe(ClipKeyframeProperty.Zoom, 1.04, 1.17) };
        var plan = AutomaticReframePlanning.SafePanKeys(proposed, 2, 1.17, zoom,
            fit.Width, fit.Height, space.Width, space.Height, 24, 100, renderEnvelopes: envelopes);
        var x = plan.Select(p => new ClipKeyframe(ClipKeyframeProperty.PositionX, p.Time, p.X)).ToArray();
        var y = plan.Select(p => new ClipKeyframe(ClipKeyframeProperty.PositionY, p.Time, p.Y)).ToArray();
        foreach (var raster in envelopes)
        for (int i = 0; i <= 240; i++)
        {
            double time = i / 120d;
            double z = ClipKeyframeMath.EvaluateSorted(1.17, zoom, time);
            double px = ClipKeyframeMath.EvaluateSorted(0, x, time) * raster.ScaleX;
            double py = ClipKeyframeMath.EvaluateSorted(0, y, time) * raster.ScaleY;
            int w = (int)Math.Floor(raster.FillWidth * z), h = (int)Math.Floor(raster.FillHeight * z);
            // Simulate FFmpeg's truncated integer overlay and 4:2:0 alignment.
            int ox = ((int)((raster.Width - w) / 2d + px)) & ~1;
            int oy = ((int)((raster.Height - h) / 2d + py)) & ~1;
            Expect(ox <= 0 && oy <= 0 && ox + w >= raster.Width && oy + h >= raster.Height,
                "integer compositor exposes canvas");
        }
    }
});

Check("reframe rejects non-neutral rotation and corner pin and active motion transitions", () =>
{
    var clip = new TimelineClip { Duration = 4 };
    Expect(AutomaticReframePlanning.IncompatibleTransform(clip) is null, "ordinary clip rejected");
    clip.RotationDegrees = 10;
    Expect(AutomaticReframePlanning.IncompatibleTransform(clip) is not null, "static rotation admitted");
    clip.RotationDegrees = 0;
    clip.Keyframes.Add(new ClipKeyframe(ClipKeyframeProperty.Rotation, 1, 10));
    Expect(AutomaticReframePlanning.IncompatibleTransform(clip) is not null, "animated rotation admitted");
    clip.Keyframes.Clear();
    clip.Masks.Add(new ClipMask("pin", Application: MaskApplication.CornerPin));
    Expect(AutomaticReframePlanning.IncompatibleTransform(clip) is not null, "corner pin admitted");
    clip.Masks.Clear();
    clip.VideoTransition = VideoTransitionKind.SlideLeft; clip.VideoFadeIn = .5;
    Expect(AutomaticReframePlanning.IncompatibleTransform(clip) is not null, "motion transition admitted");
});

Check("rough-cut hidden selections require explicit approval and retain visible counts", () =>
{
    var a = new SmartEditRange(0, 1, "visible");
    var b = new SmartEditRange(2, 3, "hidden");
    var c = new SmartEditRange(4, 5, "unchecked");
    var choices = new[] { (a, true, true), (b, true, false), (c, false, false) };
    var counts = AssistedEditPlanning.SelectionCounts(choices);
    Expect(counts.Visible == 1 && counts.Hidden == 1, "selection counts");
    bool rejected = false;
    try { AssistedEditPlanning.ReviewedSelection(choices, false); }
    catch (InvalidOperationException) { rejected = true; }
    Expect(rejected, "hidden selections silently admitted");
    Expect(AssistedEditPlanning.ReviewedSelection(choices, true).SequenceEqual(new[] { a, b }),
        "acknowledged selection differs");
    Expect(AssistedEditPlanning.ReviewedSelection(new[] { (a, true, true), (b, false, false) }, false)
        .SequenceEqual(new[] { a }), "visible-only creation blocked");
});

Check("tracking coverage excludes gaps, double-counting and out-of-bounds spans", () =>
{
    Near(AutomaticReframePlanning.Coverage(new[] { (-1d, 2d), (1d, 3d), (6d, 8d), (9d, 12d) }, 10),
        .6, "tracked coverage");
    foreach (var rate in new[] { new SequenceFrameRate(25, 1), new SequenceFrameRate(60000, 1001) })
    {
        var window = MaskMotionTracker.Window(60, 10, false, rate, MaskTrackingSampling.EveryFrame);
        Expect(window.Count <= MaskMotionTracker.MaxAnalysisFrames && window.Rate == rate, "tracking clock");
    }
});

Check("project montage diversifies sources, obeys frame budget and preserves original sequence", () =>
{
    var pathA = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".mp4");
    var pathB = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".mp4");
    try
    {
        File.WriteAllBytes(pathA, new byte[] { 1, 2, 3 });
        File.WriteAllBytes(pathB, new byte[] { 4, 5, 6 });
        var project = new EditorProject();
        var a = new MediaAsset { FilePath = pathA, DurationSeconds = 20, HasVideo = true, HasAudio = true };
        var b = new MediaAsset { FilePath = pathB, DurationSeconds = 20, HasVideo = true };
        project.Media.Add(a); project.Media.Add(b);
        var original = project.ActiveSequence;
        var stampA = MediaSourceFileStamp.CapturePersistent(pathA);
        var stampB = MediaSourceFileStamp.CapturePersistent(pathB);
        var hits = new[]
        {
            new IntelligentMediaSearch.Hit(a, 3, "visual", "first", 2, stampA),
            new IntelligentMediaSearch.Hit(a, 3.1, "visual", "overlap", 1.95, stampA),
            new IntelligentMediaSearch.Hit(a, 10, "visual", "repeat", 1.9, stampA),
            new IntelligentMediaSearch.Hit(b, 5, "visual", "diverse", 1.7, stampB),
            new IntelligentMediaSearch.Hit(b, 19.9, "visual", "end", .5, stampB)
        };
        var fps = project.FrameRate;
        var shots = AssistedMontageService.Plan(hits, fps, 3, 10, 7);
        Expect(shots.Length == 3 && shots[0].Asset == a && shots[1].Asset == b, "source diversity");
        Expect(shots.Sum(s => s.FrameCount) <= 7 * fps + 1e-7, "frame budget");
        Expect(shots.All(s => s.FirstFrame + s.FrameCount <= 20 * fps + 1e-7), "source bounds");
        var assembled = AssistedMontageService.Assemble(project, project.SequenceSettings, shots, true, "Montage");
        Expect(project.ActiveSequence == original && original.Clips.Count == 0, "original timeline mutated");
        var video = assembled.Clips.Where(c => !c.IsAudio).ToArray();
        Expect(video.Length == 3 && video.All(c => c.SuppressEmbeddedAudio), "video audio policy");
        Near(video[1].Start, video[0].Duration, "contiguous shots");
        var linked = assembled.Clips.Single(c => c.IsAudio && c.LinkGroupId == video[0].LinkGroupId);
        Near(linked.SourceIn, video[0].SourceIn, "linked source timing");
        int count = project.Sequences.Count;
        File.AppendAllText(pathA, "changed");
        bool rejected = false;
        try { AssistedMontageService.Assemble(project, project.SequenceSettings, shots, false, "Stale"); }
        catch (InvalidOperationException) { rejected = true; }
        Expect(rejected && project.Sequences.Count == count, "stale plan published");
    }
    finally { File.Delete(pathA); File.Delete(pathB); }
});

Check("montage ranking is bounded, deterministic and combines semantic evidence", () =>
{
    Expect(IntelligentMediaSearch.MontageScore(0, .45) >= .99, "strong semantic hit undervalued");
    Expect(IntelligentMediaSearch.MontageScore(2, .45) >
        IntelligentMediaSearch.MontageScore(2, -1), "corroborating evidence ignored");
    Expect(IntelligentMediaSearch.MontageScore(0, .1) == 0, "weak similarity admitted");
    var assets = Enumerable.Range(0, 40).Select(i =>
        new MediaAsset { Id = "source-" + i, FilePath = $"source-{i}.mp4", DurationSeconds = 180, HasVideo = true }).ToArray();
    var hits = assets.SelectMany(a => Enumerable.Range(0, 12).Select(j =>
        new IntelligentMediaSearch.Hit(a, j * 10 + 1, "visual", "sample", 1 - j * .01,
            new MediaSourceFileStamp(a.FilePath, 1, 1)))).ToArray();
    var first = AssistedMontageService.Plan(hits, 30, 3, 100, 120);
    var second = AssistedMontageService.Plan(hits.Reverse(), 30, 3, 100, 120);
    Expect(first.Length == 40 && first.Select(s => s.Asset.Id).Distinct().Count() == 40, "diversity under load");
    Expect(first.SequenceEqual(second), "ranking depends on enumeration order");
    Expect(first.Sum(s => s.FrameCount) == 3600, "exact target budget");
});

Check("automatic foreground anchor favours the largest component and avoids holes", () =>
{
    var contour = new SubjectIsolationService.SubjectContour(new MaskVertex[]
    {
        new(.1,.1), new(.7,.1), new(.7,.7), new(.1,.7),
        new(.3,.3), new(.3,.5), new(.5,.5), new(.5,.3),
        new(.8,.8), new(.9,.8), new(.9,.9), new(.8,.9)
    }, new[] { 4, 4, 4 });
    var anchor = AutomaticReframePlanning.Anchor(contour);
    Expect(anchor.X > .1 && anchor.X < .7 && anchor.Y > .1 && anchor.Y < .7, "wrong foreground component");
    Expect(!(anchor.X > .3 && anchor.X < .5 && anchor.Y > .3 && anchor.Y < .5), "anchor inside hole");
    bool rejected = false;
    try { AutomaticReframePlanning.Anchor(new(Array.Empty<MaskVertex>(), Array.Empty<int>())); }
    catch (InvalidOperationException) { rejected = true; }
    Expect(rejected, "empty foreground accepted");
});

Check("assisted editing projects speaker and VAD evidence into trimmed clips", () =>
{
    var transcript = new SourceTranscript("recording", new[]
    {
        new TranscriptPassage("Welcome", 1, 3, "A", Array.Empty<TranscriptWord>()),
        new TranscriptPassage("Second speaker", 4, 6, "B", Array.Empty<TranscriptWord>()),
        new TranscriptPassage("Mixed", 7, 9, "A", new[]
        {
            new TranscriptWord("Mixed", 7, 8, false, "B"),
            new TranscriptWord("guess", 8, 9, true, "B")
        })
    }, new[] { new TranscriptSpeechRegion(2, 2.5), new TranscriptSpeechRegion(5, 6) },
        AnalyzedThroughSeconds: 10);
    var passages = AssistedEditPlanning.Passages(transcript, 2, 6, "Welcome", "A");
    Expect(passages.Length == 1, "speaker/query not applied");
    Near(passages[0].Start, 0, "trimmed passage start");
    Near(passages[0].End, 1, "trimmed passage end");
    var speaker = AssistedEditPlanning.Passages(transcript, 2, 7, "", "B");
    Expect(speaker.Length == 2, "mixed speaker or estimated word handling");
    Near(speaker[1].End, 6, "estimated word included");
    var alternating = new SourceTranscript("recording", new[]
    {
        new TranscriptPassage("mixed", 0, 1, "A", new[]
        {
            new TranscriptWord("one", .01, .19, false, "A"),
            new TranscriptWord("two", .19, .24, false, "B"),
            new TranscriptWord("three", .24, .49, false, "A")
        }),
        new TranscriptPassage("overlap", .35, .40, "B", Array.Empty<TranscriptWord>())
    });
    var isolated = AssistedEditPlanning.Passages(alternating, 0, 1, "", "A");
    foreach (var fps in new[] { 25d, 30000d / 1001, 60d })
    {
        var safeFrames = AssistedEditPlanning.SpeakerFrames(isolated, 1, fps);
        Expect(safeFrames.Length > 0, "speaker selection empty");
        foreach (var frame in safeFrames)
            Expect((frame.End / fps <= .19 + 1e-8 || frame.First / fps >= .24 - 1e-8) &&
                (frame.End / fps <= .35 + 1e-8 || frame.First / fps >= .40 - 1e-8),
                "speaker isolation admitted conflicting audio");
    }
    var speech = SmartEditingService.Merge(AssistedEditPlanning.Speech(transcript, 2, 6), 6, 25);
    Expect(speech.Count == 3, "VAD must preserve transcript evidence");
    bool rejected = false;
    try { AssistedEditPlanning.Speech(transcript with { AnalyzedThroughSeconds = 5 }, 2, 6); }
    catch (InvalidOperationException) { rejected = true; }
    Expect(rejected, "incomplete speech analysis accepted");
});

Check("assisted footage ranks non-overlapping source-local samples", () =>
{
    var asset = new MediaAsset();
    var hits = new[]
    {
        new IntelligentMediaSearch.Hit(asset, 1, "visual", "out of clip", 10),
        new IntelligentMediaSearch.Hit(asset, 5, "visual", "best", 2),
        new IntelligentMediaSearch.Hit(asset, 5.1, "visual", "duplicate", 1),
        new IntelligentMediaSearch.Hit(asset, 8, "visual", "another", .5),
        new IntelligentMediaSearch.Hit(asset, 9, "audio", "wrong kind", 5)
    };
    var ranges = AssistedEditPlanning.Footage(hits, 4, 6, 2, 10);
    Expect(ranges.Length == 2 && ranges[0].Label.Contains("best"), "rank or overlap incorrect");
    Near(ranges[0].Start, 0, "first source-local start");
    Near(ranges[1].Start, 3, "second source-local start");
    Expect(AssistedEditPlanning.Footage(hits, 4, 6, 2, 1).Length == 1, "limit ignored");
});

Check("persistent derived cache reuse, corruption, source identity and shared disk budget", () =>
    CrypticVideo.Tests.PersistentCacheChecks.RunAsync().GetAwaiter().GetResult());

Check("latest operation ownership rejects replaced and cancelled results", () =>
{
    var owner = new LatestOperation();
    var first = owner.Start();
    var next = owner.Start();
    var foreign = new LatestOperation();
    foreign.Complete(next);
    Expect(owner.IsCurrent(next) && !foreign.IsCurrent(next), "foreign owner retired a live lease");
    var published = 0;
    Expect(first.Token.IsCancellationRequested && !owner.IsCurrent(first),
        "replacement did not withdraw ownership");
    Expect(!owner.TryPublish(first, () => published++), "superseded operation published");
    owner.Complete(first);
    Expect(owner.IsActive && owner.TryPublish(next, () => published++),
        "old completion cleared replacement");
    owner.Cancel();
    Expect(next.Token.IsCancellationRequested && !owner.TryPublish(next, () => published++),
        "cancelled operation published");
    owner.Complete(next);
    owner.Complete(next);
    Expect(!owner.IsActive && published == 1, "operation retirement was inconsistent");
});

Check("cache planner cannot commit a superseded snapshot", () =>
{
    var folder = Path.Combine(Path.GetTempPath(), "cv-ownership-" + Guid.NewGuid().ToString("N"));
    using var cache = new BackgroundPreviewCache(folder: folder);
    cache.SetForegroundDemand(true, false);
    var owner = new LatestOperation();
    var lease = owner.Start();
    var scene = new RenderSequence(Array.Empty<RenderClip>(), 10, SequenceSettings.Default);
    var attempted = false;
    cache.Schedule(scene, 0, lease.Token, publishPlan: commit =>
    {
        attempted = true;
        // Supersede at the last possible point, after hashing and before
        // acquiring the cache gate. No stale descriptors may be published.
        owner.Cancel();
        return owner.TryPublish(lease, commit);
    });
    owner.Complete(lease);
    Expect(attempted && cache.Ranges.Count == 0, "superseded planner committed a tile");
    var next = owner.Start();
    cache.Schedule(scene, 0, next.Token, publishPlan: commit =>
    {
        // Independent live pressure must survive a stale low-pressure hint.
        cache.SetManualMemoryPressure(true);
        return owner.TryPublish(next, commit);
    });
    owner.Complete(next);
    Expect(cache.Ranges.Count > 0, "current planner did not publish");
    Expect(cache.ManualMemoryPressure, "planner overwrote newer live pressure");
});

Check("concurrent audio retirement joins producer even after callback failure", () =>
{
    var admission = new AudioGraphAdmission(12);
    var reservation = admission.AcquirePrimaryAsync(2, CancellationToken.None).GetAwaiter().GetResult();
    var cancel = new CancellationTokenSource();
    using var registration = cancel.Token.Register(() => throw new InvalidOperationException("test callback"));
    var worker = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var pcm = new NAudio.Wave.BufferedWaveProvider(new NAudio.Wave.WaveFormat(48000, 16, 2))
        { ReadFully = false };
    var output = new RealtimeAudioOutputProvider(new[] { pcm }, null, 0, 1);
    var lease = new AudioGraphLease(output, new[] { pcm }, null, null, cancel,
        worker.Task, true, reservation);
    var first = lease.RetireAsync();
    var second = lease.RetireAsync();
    try
    {
        Expect(ReferenceEquals(first, second) && !second.IsCompleted &&
            admission.Snapshot.Graphs == 1, "retirement returned or released admission before producer exit");
    }
    finally { worker.TrySetResult(true); }
    first.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
    Expect(admission.Snapshot.Graphs == 0, "retirement leaked admission");
});

Check("PNG sequence publication rejects gaps, wrong names and empty frames", () =>
{
    var folder = Path.Combine(Path.GetTempPath(), "cv-png-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    try
    {
        void Write(int i, byte[] bytes) => File.WriteAllBytes(Path.Combine(folder, $"frame_{i:D6}.png"), bytes);
        bool Rejected()
        {
            try { ProfessionalRenderService.ValidatePngSequence(folder, 3, CancellationToken.None); return false; }
            catch (IOException) { return true; }
        }
        Write(1, new byte[] { 1 }); Write(3, new byte[] { 1 });
        Expect(Rejected(), "gap accepted");
        Write(2, Array.Empty<byte>());
        Expect(Rejected(), "empty frame accepted");
        Write(2, new byte[] { 1 });
        ProfessionalRenderService.ValidatePngSequence(folder, 3, CancellationToken.None);
        Write(4, new byte[] { 1 });
        Expect(Rejected(), "extra frame accepted");
    }
    finally { Directory.Delete(folder, true); }
});

Check("audio handoff disposal joins and cancellation failure is contained", () =>
{
    var source = new CancellationTokenSource();
    using var registration = source.Token.Register(() => throw new InvalidOperationException("test"));
    FfmpegTimelinePreviewPlayer.CancelPlaybackSafely(source, "test cancellation");
    Expect(source.IsCancellationRequested, "failed callback prevented cancellation");
    source.Dispose();
    var worker = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var pcm = new NAudio.Wave.BufferedWaveProvider(new NAudio.Wave.WaveFormat(48000, 16, 2));
    var output = new RealtimeAudioOutputProvider(new[] { pcm }, null, 0, 1);
    var graph = new AudioGraphLease(output, new[] { pcm }, null, null,
        new CancellationTokenSource(), worker.Task, true);
    var handoff = new AudioGraphHandoff(graph, 0, 1, 30, CancellationToken.None, _ => { });
    var a = handoff.DisposeAsync().AsTask();
    var b = handoff.DisposeAsync().AsTask();
    try { Expect(ReferenceEquals(a, b) && !b.IsCompleted, "disposal did not join"); }
    finally { worker.TrySetResult(true); }
    a.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
});

Check("shared rational duration bound preserves frame-aligned and partial durations", () =>
{
    foreach (var rate in SequenceFrameRate.Standard)
    {
        foreach (var frame in new long[] { 1, 30, 1000, 432000 })
        {
            var seconds = SequenceTimecode.SecondsAt(frame, rate);
            Expect(SequenceTimecode.LastExclusive(seconds, rate) == frame,
                "aligned duration gained or lost a frame");
            Expect(SequenceTimecode.LastExclusive(seconds + .25 / rate.Value, rate) == frame + 1,
                "partial frame was lost");
            Expect(GpuFirstFrameSchedule.LastExclusive(seconds, rate) == frame,
                "GPU frame count diverged");
            var partial = seconds + .001 / rate.Value;
            Expect(SequenceTimecode.VideoFrameCount(partial, rate) == frame + 1 &&
                SequenceTimecode.LastExclusive(SequenceTimecode.VideoDuration(partial, rate), rate) == frame + 1,
                "software and GPU frame bounds diverged on partial duration");
        }
        Expect(SequenceTimecode.LastExclusive(0, rate) == 0 &&
            SequenceTimecode.LastExclusive(double.NaN, rate) == 0,
            "empty or invalid duration emitted frames");
    }
});

Check("video-only production graph has enough frames for partial final frame", () =>
{
    foreach (var rate in SequenceFrameRate.Standard)
    {
        var seconds = SequenceTimecode.SecondsAt(30, rate) + .01 / rate.Value;
        var seq = new RenderSequence(Array.Empty<RenderClip>(), seconds,
            SequenceSettings.Default with { FrameRate = rate });
        var duration = SequenceTimecode.VideoDuration(seconds, rate)
            .ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
        var graph = TimelinePreviewGraph.VideoFilter(seq);
        Expect(graph.Contains($":r={rate.Ffmpeg}:d={duration},", StringComparison.Ordinal),
            "production preview graph did not align canvas duration");
        var region = ManualPrerenderRange.Create(0, seconds, seconds, rate, 0, 960);
        Expect(region.EndFrame == 31, "manual cache end diverged from video graph");
    }
});

Check("project history coordinator trims across source and sequence domains", () =>
{
    var project = new EditorProject();
    var before = TimelineState.Capture(project, Array.Empty<string>());
    project.Markers.Add(new TimelineMarker("consolidated", 1, "marker"));
    var after = TimelineState.Capture(project, Array.Empty<string>());
    var timeline = new TimelineEditHistory();
    Expect(timeline.Record(before, after), "timeline edit not recorded");
    var asset = new MediaAsset { FilePath = "consolidated.mov", HasVideo = true, DurationSeconds = 5 };
    var source = new SourceEditHistory();
    var entry = new SourceEdit(asset, asset, new SourceMediaSettings(), new SourceMediaSettings(),
        "source", Array.Empty<SourceCleanupChange>());
    source.Record(entry);
    IProjectHistory[] histories = { source, timeline };
    var choices = new (string? Id, IProjectHistory History)[] { (null, source), ("seq", timeline) };
    Expect(ReferenceEquals(ProjectHistoryCoordinator.Next(choices, false).History, source),
        "cross-domain undo selection did not choose newest edit");
    ProjectHistoryCoordinator.Trim(histories, source.EstimatedBytes);
    Expect(timeline.Order(false) == 0 && source.Order(false) > 0,
        "budget did not evict oldest global edit");
    source.Complete(false, entry);
    ProjectHistoryCoordinator.ClearRedo(histories);
    Expect(source.Order(true) == 0, "shared redo invalidation failed");
});

Check("intelligent media search ranking, source stamps and dialogue query", () =>
{
    using var recording = new TranscriptTestRecording();
    var project = new EditorProject();
    var asset = new MediaAsset { FilePath = recording.Path, HasAudio = true, HasVideo = true,
        DurationSeconds = 10, SourceGeneration = "test" };
    project.Media.Add(asset);
    asset.SourceSettings = asset.SourceSettings with { Transcript = TranscriptEditingService.Import(asset,
        new[] { new CaptionCue(1, 2, "Hello world"), new CaptionCue(3, 4, "Another sentence") }) };
    Expect(IntelligentMediaSearch.TextScore("dog on a beach", "dog on a beach") >
        IntelligentMediaSearch.TextScore("dog", "dog on a beach"), "exact phrase did not rank first");
    Expect(IntelligentMediaSearch.TextScore("cat", "dog") == 0, "unrelated label matched");
    Near(IntelligentMediaSearch.Similarity(new float[] { 1, 0 }, new float[] { 1, 0 }), 1, "semantic similarity");
    Expect(IntelligentMediaSearch.Similarity(new float[] { 1 }, new float[] { 1, 0 }) == -1,
        "incompatible vectors compared");
    Expect(MediaLibraryService.Filter(project, project.Media, "dialogue:\"hello world\"").Count == 1,
        "quoted dialogue query failed");
    var stamp = MediaSourceFileStamp.Capture(asset.FilePath);
    var index = MediaSearchIndexStore.Create(asset, stamp, "visual", "visual",
        new[] { new IntelligentMediaSearch.Observation(1, "visual", "dog", new float[] { 1, 0 }) });
    Expect(MediaSearchIndexStore.ComponentValid(index, asset, "visual", stamp), "valid index rejected");
    Expect(!MediaSearchIndexStore.ComponentValid(index with { Header = index.Header with { Items = new[] {
        new IntelligentMediaSearch.Observation(11, "visual", "dog") } } }, asset, "visual", stamp), "out-of-range timestamp accepted");
    Expect(!MediaSearchIndexStore.ComponentValid(index with { Payload = new MediaSearchIndexStore.Payload(new float[]?[] {
        new[] { float.NaN } }) }, asset, "visual", stamp), "invalid vector accepted");
    var results = IntelligentMediaSearch.SearchAsync(project.Media.ToArray(), "hello world", "dialogue", null,
        CancellationToken.None).GetAwaiter().GetResult();
    Expect(results.Length == 1 && results[0].Time == 1, "source dialogue result or timestamp missing");
    var tagData = new Dictionary<string, IntelligentMediaSearch.TagSummary> {
        [asset.Id] = new(stamp, asset.SourceGeneration, new[] {
            new IntelligentMediaSearch.Observation(1, "visual", "dog on beach"),
            new IntelligentMediaSearch.Observation(2, "audio", "applause"),
            new IntelligentMediaSearch.Observation(3, "scene", "Scene change") }) };
    Expect(MediaLibraryService.Filter(project, project.Media, "visual:dog audio:applause scene:*",
        generatedTags: tagData).Count == 1, "generated smart collection failed");
    Expect(MediaLibraryService.Filter(project, project.Media, "visual:cat", generatedTags: tagData).Count == 0,
        "unrelated generated tag matched");
    Expect(MediaSearchPreferences.Valid(new MediaSearchSettings()), "default search preferences invalid");
    Expect(!MediaSearchPreferences.Valid(new MediaSearchSettings(Python: "relative.exe")), "relative executable allowed");
    File.AppendAllText(recording.Path, "changed");
    Expect(!IntelligentMediaSearch.HitCurrent(results[0]), "stale hit accepted");
    Expect(MediaLibraryService.Filter(project, project.Media, "visual:dog", generatedTags: tagData).Count == 0,
        "stale generated tag matched");
    Expect(!MediaSearchIndexStore.ComponentValid(index, asset, "visual", MediaSourceFileStamp.Capture(asset.FilePath)), "stale index accepted");
    Expect(MediaLibraryService.Filter(project, project.Media, "dialogue:\"hello world\"").Count == 0, "stale dialogue matched");
});

Check("media search component persistence, cancellation and independent publication", () =>
{
    using var recording = new TranscriptTestRecording();
    var asset = new MediaAsset { FilePath = recording.Path, HasAudio = true, HasVideo = true,
        DurationSeconds = 10, SourceGeneration = "components" };
    var directory = Path.Combine(Path.GetTempPath(), "media-search-test-" + Guid.NewGuid().ToString("N"));
    var token = CancellationToken.None;
    try
    {
        var stamp = MediaSourceFileStamp.Capture(asset.FilePath);
        var store = new MediaSearchIndexStore(directory);
        var visual = MediaSearchIndexStore.Create(asset, stamp, "visual", "clip-model",
            new[] { new IntelligentMediaSearch.Observation(1, "visual", "beach", new float[] { 1, 0 }) });
        var audio = MediaSearchIndexStore.Create(asset, stamp, "audio", "ast-model",
            new[] { new IntelligentMediaSearch.Observation(2, "audio", "applause") });
        var scenes = MediaSearchIndexStore.Create(asset, stamp, "scene", "scene-v1",
            new[] { new IntelligentMediaSearch.Observation(3, "scene", "cut") });
        store.PublishAsync(asset, visual, token).GetAwaiter().GetResult();
        store.PublishAsync(asset, audio, token).GetAwaiter().GetResult();
        store.PublishAsync(asset, scenes, token).GetAwaiter().GetResult();
        var bad = audio with { Header = audio.Header with { Items = new[] {
            new IntelligentMediaSearch.Observation(30, "audio", "invalid") } } };
        try { store.PublishAsync(asset, bad, token).GetAwaiter().GetResult(); throw new Exception("bad component accepted"); }
        catch (InvalidDataException) { }
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        try { store.PublishAsync(asset, scenes, cts.Token).GetAwaiter().GetResult(); throw new Exception("cancelled write accepted"); }
        catch (OperationCanceledException) { }
        var refreshed = MediaSearchIndexStore.Create(asset, stamp, "scene", "scene-v2", Array.Empty<IntelligentMediaSearch.Observation>());
        store.PublishAsync(asset, refreshed, token).GetAwaiter().GetResult();
        var reopened = new MediaSearchIndexStore(directory);
        Expect(reopened.ReadHeaderAsync(asset, "visual", stamp, token).GetAwaiter().GetResult()?.Items[0].Vector is null,
            "lightweight header contains vector");
        var v = reopened.ReadAsync(asset, "visual", stamp, token).GetAwaiter().GetResult();
        Expect(v?.Payload.Vectors?[0]?[0] == 1, "scene reanalysis lost visual data");
        Expect(reopened.ReadHeaderAsync(asset, "audio", stamp, token).GetAwaiter().GetResult()?.Publication == audio.Header.Publication,
            "failed audio reanalysis replaced valid data");
        Expect(reopened.ReadHeaderAsync(asset, "scene", stamp, token).GetAwaiter().GetResult()?.Model == "scene-v2",
            "scene update not published");
        var transcript = TranscriptEditingService.Import(asset, new[] { new CaptionCue(1, 2, "generated dialogue") });
        var speech = MediaSearchIndexStore.Create(asset, stamp, "dialogue", "whisper-model",
            Array.Empty<IntelligentMediaSearch.Observation>(), transcript);
        store.PublishAsync(asset, speech, token).GetAwaiter().GetResult();
        var derived = reopened.ReadAsync(asset, "dialogue", stamp, token).GetAwaiter().GetResult()?.Payload.Transcript;
        Expect(derived?.Passages[0].Text == "generated dialogue" && asset.SourceSettings.Transcript is null,
            "automatic speech mutated project annotation");
        var summary = new Dictionary<string, IntelligentMediaSearch.TagSummary> {
            [asset.Id] = new(stamp, asset.SourceGeneration, Array.Empty<IntelligentMediaSearch.Observation>(), derived) };
        Expect(IntelligentMediaSearch.DialogueMatches(asset, "generated dialogue", summary), "derived dialogue not searchable");
        asset.SourceSettings = asset.SourceSettings with { Transcript = TranscriptEditingService.Import(asset,
            new[] { new CaptionCue(1, 2, "corrected") }) };
        Expect(!IntelligentMediaSearch.DialogueMatches(asset, "generated dialogue", summary), "derived speech overrode authored transcript");

        // A small, isolated quota forces eviction without touching real user indexes.
        var quotaPath = Path.Combine(directory, "quota");
        var quota = new MediaSearchIndexStore(quotaPath, 2000);
        for (int i = 0; i < 8; i++)
        {
            var generation = new MediaAsset { FilePath = recording.Path, HasVideo = true,
                DurationSeconds = 10, SourceGeneration = "generation-" + i };
            var part = MediaSearchIndexStore.Create(generation, stamp, "scene", "scene",
                new[] { new IntelligentMediaSearch.Observation(1, "scene", new string('x', 400)) });
            quota.PublishAsync(generation, part, token).GetAwaiter().GetResult();
            Expect(new DirectoryInfo(quotaPath).EnumerateFiles("*.jsonl").Sum(f => f.Length) <= 2000, "cache quota exceeded");
        }
        File.AppendAllText(recording.Path, "changed");
        var changed = MediaSourceFileStamp.Capture(asset.FilePath);
        Expect(reopened.ReadHeaderAsync(asset, "visual", changed, token).GetAwaiter().GetResult() is null, "stale resident cache accepted");
    }
    finally { Directory.Delete(directory, true); }
});

Check("source transcript mapping, precise words, persistence and transactional cuts", () =>
{
    var project = new EditorProject();
    using var recording = new TranscriptTestRecording();
    var media = new MediaAsset { HasAudio = true, HasVideo = true, DurationSeconds = 12,
        FilePath = recording.Path, SourceGeneration = "source" };
    project.Media.Add(media);
    var transcript = TranscriptEditingService.Import(media, new CaptionCue[] {
        new(2, 3, "[Alice] Um"), new(4, 5, "two words"), new(7, 8, "End.") });
    var approximate = TranscriptEditingService.Import(media, new[] { new CaptionCue(2, 3, "Um") }, trustSingleWordCues: false);
    Expect(approximate.Passages[0].Words[0].Estimated, "Whisper cue treated as measured alignment");
    media.SourceSettings = media.SourceSettings with { Transcript = transcript };
    var clip = new TimelineClip { MediaId = media.Id, IsAudio = true, TrackIndex = project.FirstAudioTrack,
        Start = 10, SourceIn = 1, Duration = 9 };
    project.Clips.Add(clip);
    var rows = TranscriptEditingService.Rows(project, true);
    Expect(rows.Length == 4 && rows[0].Speaker == "Alice" && TranscriptEditingService.Filler(rows[0]), "word/speaker import");
    Near(rows[0].Start, 11, "mapped source timestamp");
    Expect(rows[1].Estimated && rows[2].Estimated, "invented precise timestamps");
    Expect(!TranscriptEditingService.Ripple(project, new[] { rows[1] }), "estimated word accepted");
    var json = JsonSerializer.Serialize(media.SourceSettings);
    var loaded = JsonSerializer.Deserialize<SourceMediaSettings>(json)!;
    Expect(loaded.Transcript?.Passages[0].Speaker == "Alice" &&
        SourceMediaSettings.IsValid(loaded, 12, true, true, ""), "serialized transcript invalid");
    var imported = TranscriptEditingService.ImportJson(media,
        """{"segments":[{"start":1,"end":2,"text":"hello world","speaker":"SPEAKER_00","words":[{"word":"hello","start":1,"end":1.4},{"word":"world","start":1.5,"end":2}]}]}""");
    Near(imported.Passages[0].Words[1].Start, 1.5, "precise JSON word timestamp");
    Expect(!imported.Passages[0].Words[1].Estimated, "precise import flagged estimated");
    var selected = Array.Empty<string>();
    var before = TimelineState.Capture(project, selected);
    Expect(TimelineEditTransaction.TryApply(project, before, () => selected,
        () => TranscriptEditingService.Ripple(project, new[] { rows[0], rows[^1] }),
        out _, out _, out _), "ripple failed");
    Near(project.ActiveSequence.DurationSeconds, 17, "two disjoint ripple ranges");
    Expect(ReferenceEquals(media.SourceSettings.Transcript, transcript), "source transcript mutated");
    before.Restore(project);
    Near(project.ActiveSequence.DurationSeconds, 19, "undo restore");
    var restoredRows = TranscriptEditingService.Rows(project, true);
    Expect(TimelineEditTransaction.TryApply(project, before, () => selected,
        () => TranscriptEditingService.Ripple(project, new[] { restoredRows[0] }, closeGap: false),
        out _, out _, out _), "lift failed");
    Near(project.ActiveSequence.DurationSeconds, 19, "lift moved downstream footage");
    before.Restore(project);
    project.LockedTracks[project.FirstAudioTrack] = true;
    Expect(!TranscriptEditingService.Ripple(project, new[] { TranscriptEditingService.Rows(project, true)[0] }),
        "locked track ripple accepted");
    var gaps = TranscriptEditingService.SilenceGaps(new[] { new SmartEditRange(1, 2, "speech") }, 3, .2);
    Expect(gaps.Count == 2 && gaps[0].Start == 0 && gaps[1].End == 3, "silence complement");
});

Check("nested and speed transcript projection, speaker turns and neural speech gaps", () =>
{
    var project = new EditorProject();
    using var recording = new TranscriptTestRecording();
    var media = new MediaAsset { HasAudio = true, DurationSeconds = 30,
        FilePath = recording.Path, SourceGeneration = "recording" };
    project.Media.Add(media);
    var transcript = TranscriptEditingService.ImportJson(media,
        """{"segments":[{"start":4,"end":8,"text":"one two","speaker":"A","words":[{"word":"one","start":4,"end":5,"speaker":"A"},{"word":"two","start":6,"end":8,"speaker":"B"}]}],"speech_regions":[{"start":4,"end":5},{"start":6,"end":8}],"analyzed_through_seconds":30}""");
    media.SourceSettings = media.SourceSettings with { Transcript = transcript };
    var child = project.CreateSequence("Child");
    child.Clips.Add(new TimelineClip { MediaId = media.Id, IsAudio = true, TrackIndex = child.VideoTrackCount,
        Start = 2, SourceIn = 2, Duration = 6,
        TimeRemap = new ClipTimeRemap(Enabled: true, Points: new[] { new SpeedRampPoint(0, 2) }) });
    var parent = project.ActiveSequence;
    var nest = new TimelineClip { SourceSequenceId = child.Id, IsAudio = true, TrackIndex = parent.VideoTrackCount,
        Start = 10, SourceIn = 2, Duration = 5 };
    parent.Clips.Add(nest);
    var rows = TranscriptEditingService.Rows(project, true);
    Expect(rows.Length == 2 && rows[1].Speaker == "B", "nested speaker projection");
    Near(rows[0].Start, 11, "nested constant speed start");
    Near(rows[1].End, 13, "nested constant speed end");
    Expect(rows.All(r => r.ClipId == nest.Id && TranscriptEditingService.Current(project, r)), "nested row ownership");
    var gaps = TranscriptProjection.NonSpeech(project, .1, 0);
    Expect(gaps.Length == 2, "union protects ASR passage even between VAD regions");
    Near(gaps[0].Start, 10, "leading speech gap");
    Near(gaps[0].End, 11, "leading gap end");
    Near(gaps[1].Start, 13, "trailing gap start");
    nest.Start = 12;
    Expect(!TranscriptEditingService.Current(project, rows[0]), "stale nested selection");
    nest.Start = 10;
    var selected = Array.Empty<string>();
    var before = TimelineState.Capture(project, selected);
    Expect(TimelineEditTransaction.TryApply(project, before, () => selected,
        () => TranscriptEditingService.Ripple(project, new[] { rows[0] }),
        out _, out _, out _), "parent transcript ripple failed");
    Expect(child.Clips.Count == 1 && child.Clips[0].Duration == 6, "nested source was edited");
    before.Restore(project);
    var old = media.SourceSettings;
    media.SourceSettings = old with { Transcript = transcript with { SpeechRegions = null } };
    var refused = false;
    try { TranscriptProjection.NonSpeech(project, .1, 0); }
    catch (InvalidOperationException) { refused = true; }
    Expect(refused, "unknown speech coverage treated as silence");
    media.SourceSettings = old with { Transcript = transcript with { AnalyzedThroughSeconds = 8 } };
    refused = false;
    try { TranscriptProjection.NonSpeech(project, .1, 0); }
    catch (InvalidOperationException) { refused = true; }
    Expect(refused, "partial decoded audio treated as full coverage");
    media.SourceSettings = old;
    child.Clips[0].TimeRemap = new ClipTimeRemap(Enabled: true, Reverse: true);
    Expect(TranscriptEditingService.Rows(project, true).Length == 0, "muted reverse speech projected");
    var fixedTranscript = TranscriptEditingService.RefineWord(media, transcript, 0, 1, 6.1, 7.9, "Edited");
    Expect(fixedTranscript.Passages[0].Words[1].Speaker == "Edited", "word speaker correction missing");
    Near(fixedTranscript.Passages[0].Words[1].Start, 6.1, "word refinement");
    Expect(SourceTranscript.Valid(fixedTranscript, media.DurationSeconds, true), "refined transcript invalid");
    var silent = TranscriptEditingService.ImportJson(media, """{"segments":[],"speech_regions":[]}""");
    Expect(silent.SpeechRegions is { Count: 0 }, "valid silent analysis rejected");
});

Check("unaligned tokens, multicam master audio and mixed speech protection", () =>
{
    var project = new EditorProject();
    using var recording = new TranscriptTestRecording();
    using var camera = new TranscriptTestRecording();
    var master = new MediaAsset { HasAudio = true, HasVideo = true, DurationSeconds = 20, FilePath = recording.Path };
    var other = new MediaAsset { HasAudio = true, HasVideo = true, DurationSeconds = 20, FilePath = camera.Path };
    project.Media.Add(master); project.Media.Add(other);
    var masterTranscript = TranscriptEditingService.ImportJson(master,
        """{"segments":[{"start":4,"end":6,"text":"one x two","words":[{"word":"one","start":4,"end":5},{"word":"x"},{"word":"two","start":5,"end":6}]}],"speech_regions":[{"start":4,"end":6}],"analyzed_through_seconds":20}""");
    master.SourceSettings = master.SourceSettings with { Transcript = masterTranscript };
    other.SourceSettings = other.SourceSettings with { Transcript = TranscriptEditingService.ImportJson(other,
        """{"segments":[{"start":3,"end":4,"text":"camera","words":[{"word":"camera","start":3,"end":4}]}],"speech_regions":[{"start":3,"end":4}],"analyzed_through_seconds":20}""") };
    var video = new TimelineClip { MediaId = other.Id, TrackIndex = 0, Start = 10, SourceIn = 2,
        Duration = 8, MulticamGroupId = "group", MulticamAngleId = "camera" };
    var audio = new TimelineClip { MediaId = master.Id, IsAudio = true, TrackIndex = project.FirstAudioTrack,
        Start = 10, SourceIn = 3, Duration = 8 };
    project.Clips.Add(video); project.Clips.Add(audio);
    var rows = TranscriptEditingService.Rows(project, true);
    Expect(rows.Length == 3 && rows.All(r => r.ClipId == audio.Id), "multicam duplicated camera audio");
    Expect(rows[1].Estimated && rows[1].Text == "x" && TranscriptEditingService.Current(project, rows[1]), "unaligned token lost");
    Expect(!TranscriptEditingService.Ripple(project, new[] { rows[1] }), "unaligned token accepted for cut");
    Near(rows[0].Start, 11, "multicam master offset");
    // Independent overlapping dialogue protects a gap in master audio.
    project.Clips.Add(new TimelineClip { MediaId = other.Id, IsAudio = true, TrackIndex = project.FirstAudioTrack,
        Start = 14, SourceIn = 3, Duration = 2 });
    var gaps = TranscriptProjection.NonSpeech(project, .1, 0);
    Expect(gaps.All(g => !(g.Start < 15 && g.End > 14)), "gap crosses second speaker");
    project.AudioTracks[project.FirstAudioTrack] = project.AudioTracks[project.FirstAudioTrack] with { Mute = true };
    Expect(TranscriptEditingService.Rows(project, true).Length == 0, "muted master projected");
    Expect(TranscriptProjection.NonSpeech(project, .1, 0).Length == 0, "muted audio produced gap suggestions");
    project.AudioTracks[project.FirstAudioTrack] = project.AudioTracks[project.FirstAudioTrack] with { Mute = false };
    File.AppendAllText(recording.Path, "changed recording");
    Expect(!TranscriptEditingService.Current(project, rows[0]), "modified recording accepted for cut");
    var refused = false;
    try { TranscriptProjection.NonSpeech(project, .1, 0); }
    catch (InvalidOperationException) { refused = true; }
    Expect(refused, "stale source used for speech gaps");
    var proposed = new MediaAsset { Id = master.Id, HasAudio = true, HasVideo = true, DurationSeconds = 20,
        FilePath = camera.Path, SourceGeneration = "different", SourceSettings = master.SourceSettings };
    Expect(MediaSourceTransaction.Problem(project, master, proposed) is not null, "stale transcript retained through source switch");
});

Check("transcript range edits preserve compositing ties and roll back a partially applied batch", () =>
{
    var project = new EditorProject();
    var top = new TimelineClip { Name = "Later foreground", Start = 2, Duration = 8, TrackIndex = 0 };
    var bottom = new TimelineClip { Name = "Earlier background", Start = 0, Duration = 10, TrackIndex = 0 };
    // Deliberately reverse collection order relative to the renderer's start-time order.
    project.Clips.Add(top); project.Clips.Add(bottom);
    var selection = Array.Empty<string>();
    var before = TimelineState.Capture(project, selection);
    Expect(TimelineEditTransaction.TryApply(project, before, () => selection,
        () => TranscriptEditingService.RippleRanges(project, new[] { (Start: 4d, End: 5d) }),
        out _, out _, out _), "overlap ripple rejected");
    var tails = project.Clips.Where(c => c.Start == 4).ToArray();
    Expect(tails.Length == 2 && tails[0].Name == bottom.Name && tails[1].Name == top.Name,
        "compositing precedence reversed after cut");
    before.Restore(project);
    project.Clips.Add(new TimelineClip { Name = "Locked clip", Start = 0, Duration = 2, TrackIndex = 1 });
    project.LockedTracks[1] = true;
    before = TimelineState.Capture(project, selection);
    var changed = TimelineEditTransaction.TryApply(project, before, () => selection,
        () => TranscriptEditingService.RippleRanges(project, new[] { (Start: .5, End: 1d), (Start: 6d, End: 7d) }),
        out _, out _, out var restored);
    Expect(!changed && restored && before.SameClips(TimelineState.Capture(project, selection)),
        "rejected earlier interval did not restore successful later interval");
});

Check("advanced mask curves, animated feather and ordered coverage", () =>
{
    var mask = ClipMask.CreatePolygon("curve");
    mask = mask.EditVertexAt(0,0,v => v with { OutY=-.2, EdgeFeather=.04 });
    mask = mask.EditVertexAt(2,0,v => v with { OutY=-.1, EdgeFeather=.08 });
    Expect(ClipMask.IsValid(mask,2), "advanced contour must be valid");
    Expect(Math.Abs(mask.UntrackedVerticesAt(1)[0].OutY+.15)<1e-8, "tangent interpolation");
    Expect(Math.Abs(mask.UntrackedVerticesAt(1)[0].EdgeFeather!.Value-.06)<1e-8, "feather interpolation");
    Expect(mask.OutlineVertexCount > mask.PolygonVertices!.Count &&
        mask.OutlineVertexCount<=ClipMask.MaxOutlineVertices,"bounded adaptive tessellation");
    Expect(mask.TessellationPlan(4096)[0]>mask.TessellationPlan(256)[0],
        "higher resolution did not refine curve");
    var points=mask.UntrackedVerticesAt(0);
    Near(mask.FeatherAtEdge(points,0,1),mask.FeatherAtEdge(points,1,0),"shared feather endpoint");
    Near(mask.FeatherAtEdge(points,0,.5),.04,"edge midpoint feather");
    var legacy=mask with { FeatherMode=MaskFeatherMode.LegacyBox };
    Expect(ClipMaskFilterBuilder.Video(new[]{legacy}).Contains("boxblur"),"legacy blur missing");
    Expect(ClipMaskFilterBuilder.CoverageVideo(new[]{legacy with { Application=MaskApplication.Effects }},0).Contains("boxblur"),"legacy effects feather missing");
    var split = mask.InsertPolygonVertex(0);
    Expect(ClipMask.IsValid(split,2) && split.PolygonVertices!.Count==mask.PolygonVertices.Count+1,
        "curve subdivision preserves topology");
    var crop = mask.Crop(.5,1.5);
    Expect(Math.Abs(crop.UntrackedVerticesAt(0)[0].OutY+.175)<1e-8, "crop preserves animated handles");
    Expect(!ClipMask.IsValid(mask with { CombineMode=(MaskCombineMode)100 },2), "invalid combination");
    var filter = ClipMaskFilterBuilder.Video(new[] { mask, new ClipMask("cut", CombineMode:MaskCombineMode.Subtract) });
    Expect(filter.Contains("min(") && !filter.Contains("boxblur"), "per-mask coverage before composition");
});

Check("similarity mask tracking fits rotation, scale and translation", () =>
{
    var anchors = new[] { (X:.2,Y:.2), (X:.7,Y:.2), (X:.3,Y:.8) };
    const double a=1.1,b=.3,tx=.05,ty=-.02;
    var matches=anchors.Select(p=>(p.X,p.Y,U:a*p.X-b*p.Y+tx,V:b*p.X+a*p.Y+ty)).ToArray();
    Expect(MaskMotionTracker.TryFitSimilarity(matches,out var fit),"fit rejected");
    Near(fit.A,a,"similarity scale/rotation real"); Near(fit.B,b,"similarity imaginary");
    Near(fit.Tx,tx,"similarity translation x"); Near(fit.Ty,ty,"similarity translation y");
    Expect(!MaskMotionTracker.TryFitSimilarity(new[] { matches[0], matches[0] },out _),
        "degenerate feature geometry accepted");
    var mask=ClipMask.CreatePolygon("track") with { Track=new[] {
        new MaskTrackPoint(0,.5,.5),new MaskTrackPoint(2,.9,.5) } };
    var crop=mask.Crop(1,2);
    Near(crop.VerticesAt(0)[2].X,mask.VerticesAt(1)[2].X,"trim preserves offscreen contour");
});

Check("planar perspective fits homography and rejects outlier or degenerate tracks", () =>
{
    var truth=new PlanarHomography(.95,.12,.05,-.08,1.05,.02,.19,-.11);
    var source=new[] { (.2,.2),(.8,.2),(.8,.8),(.2,.8),(.5,.3),(.7,.6),(.3,.55) };
    var matches=source.Select(q=>
    {
        var p=truth.Map(q.Item1,q.Item2);
        return (X:q.Item1,Y:q.Item2,U:p.X,V:p.Y);
    }).ToArray();
    matches[^1]=(matches[^1].X,matches[^1].Y,.98,.05);
    Expect(PlanarHomography.TryFit(matches,CancellationToken.None,out var fit),
        "perspective consensus rejected");
    var expected=truth.Map(.43,.62);var actual=fit.Map(.43,.62);
    Near(actual.X,expected.X,"projective x"); Near(actual.Y,expected.Y,"projective y");
    var tangent=fit.MapVector(.43,.62,.1,-.03);
    var shifted=fit.Map(.43+1e-5*.1,.62-1e-5*.03);
    Expect(Math.Abs(tangent.X-(shifted.X-actual.X)/1e-5)<1e-6 &&
        Math.Abs(tangent.Y-(shifted.Y-actual.Y)/1e-5)<1e-6,"projective tangent derivative");
    var line=Enumerable.Range(0,5).Select(i=>(X:i*.1,Y:.3,U:i*.2,V:.4)).ToArray();
    Expect(!PlanarHomography.TryFit(line,CancellationToken.None,out _),"collinear homography accepted");
    Expect(ClipMask.IsValid(ClipMask.CreatePolygon("planar") with {
        TrackingMode=MaskTrackingMode.PlanarPerspective },2),"planar polygon rejected");
    Expect(!ClipMask.IsValid(new ClipMask("ellipse",ClipMaskShape.Ellipse,
        TrackingMode:MaskTrackingMode.PlanarPerspective),2),"nonpolygon planar mode accepted");
});

Check("robust similarity rejects outliers and reports surviving feature identities", () =>
{
    const double a=.91,b=.21,tx=.08,ty=-.04;
    var anchors=new[]{(.1,.2),(.4,.15),(.8,.25),(.2,.7),(.5,.8),(.85,.75),(.4,.45),(.7,.5)};
    var matches=anchors.Select(p=>(X:p.Item1,Y:p.Item2,
        U:a*p.Item1-b*p.Item2+tx,V:b*p.Item1+a*p.Item2+ty)).ToArray();
    matches[1]=(matches[1].X,matches[1].Y,.97,.95);
    matches[6]=(matches[6].X,matches[6].Y,.03,.01);
    Expect(MaskMotionTracker.TryFitSimilarity(matches,CancellationToken.None,out var fit,out var inliers),
        "similarity consensus rejected a coherent majority");
    Expect(inliers.SequenceEqual(new[]{0,2,3,4,5,7}),"outliers entered feature update set");
    Near(fit.A,a,"robust similarity a");Near(fit.B,b,"robust similarity b");
    Near(fit.Tx,tx,"robust similarity tx");Near(fit.Ty,ty,"robust similarity ty");
    var incompatible=Enumerable.Range(0,8).Select(i=>(X:anchors[i].Item1,Y:anchors[i].Item2,
        U:(i%3)*.34,V:(i%4)*.29)).ToArray();
    Expect(!MaskMotionTracker.TryFitSimilarity(incompatible,out _),"unrelated motion accepted");
});

Check("normalized QR handles small off-centre planes and rejects near rank loss", () =>
{
    var truth=new PlanarHomography(.98,.08,.04,-.04,1.02,.03,.16,-.09);
    var source=new[]{(.901,.892),(.909,.892),(.909,.899),(.901,.899),
        (.904,.894),(.907,.897),(.903,.898)};
    var matches=source.Select(p=>{
        var q=truth.Map(p.Item1,p.Item2);return (X:p.Item1,Y:p.Item2,U:q.X,V:q.Y);
    }).ToArray();
    Expect(PlanarHomography.TryFit(matches,CancellationToken.None,out var fit,out var inliers) &&
        inliers.Length==matches.Length,"small normalized plane rejected");
    var expected=truth.Map(.905,.895);var actual=fit.Map(.905,.895);
    Near(actual.X,expected.X,"small plane x");Near(actual.Y,expected.Y,"small plane y");
    Expect(fit.TryInversePoint(actual.X,actual.Y,out var inverse),"inverse back-projection failed");
    Near(inverse.X,.905,"inverse x");Near(inverse.Y,.895,"inverse y");
    var nearLine=Enumerable.Range(0,8).Select(i=>{
        var x=.1+i*.1;var y=.5+1e-10*(i%2);var q=truth.Map(x,y);
        return (X:x,Y:y,U:q.X,V:q.Y);
    }).ToArray();
    Expect(!PlanarHomography.TryFit(nearLine,CancellationToken.None,out _),
        "nearly rank-deficient homography accepted");
});

Check("offscreen contours survive tracking, editing, trim and serialization", () =>
{
    var mask=ClipMask.CreatePolygon("offscreen") with {TrackingMode=MaskTrackingMode.PlanarPerspective};
    var original=mask.VerticesAt(0);
    var translated=new PlanarHomography(1,0,.55*16/9,0,1,0,0,0);
    Expect(MaskMotionTracker.TryTransformContour(original,translated,16d/9,0,0,out var moved),
        "offscreen contour rejected");
    Expect(moved.Any(v=>v.X>1),"offscreen vertices clamped");
    for(var i=0;i<moved.Length;i++)Near(moved[i].X,original[i].X+.55,"offscreen displacement");
    var tracked=mask.WithContourTracking(new[]{new MaskPolygonKey(0,original),
        new MaskPolygonKey(1,moved)});
    Expect(ClipMask.IsValid(tracked,1),"offscreen tracked mask invalid");
    var trimmed=tracked.Crop(.5,1);
    Expect(ClipMask.IsValid(trimmed,.5),"offscreen crop invalid");
    Near(trimmed.VerticesAt(.5)[2].X,moved[2].X,"offscreen crop changed pose");
    var edited=tracked.EditVertexAt(1,0,v=>v with {EdgeFeather=.02});
    Expect(ClipMask.IsValid(edited,1),"manual correction rejected offscreen geometry");
    var loaded=System.Text.Json.JsonSerializer.Deserialize<ClipMask>(
        System.Text.Json.JsonSerializer.Serialize(edited));
    Expect(loaded is not null && ClipMask.IsValid(loaded,1),"offscreen mask round trip failed");
    var pin=new[]{new MaskVertex(.7,.2),new MaskVertex(1.1,.2),
        new MaskVertex(1.1,.8),new MaskVertex(.7,.8)};
    Expect(!ClipMask.IsPinQuad(pin),"offscreen corner pin silently admitted");
    Expect(!MaskMotionTracker.TryTransformContour(original,
        new PlanarHomography(1,0,10,0,1,0,0,0),16d/9,0,0,out _),"runaway contour accepted");
    Expect(!MaskMotionTracker.TryTransformContour(original,
        new PlanarHomography(1,0,0,0,1,0,-2,0),16d/9,0,0,out _),"projective pole accepted");
});

Check("tracking confidence includes missing tails and supports frame inspection", () =>
{
    var report=new MaskMotionTracker.TrackingReport(new[]{
        new MaskMotionTracker.TrackingSample(0,1,9,9,MaskMotionTracker.TrackingState.Reliable),
        new MaskMotionTracker.TrackingSample(.1,0,4,0,MaskMotionTracker.TrackingState.Lost),
        new MaskMotionTracker.TrackingSample(.2,.8,5,4,MaskMotionTracker.TrackingState.Reacquired)
    },0,.4,"Surface lost.",.1,5);
    Expect(report.MeasuredCount==2 && report.LostCount==3,"unexamined tail not counted");
    Near(report.MeanConfidence,.36,"pass confidence includes unmeasured samples");
    Expect(report.At(.1)?.State==MaskMotionTracker.TrackingState.Lost &&
        report.At(.2)?.State==MaskMotionTracker.TrackingState.Reacquired &&
        report.At(.4)?.State==MaskMotionTracker.TrackingState.Lost &&
        report.At(.5) is null,"confidence lookup is misleading");
});

Check("partially offscreen planar track retains visible features and recovers short gaps", () =>
{
    var w=MaskMotionTracker.FrameWidth;var h=MaskMotionTracker.FrameHeight;
    // Deterministic multiscale texture, not periodic checkerboard aliases.
    var random=new Random(833);var cells=new byte[65*37];random.NextBytes(cells);
    var texture=new byte[w*h];
    for(var y=0;y<h;y++)
    for(var x=0;x<w;x++)
    {
        var cx=x/8;var cy=y/8;var fx=(x%8)/8d;var fy=(y%8)/8d;
        var a=cells[cy*65+cx]*(1-fx)+cells[cy*65+cx+1]*fx;
        var b=cells[(cy+1)*65+cx]*(1-fx)+cells[(cy+1)*65+cx+1]*fx;
        texture[y*w+x]=(byte)(a*(1-fy)+b*fy);
    }
    var frames=new List<MaskMotionTracker.FramePyramid>();
    for(var i=0;i<7;i++)
    {
        var pixels=new byte[w*h];
        var shift=i*10;
        if(i!=3)
            for(var y=0;y<h;y++)
                Array.Copy(texture,y*w,pixels,y*w+shift,w-shift);
        frames.Add(new MaskMotionTracker.FramePyramid(pixels));
    }
    var mask=ClipMask.CreatePolygon("partial") with {TrackingMode=MaskTrackingMode.PlanarPerspective,
        PolygonVertices=new[]{new MaskVertex(.48,.2),new MaskVertex(.94,.2),
            new MaskVertex(.94,.8),new MaskVertex(.48,.8)}};
    var window=new MaskMotionTracker.TrackingWindow(0,1,frames.Count,SequenceFrameRate.Fps30);
    var tracked=MaskMotionTracker.AnalyzeContour(frames,window,0,mask,false,CancellationToken.None,16d/9);
    Expect(tracked.Keys.Length>=5 && tracked.Keys[^1].Time>=window.TimeAt(6)-1e-8,
        "track stopped at partial offscreen extent or short occlusion");
    Expect(tracked.Keys[^1].Vertices.Any(v=>v.X>1),"offscreen vertices lost");
    Expect(tracked.Report.Samples.Any(s=>s.State==MaskMotionTracker.TrackingState.Lost) &&
        tracked.Report.Samples.Any(s=>s.State==MaskMotionTracker.TrackingState.Reacquired),
        "lost/reacquired range not reported");
    Expect(tracked.Keys.All(k=>Math.Abs(k.Time-window.TimeAt(3))>1e-8),
        "occluded frame was falsely recorded as a measured key");
});

Check("mask temporal shutter samples preserve static coverage and animate motion", () =>
{
    var mask=new ClipMask("blur",MotionBlurSeconds:.04,Track:new[] {
        new MaskTrackPoint(0,.2,.5),new MaskTrackPoint(1,.8,.5) });
    Expect(ClipMask.IsValid(mask,1) && mask.HasMotionBlur,"animated blur rejected");
    Near(mask.CenterAt(mask.SampleTime(.5,1)).X,.488,"opening shutter");
    Near(mask.CenterAt(mask.SampleTime(.5,2)).X,.512,"closing shutter");
    Expect(ClipMaskFilterBuilder.Video(new[]{mask}).Contains("/3"),"temporal alpha averaging missing");
    var high=mask with { MotionBlurSamples=7 };
    Expect(high.ShutterSampleCount==7 && ClipMaskFilterBuilder.Video(new[]{high}).Contains("/7"),"seven shutter samples missing");
    var sampleTimes=Enumerable.Range(0,7).Select(i=>high.SampleTime(.5,i)).OrderBy(t=>t).ToArray();
    for(var i=1;i<sampleTimes.Length;i++)Near(sampleTimes[i]-sampleTimes[i-1],.04/6,"uniform shutter spacing");
    Expect(!ClipMask.IsValid(mask with { MotionBlurSamples=9 },1),"unsupported shutter sample count accepted");
    Expect(!((mask with { Track=null }).HasMotionBlur),"static mask needs no sampling");
    Expect(!ClipMask.IsValid(mask with { MotionBlurSeconds=.2 },1),"invalid shutter accepted");
});

Check("perspective corner pin is baked, validated and rendered with transparent outside", () =>
{
    var quad=new[]{new MaskVertex(.2,.2),new MaskVertex(.8,.25),
        new MaskVertex(.7,.8),new MaskVertex(.25,.75)};
    var map=CornerPinFilter.Inverse(quad);
    Near(map.Map(quad[0].X,quad[0].Y).X,0,"top left x");
    Near(map.Map(quad[2].X,quad[2].Y).Y,1,"bottom right y");
    var src=ClipMask.CreatePolygon("quad") with { PolygonVertices=quad,
        PolygonKeys=new[]{new MaskPolygonKey(0,quad),new MaskPolygonKey(2,quad)} };
    var pin=CornerPinFilter.Bake(src,1,2,0,4);
    Expect(ClipMask.IsValid(pin,4) && pin.PolygonKeys![0].Time==1,"pin local timing");
    Expect(ClipMaskFilterBuilder.Video(new[]{pin})=="","pin is not an alpha mask");
    Expect(CornerPinFilter.Video(new[]{pin}).Contains("alpha(clip(ld(1)*W-0.5"),"inverse alpha sample missing");
    Expect(!ClipMask.IsPinQuad(quad.Reverse().ToArray()),"reversed corner pin accepted");
});

Check("interactive pin edits retain valid exact coefficients and manual key boundaries", () =>
{
    var identity=CornerPinFilter.Create();
    var pin=CornerPinFilter.EditCorner(identity,1,0,.2,.15,3);
    Expect(ClipMask.IsValid(pin,3) && pin.PolygonKeys!.Count==2 &&
        pin.PolygonKeys[0].Generated && !pin.PolygonKeys[1].Generated,"manual edit did not preserve baseline");
    var map=CornerPinFilter.MapAt(pin,1);
    Near(map.Map(.2,.15).X,0,"edited corner x");
    Near(map.Map(.2,.15).Y,0,"edited corner y");
    var held=CornerPinFilter.SetKey(pin,1.5,3);
    Expect(held.PolygonKeys!.Count==3,"set pin key failed");
    var reset=CornerPinFilter.ResetPose(held,2,3);
    Near(CornerPinFilter.MapAt(reset,2).A,1,"reset pose inverse");
    var removed=CornerPinFilter.RemoveKey(reset,1.5,3);
    Expect(removed.PolygonKeys!.Count==3 && ClipMask.IsValid(removed,3),"remove pin key invalid");
    var invalid=false;
    try{CornerPinFilter.EditCorner(pin,1,0,.99,.99,3);}
    catch(InvalidOperationException){invalid=true;}
    Expect(invalid,"crossing corner edit accepted");
    var bad=pin with {PolygonKeys=pin.PolygonKeys!.Select(k=>k with {
        PinTransform=new MaskPinTransform(1,0,0,0,1,0,0,0)}).ToArray()};
    Expect(!ClipMask.IsValid(bad,3),"mismatched stored coefficients admitted");
    var opposite=identity with {PolygonKeys=new[]{
        new MaskPolygonKey(0,identity.PolygonVertices!),
        new MaskPolygonKey(1,new[]{new MaskVertex(1,1),new MaskVertex(0,1),
            new MaskVertex(0,0),new MaskVertex(1,0)})}};
    Expect(!ClipMask.IsValid(opposite,3),"interpolated singular transform admitted despite valid endpoints");
    var trimmed=removed.Crop(.37,2.25);
    Expect(ClipMask.IsValid(trimmed,1.88),"trimmed edited pin invalid");
    var expected=CornerPinFilter.MapAt(removed,.9);
    var actual=CornerPinFilter.MapAt(trimmed,.53);
    Near(actual.A,expected.A,"trim pin inverse");
    Near(actual.H,expected.H,"trim pin projective coefficient");
});

Check("compact masks preserve every vertex, manual pin keys and history metadata", () =>
{
    var quad=CornerPinFilter.Create();
    var pin=CornerPinFilter.ResetPose(CornerPinFilter.EditCorner(quad,1,0,.12,.15,3),2,3);
    var source=new TimelineClip {Duration=3,TrackIndex=2,Fit=CanvasFit.Stretch};
    source.Masks.Add(pin);
    var detached=ClipAttributeSnapshot.Capture(source).WithoutSourceAnalysis().Values.Masks[0];
    Expect(detached.PolygonKeys!.Count(k=>!k.Generated)==2 &&
        CornerPinFilter.MapAt(detached,1)==CornerPinFilter.MapAt(pin,1),
        "manual pin animation lost on unrelated-media copy");
    Expect(CornerPinFilter.Video(new[]{quad})=="","static identity pin unnecessarily resamples");
    var mask=ClipMask.CreatePolygon("compact").EditVertexAt(1,0,
        v=>v with {InX=.01345678912345,OutY=-.2,EdgeFeather=.017});
    var options=CompactProjectMaskConverter.DocumentOptions;
    var json=JsonSerializer.Serialize(mask,options);
    var legacy=JsonSerializer.Serialize(mask);
    var read=JsonSerializer.Deserialize<ClipMask>(json,options)!;
    var old=JsonSerializer.Deserialize<ClipMask>(legacy,options)!;
    Expect(read.PolygonKeys![1].Vertices.SequenceEqual(mask.PolygonKeys![1].Vertices) &&
        old.PolygonKeys![1].Vertices.SequenceEqual(mask.PolygonKeys[1].Vertices),
        "compact or legacy mask vertex changed during load");
    Expect(json.Length<legacy.Length,"compact serialization did not reduce size");
    var project=new EditorProject();
    project.Clips.Add(source);
    var before=TimelineState.Capture(project,Array.Empty<string>());
    source.Masks[0]=pin with {PolygonKeys=pin.PolygonKeys!.Select(k=>k with {Generated=false}).ToArray()};
    var after=TimelineState.Capture(project,Array.Empty<string>());
    Expect(before.Clips[0].MasksJson!=after.Clips[0].MasksJson,"generated-key history metadata was stale");
    before.Restore(project);
    Expect(project.Clips[0].Masks[0].PolygonKeys![0].Generated,"compact history restore lost provenance");
});

Check("project-wide mask budget includes other sequences and refuses growth", () =>
{
    var project=new EditorProject();
    var vertices=Enumerable.Range(0,64).Select(i=>{
        var a=2*Math.PI*i/64;return new MaskVertex(.5+.3*Math.Cos(a),.5+.3*Math.Sin(a));
    }).ToArray();
    var mask=ClipMask.CreatePolygon("dense") with {PolygonVertices=vertices,
        PolygonKeys=Enumerable.Range(0,512).Select(i=>new MaskPolygonKey(i/30d,
            vertices.Select(v=>v with {X=v.X+.01*Math.Sin(i*.1),
                InX=.01,InY=.02,OutX=.03,OutY=.04,EdgeFeather=.011}).ToArray(),Generated:true)).ToArray()};
    var size=ProjectMaskStorageBudget.Bytes(new[]{mask});
    Expect(size>0 && size<ProjectMaskStorageBudget.Limit,"dense mask unexpectedly exceeds entire budget");
    var other=project.CreateSequence("Other");
    var count=(int)(ProjectMaskStorageBudget.Limit/size);
    for(var i=0;i<count;i++)
    {
        var c=new TimelineClip {TrackIndex=2,Duration=18};c.Masks.Add(mask with {Id=Guid.NewGuid().ToString("N")});other.Clips.Add(c);
    }
    var before=TimelineState.Capture(project,Array.Empty<string>());
    var added=new TimelineClip {TrackIndex=2,Duration=18};added.Masks.Add(mask);project.Clips.Add(added);
    var after=TimelineState.Capture(project,Array.Empty<string>());
    var rejected=false;
    try{ProjectMaskStorageBudget.Validate(project,before,after);}
    catch(InvalidOperationException){rejected=true;}
    Expect(rejected,"project-wide budget ignored another sequence");
});

Check("software mask raster planning preserves static and animated lifetimes", () =>
{
    var still=ClipMask.CreatePolygon("still");
    var moving=new ClipMask("moving",CombineMode:MaskCombineMode.Subtract,
        Track:new[]{new MaskTrackPoint(0,.25,.5),new MaskTrackPoint(2,.75,.5)});
    var held=moving with {Track=new[]{new MaskTrackPoint(0,.25,.5),new MaskTrackPoint(2,.25,.5)}};
    Expect(ClipMaskFilterBuilder.StaticRaster(still) && ClipMaskFilterBuilder.StaticRaster(held) &&
        !ClipMaskFilterBuilder.StaticRaster(moving),"incorrect static pose detection");
    var graph=ClipMaskFilterBuilder.VideoRaster(new[]{still,moving},.3,10,"fixture_");
    Expect(graph.Split("trim=end_frame=1").Length==2 &&
        graph.Split("geq=lum=").Length==3 && graph.Contains("maskedmerge=planes=8") &&
        graph.Contains("format=yuva444p10le") && graph.Contains("all_mode=darken") &&
        graph.Contains("T+0.3"),"raster graph lost timing, mask operation or static cache");
    Expect(!graph.Contains("geq=lum='lum(X,Y)'"),"source colours are being evaluated by the coverage shader");
    var hard=still with {Feather=0};
    var hardRaster=ClipMaskFilterBuilder.VideoRaster(new[]{hard},0,8,"hard_");
    Expect(!hardRaster.Contains("hypot(") && hardRaster.Contains("if(between("),"hard polygon did not use bounded fill");
    Expect(ClipMaskFilterBuilder.VideoRaster(Array.Empty<ClipMask>(),0,8,"empty_")=="",
        "unmasked clip allocated a raster");
});

Check("mask raster coordinates and stale analysis requests", () =>
{
    var portrait=new MediaAsset { Width=1080,Height=1920 };
    var fit=MaskGeometry.RasterSize(CanvasFit.Fit,MaskGeometry.SourceAspect(portrait,16d/9),960,540);
    Near(fit.Width,303.75,"portrait raster width"); Near(fit.Height,540,"portrait raster height");
    var fill=MaskGeometry.RasterSize(CanvasFit.Fill,9d/16,960,540);
    Near(fill.Width,960,"portrait fill width"); Near(fill.Height,960*16d/9,"portrait fill height");
    var rotated=MaskGeometry.CanvasPoint(.75,.5,400,200,960,540,2,90,96,-54);
    Near(rotated.X,.6,"rotated attachment X"); Near(rotated.Y,.4+200d/540,"rotated attachment Y");
    var path=Path.GetTempFileName();
    try
    {
        File.WriteAllText(path,"source");
        var project=new EditorProject();
        var asset=new MediaAsset { FilePath=path,HasVideo=true,Width=1080,Height=1920 };
        project.Media.Add(asset);
        var clip=new TimelineClip { MediaId=asset.Id,Duration=2,TrackIndex=0 };
        project.Clips.Add(clip);
        var request=new MaskGeometry.AnalysisRequest(project,clip,asset);
        Expect(request.Current(project),"unchanged source rejected");
        clip.Fit=CanvasFit.Stretch;
        Expect(!request.Current(project),"changed fit accepted");
        clip.Fit=CanvasFit.Fit;
        clip.TimeRemap=new ClipTimeRemap(Enabled:true);
        Expect(!request.Current(project),"remapped source accepted");
        clip.TimeRemap=new();
        File.AppendAllText(path,"changed");
        Expect(!request.Current(project),"replaced file accepted");
    }
    finally { File.Delete(path); }
});

Check("generated contour keys reserve manual corrections and retain them on retracking", () =>
{
    var mask=ClipMask.CreatePolygon("roto").EditVertexAt(0,0,v=>v with { X=.31 })
        .EditVertexAt(1,0,v=>v with { X=.33 });
    var samples=Enumerable.Range(0,701).Select(i=>new MaskPolygonKey(i/100d,
        mask.PolygonVertices!.Select(v=>v with { X=v.X+.02*Math.Sin(i*.1) }).ToArray())).ToArray();
    var tracked=mask.WithContourTracking(samples);
    Expect(ClipMask.IsValid(tracked,7),"long tracking bank rejected");
    Expect(tracked.PolygonKeys!.Count(k=>!k.Generated)==2 &&
        tracked.PolygonKeys.Count(k=>k.Generated)==ClipMask.MaxGeneratedPolygonKeys,
        "tracking used the manual key budget");
    Near(tracked.UntrackedVerticesAt(1)[0].X,.33,"manual correction overwritten");
    tracked=tracked.EditVertexAt(3.123,0,v=>v with { X=.36 });
    Expect(ClipMask.IsValid(tracked,7) && tracked.PolygonKeys!.Count(k=>!k.Generated)==3,
        "manual correction cannot be added after full tracking bank");
    var retracked=tracked.WithContourTracking(samples);
    Near(retracked.UntrackedVerticesAt(3.123)[0].X,.36,"retracking erased manual correction");
    Expect(ClipMask.IsValid(retracked.Crop(.123,6.7),6.577),"trim invalidated key bank");
});

Check("perspective trimming preserves exact animated inverse coefficients", () =>
{
    var a=new[]{new MaskVertex(.2,.2),new MaskVertex(.8,.25),
        new MaskVertex(.7,.8),new MaskVertex(.25,.75)};
    var b=new[]{new MaskVertex(.25,.15),new MaskVertex(.75,.30),
        new MaskVertex(.8,.75),new MaskVertex(.2,.82)};
    var src=ClipMask.CreatePolygon("plane") with { PolygonVertices=a,
        PolygonKeys=new[]{new MaskPolygonKey(0,a),new MaskPolygonKey(2,b)} };
    var pin=CornerPinFilter.Bake(src,0,2,0,2);
    var cropped=pin.Crop(.37,1.63);
    Expect(ClipMask.IsValid(cropped,1.26),"trimmed corner pin invalid");
    var expected=CornerPinFilter.BoundaryKey(pin,1.1,0).PinTransform!;
    var actual=CornerPinFilter.BoundaryKey(cropped,1.1-.37,0).PinTransform!;
    Near(actual.A,expected.A,"inverse A");Near(actual.B,expected.B,"inverse B");
    Near(actual.C,expected.C,"inverse C");Near(actual.D,expected.D,"inverse D");
    Near(actual.E,expected.E,"inverse E");Near(actual.F,expected.F,"inverse F");
    Near(actual.G,expected.G,"inverse G");Near(actual.H,expected.H,"inverse H");
    var saved=System.Text.Json.JsonSerializer.Deserialize<ClipMask>(
        System.Text.Json.JsonSerializer.Serialize(cropped));
    Expect(saved is not null && ClipMask.IsValid(saved,1.26) &&
        saved.PolygonKeys![0].PinTransform==cropped.PolygonKeys![0].PinTransform,
        "exact crop boundary not serialized");
});

Check("pre-v24 polygon feather migration and saved compatibility choices", () =>
{
    var legacy=ClipMask.CreatePolygon("legacy");
    var advanced=ClipMask.CreatePolygon("advanced").EditVertexAt(0,0,v=>v with { OutX=.1 });
    var entry=new ClipEntry { Masks=new List<ClipMask>{legacy,advanced,new ClipMask("rectangle")} };
    var project=new ProjectFile { Version=23,Sequences=new List<SequenceEntry>{
        new SequenceEntry { Clips=new List<ClipEntry>{entry} } } };
    ProjectFileService.MigrateLegacyMaskFeather(project);
    Expect(entry.Masks[0].FeatherMode==MaskFeatherMode.LegacyBox &&
        entry.Masks[1].FeatherMode==MaskFeatherMode.Smooth &&
        entry.Masks[2].FeatherMode==MaskFeatherMode.Smooth,"legacy migration altered advanced or primitive masks");
    entry.Masks[0]=entry.Masks[0] with { FeatherMode=MaskFeatherMode.Smooth,MotionBlurSamples=7,
        TrackingSampling=MaskTrackingSampling.Fast };
    project.Version=ProjectFileService.CurrentVersion;
    ProjectFileService.MigrateLegacyMaskFeather(project);
    var saved=System.Text.Json.JsonSerializer.Deserialize<ClipMask>(
        System.Text.Json.JsonSerializer.Serialize(entry.Masks[0]));
    Expect(saved is not null && saved.FeatherMode==MaskFeatherMode.Smooth &&
        saved.MotionBlurSamples==7 && saved.TrackingSampling==MaskTrackingSampling.Fast,
        "saved mask quality settings lost");
});

Check("tracking uses exact frame lattice and bounded multiresolution matching", () =>
{
    var rate=SequenceFrameRate.Fps29_97;
    var forward=MaskMotionTracker.Window(60,10,false,rate,MaskTrackingSampling.EveryFrame);
    var backward=MaskMotionTracker.Window(60,10,true,rate,MaskTrackingSampling.EveryFrame);
    Expect(forward.Count==MaskMotionTracker.MaxAnalysisFrames,"tracking memory cap");
    Near(forward.TimeAt(0),backward.TimeAt(backward.Count-1),"backward anchor frame");
    Near(forward.TimeAt(1)-forward.TimeAt(0),1001d/30000,"NTSC frame spacing");
    var fast=MaskMotionTracker.Window(60,10,false,rate,MaskTrackingSampling.Fast);
    Expect(fast.Stride==4 && fast.Count<forward.Count,"fast mode must sample fewer frames");
    var w=MaskMotionTracker.FrameWidth;var h=MaskMotionTracker.FrameHeight;
    // Unique deterministic texture translated beyond the old fine search.
    var shifted=new byte[w*h];
    var texture=new byte[w*h];
    for(var y=0;y<h;y++)
        for(var x=0;x<w;x++)
            texture[y*w+x]=(byte)(120+45*Math.Sin(x*.057+y*.025)+
                35*Math.Cos(y*.083-x*.039)+25*Math.Sin(x*.14-y*.11));
    for(var y=0;y<h-20;y++)
        for(var x=0;x<w-32;x++)shifted[(y+20)*w+x+32]=texture[y*w+x];
    var a=new MaskMotionTracker.FramePyramid(texture);
    var b=new MaskMotionTracker.FramePyramid(shifted);
    Expect(MaskMotionTracker.TryMatch(a,b,w/2,h/2,CancellationToken.None,out var match),
        "coarse-to-fine match failed");
    Expect(Math.Abs(match.X-w/2-32)<1 && Math.Abs(match.Y-h/2-20)<1,
        "coarse-to-fine match misplaced");
});

Check("AI subject contour retains concavity and rejects empty predictions", () =>
{
    var side=SubjectIsolationService.Side;
    var values=new float[side*side];
    for(var y=40;y<240;y++)
    for(var x=40;x<240;x++)
        if(x<100 || y>180)values[y*side+x]=1;
    values[10*side+10]=1;
    var contour=SubjectIsolationService.Contour(values,CancellationToken.None);
    Expect(contour.Length>=6 && contour.Length<=ClipMask.MaxPolygonVertices,"concavity or budget lost");
    Expect(contour.All(v=>v.X>=40.0/side && v.Y>=40.0/side),"isolated speck included");
    var rejected=false;
    try {SubjectIsolationService.Contour(new float[side*side],CancellationToken.None);}
    catch(InvalidOperationException){rejected=true;}
    Expect(rejected,"empty segmentation accepted");
});

Check("compound AI subject keeps disconnected regions and holes in one editable mask", () =>
{
    var side=SubjectIsolationService.Side;
    var values=new float[side*side];
    for(var y=25;y<295;y++)
    for(var x=15;x<300;x++)
    {
        var ring=x>=20 && x<180 && y>=40 && y<280 &&
            !(x>=65 && x<135 && y>=105 && y<210);
        var island=Math.Pow((x-240)/44d,2)+Math.Pow((y-155)/64d,2)<1;
        if(ring||island)values[y*side+x]=1;
    }
    values[1]=1;
    var contour=SubjectIsolationService.ExtractContours(values,CancellationToken.None);
    Expect(contour.RingCounts.Length==3 && contour.Vertices.Length>16 &&
        contour.Vertices.Length<=ClipMask.MaxPolygonVertices,"lost region, hole or increased detail");
    var mask=ClipMask.CreatePolygon("compound") with {PolygonVertices=contour.Vertices,
        PolygonRingCounts=contour.RingCounts,Feather=0};
    Expect(ClipMask.IsValid(mask,2),"compound contour invalid");
    bool Contains(ClipMask m,double x,double y)
    {
        var plan=m.TessellationPlan();var outline=m.OutlineAt(0,plan);var next=m.OutlineNextIndices(plan);
        var inside=false;
        for(var i=0;i<outline.Count;i++)
        {
            var a=outline[i];var b=outline[next[i]];
            if((a.Y>y)!=(b.Y>y) && x<a.X+(y-a.Y)*(b.X-a.X)/(b.Y-a.Y))inside=!inside;
        }
        return inside;
    }
    Expect(Contains(mask,40d/side,150d/side) && !Contains(mask,100d/side,150d/side) &&
        Contains(mask,240d/side,155d/side) && !Contains(mask,195d/side,155d/side),
        "compound fill erased hole or bridged disconnected regions");
    var first=mask.PolygonRingCounts![0];
    Expect(mask.NextVertex(first-1)==0 && mask.NextVertex(first)==first+1,"ring closure crossed contours");
    var reduced=mask.RemovePolygonVertex(first-1);
    Expect(ClipMask.IsValid(reduced,2) && reduced.PolygonRingCounts![0]==first-1 &&
        reduced.PolygonRingCounts[1]==mask.PolygonRingCounts[1],"vertex deletion corrupted ring offsets");
    var restored=reduced.InsertPolygonVertex(first-2);
    Expect(ClipMask.IsValid(restored,2) && restored.PolygonRingCounts![0]==first,"vertex insertion corrupted topology");
    var loaded=JsonSerializer.Deserialize<ClipMask>(JsonSerializer.Serialize(mask));
    Expect(loaded is not null && ClipMask.IsValid(loaded,2) && Contains(loaded,240d/side,155d/side),
        "compound contour serialization failed");
    Expect(!ClipMask.IsValid(mask with {PolygonRingCounts=new[]{2,contour.Vertices.Length-2}},2),
        "invalid ring topology accepted");
    var copy=mask.DeepCopy();
    Expect(!ReferenceEquals(copy.PolygonRingCounts,mask.PolygonRingCounts),"ring topology aliased in deep copy");
});

Check("local AI model preferences round trip and reject malformed settings", () =>
{
    var file=Path.Combine(Path.GetTempPath(),"cv-model-settings-"+Guid.NewGuid().ToString("N")+".json");
    try
    {
        var model=new SubjectModelSettings(Path.GetFullPath("fixture.onnx"),new string('A',64));
        SubjectModelPreferences.Write(file,model);
        Expect(SubjectModelPreferences.Read(file)==model,"model selection did not persist");
        SubjectModelPreferences.Write(file,model with {Sha256="invalid"});
        Expect(SubjectModelPreferences.Read(file) is null,"invalid fingerprint accepted");
        SubjectModelPreferences.Write(file,null);
        Expect(SubjectModelPreferences.Read(file) is null,"forgotten model selection restored");
        File.WriteAllText(file,"broken");
        Expect(SubjectModelPreferences.Read(file) is null,"corrupt preference accepted");
        Expect(SubjectModelCache.Estimate(SubjectModelCache.MaxModelBytes)==SubjectModelCache.MaxSessionEstimate,
            "model admission estimate is inconsistent");
    }
    finally{File.Delete(file);}
});

Check("professional routing taps, buses, mapping and presets", () =>
{
    var project = new EditorProject();
    var track = project.Tracks.Count - 1;
    var detector = track - 1;
    var route = new TrackAudioRouting(MixerDestination.Dialogue,
        MixerDestination.Auxiliary, true, -6, true,
        MixerChannelMapping.LeftMono, project.Tracks[detector].Id);
    project.AudioTracks[track] = new AudioTrackSettings(GainDb: -12,
        DuckingEnabled: true, Routing: route);
    project.MasterAudio = new MasterAudioSettings(Buses: new MixerBusBank(
        Dialogue: new MixerBusSettings(GainDb: -6)));
    var sequence = new RenderSequence(Array.Empty<RenderClip>(), 1,
        SequenceSettings.Default, project.AudioTracks, project.MasterAudio, Tracks: project.Tracks);
    var graph = new System.Text.StringBuilder();
    var raw = new Dictionary<int, string> { [track] = "[sourceA]", [detector] = "[sourceB]" };
    var outputs = AudioRoutingGraph.Append(graph, sequence, raw, "1");
    var text = graph.ToString();
    Expect(AudioRoutingGraph.Active(sequence), "routing not active");
    Expect(text.Contains("apad=pad_dur=1,atrim=duration=1"), "routed stems are not aligned before inserts");
    Expect(text.Contains("c0=c0|c1=c0") && text.Contains("routePreSend"), "mapping/pre tap missing");
    Expect(text.IndexOf("routePreSend", StringComparison.Ordinal) <
        text.IndexOf("routePost" + track, StringComparison.Ordinal), "pre send after fader");
    Expect(text.Contains("sidechaincompress") && text.Contains("routeDetector" + detector), "explicit detector missing");
    Expect(outputs.Contains("[routeBus1]") && outputs.Contains("[routeBus4]"), "submix not routed");
    var clip = new RenderClip("test", "fixture.wav", track, 0, 1, 0, new ClipEffects(), true, true, "",
        Array.Empty<ClipKeyframe>(), VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0);
    Expect(RealtimeAudioMix.TryCreate(sequence with { Clips = new[] { clip } })?.Parameters.Routing is not null,
        "managed mixer did not compile routing");
    Expect(Vst3RealtimePreview.CanStageReference(sequence), "routed reference staging rejected");
    project.AudioTracks[track] = project.AudioTracks[track] with { Routing = route with { PreFader = false } };
    project.MasterAudio = project.MasterAudio with { Buses = new MixerBusBank(
        Auxiliary: new MixerBusSettings(Mute: true)) };
    sequence = sequence with { MasterAudio = project.MasterAudio };
    graph.Clear();
    outputs = AudioRoutingGraph.Append(graph, sequence, raw, "1");
    Expect(graph.ToString().Contains("routePostSend") && graph.ToString().Contains("anullsink"),
        "post-fader/muted bus graph incorrect");
    Expect(!outputs.Contains("[routeBus4]"), "muted bus reached master");
    var preset = MixerConfiguration.Capture(project);
    var roundTrip = JsonSerializer.Deserialize<MixerConfiguration>(JsonSerializer.Serialize(preset))!;
    var destination = new EditorProject();
    var applied = roundTrip.Resolve(destination);
    Expect(applied.Tracks[track].Routing!.DetectorTrackId == destination.Tracks[detector].Id,
        "preset retained source project track id");
    Expect(!TrackAudioRouting.Valid(route with { Send = MixerDestination.Master }), "invalid send accepted");
    Expect(!TrackAudioRouting.Valid(route with { SendGainDb = double.NaN }), "nonfinite send accepted");
    Expect(!MixerBusBank.Valid(new MixerBusBank(Music: new MixerBusSettings(Ratio: 0))), "invalid bus accepted");
    Expect(!AudioRoutingGraph.Active(sequence with { AudioTracks = null, MasterAudio = null }),
        "legacy default routed unexpectedly");
});

Check("VST3 intermediate WAV uses 64-bit RF64 sizes and validates exact length", () =>
{
    using var small = new MemoryStream();
    var header = Vst3PcmWave.WriteHeader(small, 3);
    small.Write(new byte[24]);
    small.Position = 0;
    Expect(Vst3PcmWave.ReadHeader(small) == 3 && small.Position == header, "small RIFF round trip");
    using var large = new MemoryStream();
    const long frames = 600_000_000;
    Expect(Vst3PcmWave.WriteHeader(large, frames) == 92, "large header size");
    var bytes = large.ToArray();
    Expect(System.Text.Encoding.ASCII.GetString(bytes, 0, 4) == "RF64", "large file is not RF64");
    Expect(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(28, 8)) ==
        (ulong)frames * 8 && System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(36, 8)) ==
        (ulong)frames, "RF64 size/sample count truncated");
    large.Position = 0;
    bool rejected = false;
    try { Vst3PcmWave.ReadHeader(large); }
    catch (InvalidDataException) { rejected = true; }
    Expect(rejected, "truncated large WAV accepted");
});

Check("speculative handoff recovery is distinct from primary failure", () =>
{
    Expect(AudioGraphHandoff.RequiresRestart(AudioGraphHandoff.RestartPrefix + "resource budget"),
        "handoff rejection cannot recover");
    Expect(!AudioGraphHandoff.RequiresRestart("Audio preview: native worker failed"),
        "primary worker failure would restart indefinitely");
});

Check("native insert placement preserves legacy faders and speaker routing", () =>
{
    var strip = new AudioTrackSettings(GainDb: -12, Pan: .4,
        Routing: new TrackAudioRouting(DetectorTrackId: "detector",
            MasterSpeaker: MixerSpeakerPosition.Center));
    var seq = new RenderSequence(Array.Empty<RenderClip>(), 1, SequenceSettings.Default,
        new[] { strip });
    Expect(!AudioRoutingGraph.ActiveHere(seq), "speaker metadata activated stereo routing");
    Expect(!AudioRoutingGraph.NativeBeforeFader(strip), "legacy insert moved");
    var baked = Vst3AudioPreparation.RestorePreparedStrip(strip);
    Expect(baked.GainDb == 0 && baked.Pan == 0 &&
        baked.Routing!.MasterSpeaker == MixerSpeakerPosition.Center &&
        baked.Routing.DetectorTrackId == "detector", "legacy bake lost routing or reapplied fader");
    var post = strip with { Routing = strip.Routing! with { OutputBusId = "Dialogue", SendEnabled = true } };
    Expect(!AudioRoutingGraph.NativeBeforeFader(post), "post send moved native insert");
    Expect(Vst3AudioPreparation.RestorePreparedStrip(post).Routing!.OutputId == "Dialogue",
        "post insert bake lost destination");
    var pre = post with { Routing = post.Routing! with { PreFader = true } };
    Expect(AudioRoutingGraph.NativeBeforeFader(pre), "pre tap omits native insert");
    baked = Vst3AudioPreparation.RestorePreparedStrip(pre);
    Expect(baked.GainDb == -12 && baked.Pan == .4 && baked.Routing!.PreFader,
        "pre-fader bake did not retain fader/send");
});

Check("prepared VST audio cannot resurrect linked embedded audio", () =>
{
    var video = new RenderClip("linked video", "fixture.mp4", 0, 0, 1, 0,
        new ClipEffects(), false, true, "link", Array.Empty<ClipKeyframe>(),
        VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0);
    var companion = video with { Name = "linked audio", IsAudio = true, TrackIndex = 3 };
    var sequence = new RenderSequence(new[] { video, companion }, 1, SequenceSettings.Default);
    var frozen = Vst3AudioPreparation.SuppressLinkedEmbeddedAudio(video, sequence);
    Expect(!frozen.HasAudio, "linked video stream was not suppressed before baking");
    var replacement = companion with { LinkGroupId = "" };
    Expect(TimelinePreviewGraph.ForAudio(sequence with { Clips = new[] { frozen, replacement } })
        .Clips.Count == 1, "wet track stem resurrected embedded audio");
});

Check("portable mixer preserves unavailable explicit sidechain", () =>
{
    var project = new EditorProject();
    var track = project.Tracks.Count - 1;
    project.AudioTracks[track] = new AudioTrackSettings(DuckingEnabled: true,
        Routing: new TrackAudioRouting(DetectorTrackId: "deleted-track"));
    var config = MixerConfiguration.Capture(project);
    Expect(config.DetectorIndices[track] == -2 && config.ValidFor(project), "unavailable detector lost");
    var resolved = config.Resolve(project);
    var id = resolved.Tracks[track].Routing!.DetectorTrackId;
    Expect(id.Length > 0 && project.Tracks.All(t => t.Id != id), "preset enabled automatic detector");
});

Check("audio stem plan and discrete 5.1 speaker routing", () =>
{
    var project = new EditorProject();
    var track = project.Tracks.Count - 1;
    project.AudioTracks[track] = new AudioTrackSettings(Routing: new TrackAudioRouting(
        Output: MixerDestination.Dialogue, MasterSpeaker: MixerSpeakerPosition.Center));
    project.MasterAudio = new MasterAudioSettings(Buses: new MixerBusBank(Dialogue:
        new MixerBusSettings(MasterSpeaker: MixerSpeakerPosition.SurroundStereo)));
    var seq = new RenderSequence(Array.Empty<RenderClip>(), 1, SequenceSettings.Default,
        project.AudioTracks, project.MasterAudio, Tracks: project.Tracks);
    var plan = AudioStemExportService.Plan(seq, true, true, AudioDeliveryLayout.Surround51);
    Expect(plan.Count == 1 + project.Tracks.Count + 4 && plan[0].Channels == 6 &&
        plan.Skip(1).All(p => p.Channels == 2), "stem channel layout");
    Expect(plan.Select(p => p.File).Distinct().Count() == plan.Count, "duplicate stem names");
    var graph = new System.Text.StringBuilder();
    var raw = new Dictionary<int,string> { [track] = "[input]" };
    AudioRoutingGraph.Append(graph, seq, raw, "1", surround: true);
    Expect(graph.ToString().Contains("BL=c0|BR=c1") && !graph.ToString().Contains("FC=0.5*c0+0.5*c1"), "bus speaker must override track");
    graph.Clear();
    var taps = AudioRoutingGraph.Append(graph, seq with { RoutingTrackTap = track }, raw, "1");
    Expect(taps.Count == 1 && !graph.ToString().Contains("pan=5.1"), "track stem not stereo");
    graph.Clear();
    var buses = AudioRoutingGraph.Append(graph, seq with { RoutingTap = "Dialogue", RoutingTapPostFader = true }, raw, "1");
    Expect(buses.SequenceEqual(new[] { "[routeBus1]" }), "post fader stem tap missing");
});

Check("managed routing sums pre/post taps, downstream bus and meters", () =>
{
    var project = new EditorProject();
    int track = project.Tracks.Count - 1;
    project.AudioTracks[track] = new AudioTrackSettings(Routing: new TrackAudioRouting(
        Output: MixerDestination.Dialogue, SendEnabled: true, PreFader: true, SendGainDb: 0,
        AdditionalSends: new[] { new MixerSend("Music", 0, false, true) }));
    project.MasterAudio = new MasterAudioSettings(Buses: new MixerBusBank(
        Dialogue: new MixerBusSettings(OutputBusId: "Music"),
        Music: new MixerBusSettings(GainDb: -6)));
    var seq = new RenderSequence(Array.Empty<RenderClip>(), 1, SequenceSettings.Default,
        project.AudioTracks, project.MasterAudio, Tracks: project.Tracks);
    var plan = new RealtimeBusPlan(seq, new[] { track });
    var mixer = new RealtimeBusMixer(plan);
    mixer.BeginFrame();
    mixer.Track(0, .2, .4, .1, .2);
    var sample = mixer.FinishFrame();
    Near(sample.Left, .2 + .2 * Math.Pow(10, -6d/20), "left sum");
    Near(sample.Right, .4 + .4 * Math.Pow(10, -6d/20), "right sum");
    mixer.PublishPeaks();
    var peaks = mixer.ReadPeaks();
    Near(peaks.Single(p => p.Id == "Dialogue").Left, .1, "dialogue meter");
    Near(peaks.Single(p => p.Id == "Auxiliary").Right, .4, "pre-fader meter");
    Expect(mixer.ReadPeaks().All(p => p.Left == 0 && p.Right == 0), "meter stale");
});

Check("multiple sends and custom bus DAG with VST3 inserts", () =>
{
    const string busId = "mix-id";
    var bank = new MixerBusBank(Dialogue: new MixerBusSettings(OutputBusId: busId),
        Custom: new[] { new CustomMixerBus(busId, "Programme", new()) });
    Expect(MixerBusBank.Valid(bank), "valid custom routing rejected");
    Expect(Array.IndexOf(bank.Ordered()!, "Dialogue") < Array.IndexOf(bank.Ordered()!, busId), "wrong bus order");
    Expect(!MixerBusBank.Valid(bank.Set(busId, new MixerBusSettings(OutputBusId: "Dialogue"))), "cycle accepted");
    Expect(!MixerBusBank.Valid(bank.Set(busId, new MixerBusSettings(OutputBusId: "missing"))), "missing output accepted");
    var route = new TrackAudioRouting(Output: MixerDestination.Dialogue, SendEnabled: true, PreFader: true,
        AdditionalSends: new[] { new MixerSend(busId, -6, true, true), new MixerSend("Music", -9, false, true) });
    Expect(bank.Accepts(route) && route.Sends().Count() == 3, "multi-send routing rejected");
    Expect(!bank.Accepts(route with { OutputBusId = "missing" }), "dangling track accepted");
    var project = new EditorProject();
    var track = project.Tracks.Count - 1;
    project.AudioTracks[track] = new AudioTrackSettings(Routing: route);
    project.MasterAudio = new MasterAudioSettings(Buses: bank);
    var seq = new RenderSequence(Array.Empty<RenderClip>(), 1, SequenceSettings.Default,
        project.AudioTracks, project.MasterAudio, Tracks: project.Tracks);
    var graph = new System.Text.StringBuilder();
    var raw = new Dictionary<int,string> { [track] = "[input]" };
    AudioRoutingGraph.Append(graph, seq, raw, "1");
    var text = graph.ToString();
    Expect(text.Contains("asplit=3") && text.Contains("routePostSend"), "independent taps missing");
    graph.Clear();
    var tap = AudioRoutingGraph.Append(graph, seq with { RoutingTap = busId }, raw, "1");
    Expect(tap.SequenceEqual(new[] { "[routeBus5]" }) && graph.ToString().Contains("anullsink"),
        "insert tap did not isolate selected bus");
    var plugin = new Vst3EffectInstance("test", "test.vst3", new string('A', 32), "Test");
    project.MasterAudio = project.MasterAudio with { Buses = bank.Set(busId,
        new MixerBusSettings(Vst3Effects: new[] { plugin })) };
    seq = seq with { MasterAudio = project.MasterAudio };
    Expect(Vst3AudioPreparation.HasEffects(seq) && Vst3RealtimePreview.CanStream(seq), "eligible bus insert not streamed");
    var preset = MixerConfiguration.Capture(project);
    Expect(preset.Master.Buses!.Get(busId).Vst3Effects is null, "static preset leaked plug-in state");
    Expect(preset.Resolve(project).Master.Buses!.Get(busId).Vst3Effects!.Count == 1, "preset lost existing insert");
});

Check("expanded video effects use persisted ordered stack and bounded filter graphs", () =>
{
    ExpandedVideoEffectsChecks.Run();
});

Check("GPU optical flow rational pair timing survives speed ramps, reversal and trimming", () =>
{
    foreach (var rate in SequenceFrameRate.Standard)
    {
        var period = SequenceTimecode.SecondsAt(1, rate);
        var remap = new ClipTimeRemap(Enabled: true, FrameInterpolation: TimeRemapInterpolation.OpticalFlow,
            Points: new[] { new SpeedRampPoint(0, .5) });
        var clip = new RenderClip("flow", "fixture.mp4", 0, 0, 8 * period, 2 * period,
            new ClipEffects(), false, false, "", Array.Empty<ClipKeyframe>(),
            VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0, Remap: remap);
        Expect(GpuOpticalFlowTiming.TrySourceLastFrame(20 * period, rate, out var last) && last == 19,
            "invalid CFR endpoint");
        Expect(GpuOpticalFlowTiming.IsSupportedRange(clip, rate, last), "valid source range rejected");
        var pair = GpuOpticalFlowTiming.Evaluate(clip, period, rate);
        Near(pair.First, 2 * period, "first source frame");
        Near(pair.Second, 3 * period, "second source frame");
        Near(pair.Phase, .5, "interpolation phase");
        var reversed = clip with { Remap = remap with { Reverse = true }, SourceIn = 10 * period };
        pair = GpuOpticalFlowTiming.Evaluate(reversed, period, rate);
        Near(pair.First, 9 * period, "reverse first frame");
        Near(pair.Phase, .5, "reverse phase");
        var frozen = clip with { Remap = remap with { Freeze = true } };
        pair = GpuOpticalFlowTiming.Evaluate(frozen, 5 * period, rate);
        Expect(pair.Phase == 0 && pair.First == pair.Second, "freeze requested adjacent frame");
        var ramp = remap with { Points = new[] { new SpeedRampPoint(0, .5), new SpeedRampPoint(8*period, 1.5) } };
        var rampClip = clip with { Remap = ramp };
        var split = rampClip with { Remap = ramp.Slice(3*period), SourceIn = ramp.SourceAt(clip.SourceIn,3*period) };
        var original = GpuOpticalFlowTiming.Evaluate(rampClip,5*period,rate);
        var sliced = GpuOpticalFlowTiming.Evaluate(split,2*period,rate);
        Near(original.First,sliced.First,"trimmed curve frame");
        Near(original.Phase,sliced.Phase,"trimmed curve phase");
        Expect(!GpuOpticalFlowTiming.IsSupportedRange(clip with { SourceIn=19*period },rate,last),
            "EOF overrun accepted");
        Expect(!GpuOpticalFlowTiming.TrySourceLastFrame(20.25*period,rate,out _),
            "non-CFR duration accepted");
    }
});

Check("actual VFR optical flow and shutter plan preserve requested timestamps and fallback", () =>
{
    var rate=SequenceFrameRate.Fps30;
    var file=Path.GetTempFileName();
    var opt=Environment.GetEnvironmentVariable(GpuOpticalFlowTiming.OptInVariable);
    try
    {
        Environment.SetEnvironmentVariable(GpuOpticalFlowTiming.OptInVariable,"1");
        var colour=new MediaColourInfo(Detected:SourceColourOverride.Rec709);
        var asset=new MediaAsset {FilePath=file,Width=1920,Height=1080,HasVideo=true,
            DurationSeconds=2.015,FramesPerSecond=23.2,NominalFramesPerSecond=30,
            VariableFrameCadence=true,ColourInfo=colour};
        var clip=new RenderClip("VFR",file,0,0,1,.0123,new ClipEffects(),false,false,"",
            Array.Empty<ClipKeyframe>(),VideoTransitionKind.None,0,0,AudioTransitionKind.None,0,0,
            Remap:new ClipTimeRemap(Enabled:true,FrameInterpolation:TimeRemapInterpolation.OpticalFlow,
                Points:new[]{new SpeedRampPoint(0,.5)}),ColourInfo:colour);
        RenderSequence Seq(RenderClip c)=>new(new[]{c},c.Duration,SequenceSettings.Default);
        Expect(GpuOpticalFlowTiming.IsSupportedSourceRange(clip,rate,asset.DurationSeconds),"VFR duration rejected");
        var plan=GpuCompositePlan.Build(Seq(clip),new[]{asset});
        var evaluated=plan.EvaluateExport(1,rate);
        Near(evaluated.Times[0],clip.SourceIn+.5/30,"VFR source target was rounded to CFR");
        Expect(evaluated.Layers[0].Additional.W==4,"VFR bracket mode missing");
        var effect=StackEffectRules.Create(StackEffectKind.OpticalFlowMotionBlur) with {Amount=.75};
        var shutter=clip with {Remap=null,Effects=new ClipEffects(EffectStack:new[]{effect})};
        plan=GpuCompositePlan.Build(Seq(shutter),new[]{asset});
        evaluated=plan.EvaluateExport(4,rate);
        Expect(evaluated.Layers[0].Additional.W==5,"shutter descriptor missing");
        Near(evaluated.Times[0],clip.SourceIn+4d/30,"shutter source clock");
        Near(evaluated.Layers[0].FlowTiming.Z,.75,"shutter amount");
        var combined=clip with {Effects=new ClipEffects(EffectStack:new[]{effect,StackEffectRules.Create(StackEffectKind.Exposure)})};
        var combinedFrame=GpuCompositePlan.Build(Seq(combined),new[]{asset}).EvaluateExport(4,rate);
        Expect(combinedFrame.Layers[0].Additional.W==5,"retimed shutter missing");
        Near(combinedFrame.Layers[0].FlowSamples0.X,-.75/30,"retimed exposure offsets");
        var animated=effect with {AmountKeys=new[]{new StackAmountKeyframe(0,.25),new StackAmountKeyframe(1,.75)}};
        combined=combined with {Effects=new ClipEffects(EffectStack:new[]{animated})};
        var animatedFrame=GpuCompositePlan.Build(Seq(combined),new[]{asset}).EvaluateExport(15,rate);
        Near(animatedFrame.Layers[0].FlowControl.Y,.5,"animated shutter endpoint blend");
        Near(animatedFrame.Layers[0].FlowTiming.Z,.25,"low shutter endpoint");
        Near(animatedFrame.Layers[0].FlowControl.X,.75,"high shutter endpoint");
        var cfr=new MediaAsset{FilePath=file,Width=1920,Height=1080,HasVideo=true,DurationSeconds=2,
            FramesPerSecond=30,NominalFramesPerSecond=30,VariableFrameCadence=false,ColourInfo=colour};
        var zero=shutter with {SourceIn=0,Effects=new ClipEffects(EffectStack:new[]{effect with {Amount=0}})};
        Expect(GpuCompositePlan.Build(Seq(zero),new[]{cfr}).EvaluateExport(3,rate).Layers[0].Additional.W==0,
            "zero shutter changed ordinary preview mode");
        var padded=TimelinePreviewGraph.ForVideo(TimelinePreviewGraph.Slice(Seq(shutter with {SourceIn=0}),.5,.2));
        var nativeCache=NativeGpuPrerender.Candidate(padded);
        Expect(padded.VideoPrerollFrames==2 && nativeCache is not null && nativeCache.VideoPrerollFrames==0,
            "native shutter cache pre-roll rejected");
        var pq=new MediaColourInfo(Detected:SourceColourOverride.Rec2020Pq,BitDepth:10);
        var hdrAsset=new MediaAsset{FilePath=file,Width=1920,Height=1080,HasVideo=true,DurationSeconds=2,
            FramesPerSecond=30,NominalFramesPerSecond=30,VariableFrameCadence=false,ColourInfo=pq};
        var hdrSequence=Seq(clip with {ColourInfo=pq,SourceIn=0}) with
            {ColourSettings=new ColourManagementSettings(WorkingSpace:VideoColourSpace.Rec2020Pq)};
        var hdrPlan=GpuCompositePlan.BuildHdrMonitor(hdrSequence,new[]{hdrAsset},960,540);
        Expect(hdrPlan.NativeHdrProfile==VideoColourSpace.Rec2020Pq &&
            hdrPlan.EvaluateExport(1,rate).Layers[0].Additional.W==4,"HDR monitor lost optical flow descriptor");
        var reverseClip=clip with {SourceIn=.80123,Remap=clip.TimeRemap with {Reverse=true}};
        var reverseFrame=GpuCompositePlan.Build(Seq(reverseClip),new[]{asset}).EvaluateExport(3,rate);
        Near(reverseFrame.Times[0],.80123-.5*3/30,"fractional VFR reverse source map");
        var reverseGraph=TimeRemapFilterBuilder.Video(reverseClip,rate);
        Expect(reverseGraph.IndexOf("minterpolate",StringComparison.Ordinal)<reverseGraph.IndexOf("reverse,settb",StringComparison.Ordinal) &&
            reverseGraph.Contains("tpad=stop=4:stop_mode=clone"),"reverse resampled original VFR cadence");
        var rampReverse=reverseClip with {Remap=reverseClip.TimeRemap with
            {Points=new[]{new SpeedRampPoint(0,.5),new SpeedRampPoint(1,1)}}};
        Expect(TimeRemapFilterBuilder.Video(rampReverse,rate).Contains("while(lt(ld(3),40)"),"reverse ramp uses approximate inverse");
        var prefix=StackEffectRules.Create(StackEffectKind.Exposure) with
            {AmountKeys=new[]{new StackAmountKeyframe(0,.2),new StackAmountKeyframe(1,.8)}};
        var ordered=clip with {Effects=new ClipEffects(EffectStack:new[]{prefix,effect,
            StackEffectRules.Create(StackEffectKind.Saturation)})};
        var prefixFrame=GpuCompositePlan.Build(Seq(ordered),new[]{asset}).EvaluateExport(15,rate).Layers[0];
        Expect(prefixFrame.FlowControl.Z==3 && prefixFrame.FlowPrefixSlots[0]==1 &&
            prefixFrame.OrderedStack[0].Value.X==3 && prefixFrame.OrderedStack[1].Value.X==5,
            "upstream/downstream shutter boundary lost");
        Near(prefixFrame.FlowPrefixValues[0].Value.Y,StackEffectAutomation.Evaluate(prefix,.5-1.5/30),"upstream earliest sample value");
        Near(prefixFrame.FlowPrefixValues[64].Value.Y,StackEffectAutomation.Evaluate(prefix,.5),"upstream last sample value");
        var hdrShutter=hdrSequence with {Clips=new[]{shutter with {ColourInfo=pq,SourceIn=0}}};
        var hdrPadded=TimelinePreviewGraph.ForVideo(TimelinePreviewGraph.Slice(hdrShutter,.5,.2));
        var hdrCache=NativeGpuPrerender.HdrCandidate(hdrPadded);
        Expect(hdrPadded.VideoPrerollFrames==2 && hdrCache is not null && hdrCache.VideoPrerollFrames==0 &&
            NativeGpuExportService.FrameCount(hdrCache)==NativeGpuExportService.FrameCount(hdrPadded)+2,
            "HDR shutter cache lost padded source/output distinction");
        var software=StackEffectFilterBuilder.Video(new[]{effect},motionFlowRate:rate);
        Expect(software.Contains("minterpolate=fps=120/1") && software.Contains("maskedmerge=planes=7") && software.Contains("c3_expr=A"),"SDR motion fallback");
        Expect(StackEffectFilterBuilder.Video(new[]{effect},bitDepth:10,motionFlowRate:rate).Contains("maskedmerge=planes=7") &&
            !StackEffectFilterBuilder.Video(new[]{effect},bitDepth:10,motionFlowRate:rate).Contains("minterpolate"),
            "HDR must retain precision rather than use 8-bit minterpolate");
        Expect(!GpuOpticalFlowTiming.IsSupportedSourceRange(clip with {SourceIn=2.015},rate,asset.DurationSeconds),
            "source beyond duration admitted");
        Environment.SetEnvironmentVariable(GpuOpticalFlowTiming.OptInVariable,null);
        bool rejected=false;
        try {GpuCompositePlan.Build(Seq(shutter),new[]{asset});} catch(NotSupportedException){rejected=true;}
        Expect(rejected,"experimental shutter admitted without opt-in");
    }
    finally {Environment.SetEnvironmentVariable(GpuOpticalFlowTiming.OptInVariable,opt);File.Delete(file);}
});

Check("rendered flow witnesses preserve event boundaries and reject excess proof", () =>
{
    var witnesses=new FlowParityWitnesses();
    byte[] flags={0,1,1,3,3,1,0,4,4,0,16,16};
    for(int i=0;i<flags.Length;i++)witnesses.Observe(i,flags[i]);
    var required=witnesses.Merge(new long[]{0,11},flags.Length);
    Expect(new long[]{0,1,2,3,4,5,6,7,8,9,10,11}.All(required.Contains),
        "rendered cut, EOF or exposure boundary missing from proof");
    var excess=new FlowParityWitnesses();bool refused=false;
    try {for(int i=0;i<40;i++)excess.Observe(i,(byte)(i%2==0?0:2));}
    catch(NotSupportedException){refused=true;}
    Expect(refused,"cut witnesses silently dropped beyond bounded proof capacity");
});

Check("flow parity witnesses retain stage and exact presentation-pair identity", () =>
{
    var proof=new FlowParityWitnesses();
    for(int i=0;i<8;i++)
    {
        var packet=new byte[FlowParityWitnesses.WireBytes];
        void Cut(int stage,double lower,double upper)
        {
            var p=packet.AsSpan(stage*FlowParityWitnesses.StageBytes,FlowParityWitnesses.StageBytes);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(p,2);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(p[4..],1);
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(p[8..],BitConverter.DoubleToInt64Bits(lower));
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(p[16..],BitConverter.DoubleToInt64Bits(upper));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(p[24..],2);
        }
        if(i>=1 && i<=6)Cut(0,i<4?.1:.2,i<4?.2:.3);
        if(i>=2 && i<=5)Cut(1,.4,.5);
        proof.Observe(i,packet);
    }
    Expect(proof.Merge(Array.Empty<long>(),8).SequenceEqual(Enumerable.Range(0,8).Select(i=>(long)i)),
        "overlapping source or adjacent PTS cut identity lost");
});

Check("high precision CPU flow preserves endpoints and reconstructs translated low bits", () =>
{
    var raster=HighPrecisionOpticalFlow.Raster.From(96,96,"yuv444p10le");
    var first=new ushort[raster.Samples];var second=new ushort[raster.Samples];
    int pixels=96*96;
    var random=new Random(147);
    for(int i=0;i<pixels;i++)first[i]=(ushort)random.Next(128,896);
    for(int i=pixels;i<first.Length;i++)first[i]=513;
    for(int y=0;y<96;y++)for(int x=0;x<96;x++)
        second[y*96+x]=first[y*96+Math.Max(0,x-8)];
    Array.Fill(second,(ushort)513,pixels,second.Length-pixels);
    var result=new ushort[raster.Samples];
    var pair=new HighPrecisionOpticalFlow.Pair(first,second,raster,CancellationToken.None);
    pair.Synthesize(0,result,CancellationToken.None);
    Expect(result.SequenceEqual(first),"precision flow changed exact first frame");
    pair.Synthesize(1,result,CancellationToken.None);
    Expect(result.SequenceEqual(second),"precision flow changed exact second frame");
    pair.Synthesize(.5,result,CancellationToken.None);
    Expect(Math.Abs(result[48*96+48]-first[48*96+44])<=1 && result[pixels+48*96+48]==513,
        "precision flow did not reconstruct translated luma/chroma without eight-bit quantization");
    Array.Fill(first,(ushort)65);Array.Fill(second,(ushort)939);
    var cut=new HighPrecisionOpticalFlow.Pair(first,second,raster,CancellationToken.None);
    cut.Synthesize(.25,result,CancellationToken.None);
    Expect(result.SequenceEqual(first),"high precision flow blended across a hard cut");
    // Constant luma must not hide an isoluminant chroma cut.
    foreach(string format in new[]{"yuv444p10le","yuv420p10le","yuv422p12le"})
    {
        var chroma=HighPrecisionOpticalFlow.Raster.From(96,96,format);
        int luma=chroma.Width*chroma.Height,peak=(1<<chroma.Bits)-1;
        var a=new ushort[chroma.Samples];var b=new ushort[chroma.Samples];
        var reconstructed=new ushort[chroma.Samples];
        Array.Fill(a,(ushort)(peak/2));Array.Fill(b,(ushort)(peak/2));
        Array.Fill(a,(ushort)(peak/8),luma,chroma.ChromaWidth*chroma.ChromaHeight);
        Array.Fill(b,(ushort)(peak*7/8),luma,chroma.ChromaWidth*chroma.ChromaHeight);
        var chromaCut=new HighPrecisionOpticalFlow.Pair(a,b,chroma,CancellationToken.None);
        chromaCut.Synthesize(.25,reconstructed,CancellationToken.None);
        Expect(reconstructed.SequenceEqual(a),"precision flow blended an isoluminant cut: "+format);
        chromaCut.Synthesize(.75,reconstructed,CancellationToken.None);
        Expect(reconstructed.SequenceEqual(b),"precision flow selected the wrong chroma cut endpoint: "+format);
    }
    Expect(OpticalReversePreparation.ChunkFrames(3840,2160,8)>0 &&
        (long)(OpticalReversePreparation.ChunkFrames(3840,2160,8)+1)*3840*2160*8<=OpticalReversePreparation.ReverseMemoryBytes,
        "reverse chunk exceeds planned raster budget");
});

Check("optical preparation maps compatible YUV layouts without changing sampling", () =>
{
    foreach(var (input,expected) in new[]{
        ("nv21","yuv420p"),("nv16","yuv422p"),("yuyv422","yuv422p"),
        ("uyvy422","yuv422p"),("yvyu422","yuv422p"),("p016le","yuv420p16le"),
        ("p210le","yuv422p10le"),("p216le","yuv422p16le"),
        ("p410le","yuv444p10le"),("p416le","yuv444p16le")})
        Expect(OpticalReversePreparation.PlanarStorageFormat(input)==expected,
            "optical storage changes source depth or sampling: "+input);
    try
    {
        OpticalReversePreparation.PlanarStorageFormat("rgba");
        throw new InvalidOperationException("unsupported alpha was silently discarded");
    }
    catch(NotSupportedException) { }
});

Check("optical staging budget accounts for retained output and free disk", () =>
{
    const long GiB=1024L*1024*1024;
    Expect(OpticalReversePreparation.AvailableSpoolBudget(0,100*GiB)==64*GiB,
        "global optical staging ceiling is missing");
    Expect(OpticalReversePreparation.AvailableSpoolBudget(20*GiB,100*GiB)==44*GiB,
        "retained staging bytes were ignored");
    Expect(OpticalReversePreparation.AvailableSpoolBudget(20*GiB,2*GiB)==2*GiB-256L*1024*1024,
        "physical disk reserve was ignored");
    Expect(OpticalReversePreparation.AvailableSpoolBudget(64*GiB,100*GiB)==0 &&
        OpticalReversePreparation.AvailableSpoolBudget(0,128L*1024*1024)==0,
        "exhausted staging budget was accepted");
});

Check("tracking admission is retained until isolated worker retires", () =>
{
    var admission=new GpuWorkloadAdmission();
    using(admission.EnterNativeFrame())
        Expect(admission.TryAcquireTracking() is null,"tracking raced active native frame");
    using var tracking=admission.TryAcquireTracking()??throw new InvalidOperationException("tracking lease refused");
    Expect(!admission.NativeGpuAllowed,"tracking did not reserve exclusive native admission");
    Expect(!admission.TryInteractiveNative() && tracking.Preemption.IsCancellationRequested,
        "interactive caller did not request tracking withdrawal");
    Expect(!admission.NativeGpuAllowed,"retiring tracker released native barrier prematurely");
    tracking.Dispose();
    Expect(admission.NativeGpuAllowed,"confirmed tracking retirement did not release barrier");
});

Check("owned GPU helper retirement transfers admission after failed stop", () =>
{
    var admission=new GpuWorkloadAdmission();
    var lease=admission.TryAcquireTracking()??throw new InvalidOperationException("tracking lease refused");
    var exit=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    Task? deferred=null;
    bool disposed=false;
    async Task Reap()
    {
        await exit.Task.ConfigureAwait(false);
        disposed=true;
        lease.Dispose();
    }
    try
    {
        try
        {
            ChildProcess.RetireOwnedAsync(()=>Task.FromException(new TimeoutException("simulated stop failure")),
                ()=>{disposed=true;return Task.CompletedTask;},lease,Reap,drain=>deferred=drain)
                .GetAwaiter().GetResult();
            throw new InvalidOperationException("failed stop was swallowed");
        }
        catch(TimeoutException) { }
        Expect(deferred is not null && !deferred.IsCompleted && !disposed &&
            !admission.NativeGpuAllowed && admission.TryAcquireTracking() is null,
            "failed stop released GPU ownership before worker exit");
    }
    finally {exit.TrySetResult(true);deferred?.GetAwaiter().GetResult();lease.Dispose();}
    Expect(disposed && admission.NativeGpuAllowed,"reaped worker leaked GPU admission");

    var healthy=admission.TryAcquireTracking()??throw new InvalidOperationException("tracking lease refused after reap");
    bool healthyDisposed=false;
    ChildProcess.RetireOwnedAsync(()=>Task.CompletedTask,
        ()=>{healthyDisposed=true;return Task.CompletedTask;},healthy,
        ()=>throw new InvalidOperationException("healthy worker was reaped"),
        _=>throw new InvalidOperationException("healthy worker was deferred")).GetAwaiter().GetResult();
    Expect(healthyDisposed && admission.NativeGpuAllowed,"healthy worker did not release admission");
});

Check("native GPU export admission preserves software, HDR, professional and fractional-frame delivery", () =>
{
    var rate = SequenceFrameRate.Fps59_94;
    var clip = new RenderClip("fixture", "fixture.mp4", 0, 0,
        SequenceTimecode.SecondsAt(120, rate), 0,
        new ClipEffects(), false, false, "", Array.Empty<ClipKeyframe>(),
        VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0,
        ColourInfo: new MediaColourInfo());
    var sequence = new RenderSequence(new[] { clip }, clip.Duration,
        SequenceSettings.Default with { FrameRate = rate });
    var settings = new ExportSettings("fixture.mp4", "auto", 1920, 1080,
        8000, Mode: ExportEncoderMode.Automatic);
    bool Eligible(ExportSettings candidate) =>
        NativeGpuExportService.SupportsSettings(sequence, candidate, background: false);
    Expect(Eligible(settings), "compatible SDR export rejected");
    Expect(Eligible(settings with { Codec = ExportVideoCodec.Hevc }), "HEVC rejected");
    Expect(Eligible(settings with { Codec = ExportVideoCodec.Av1 }), "AV1 rejected");
    var availableAv1 = new[] { "h264_nvenc", "hevc_qsv", "libx264", "av1_nvenc",
        "av1_qsv", "av1_amf", "libsvtav1", "libaom-av1" }
        .Select(name => new ExportEncoder(name, name)).ToArray();
    var av1Settings = settings with { Codec = ExportVideoCodec.Av1 };
    Expect(ExportProfiles.Candidates(av1Settings, availableAv1).Select(x => x.Name)
        .SequenceEqual(new[] { "av1_nvenc", "av1_qsv", "av1_amf", "libsvtav1", "libaom-av1" }),
        "Automatic AV1 changed codecs or candidate order");
    Expect(ExportProfiles.Candidates(av1Settings with { Mode = ExportEncoderMode.HardwareOnly }, availableAv1)
        .All(x => ExportProfiles.IsGpu(x.Name)), "AV1 hardware-only selected CPU");
    Expect(ExportProfiles.Candidates(av1Settings with { Mode = ExportEncoderMode.SoftwareOnly }, availableAv1)
        .Select(x => x.Name).SequenceEqual(new[] { "libsvtav1", "libaom-av1" }), "AV1 software-only selected GPU");
    foreach (var (width, height) in new[] { (1080,1920), (1080,1080) })
        Expect(NativeGpuExportService.SupportsSettings(sequence with {
            Settings = sequence.Settings with { Width = width, Height = height }
        }, settings with { Width = width, Height = height }, false), "Canvas-matched delivery rejected");
    Expect(Eligible(settings with { AudioLayout = AudioDeliveryLayout.Surround51 }), "5.1 delivery rejected");
    foreach (var (vendor, name) in new[] { (0x10deu, "nvenc"), (0x8086u, "qsv"), (0x1002u, "amf") })
    {
        var backend = NativeExportWorker.EncoderForVendor(vendor);
        Expect(NativeExportWorker.EncoderName(backend, false) == "h264_" + name, "H.264 backend misreported");
        Expect(NativeExportWorker.EncoderName(backend, true) == "hevc_" + name, "HEVC backend misreported");
        Expect(NativeExportWorker.EncoderName(backend, ExportVideoCodec.Av1) == "av1_" + name, "AV1 backend misreported");
    }
    try
    {
        NativeExportWorker.EncoderForVendor(0x1414);
        throw new InvalidOperationException("Unknown adapter was accepted.");
    }
    catch (NotSupportedException) { }
    Expect(!Eligible(settings with { Mode = ExportEncoderMode.SoftwareOnly }), "software overridden");
    Expect(!Eligible(settings with { Mode = ExportEncoderMode.Manual }), "manual encoder overridden");
    Expect(!Eligible(settings with { TwoPass = true }), "two-pass overridden");
    Expect(!Eligible(settings with { OutputColour = VideoColourSpace.Rec2020Pq }), "HDR quantized");
    Expect(!Eligible(settings with { Format = ProfessionalExportFormat.MovProRes }), "master overridden");
    Expect(Eligible(settings with { Width = 1080, Height = 1920 }), "letterboxed portrait rejected");
    var fit = GpuDeliveryGeometry.Create(SequenceSettings.Default, 1920, 1080, 1080, 1920, CanvasFit.Fit);
    Expect(Math.Abs(fit.Layer.Z - 608f/1920) < .001 && fit.Layer.W == 1 &&
        fit.RasterWidth == 608 && fit.RasterHeight == 1080, "portrait Fit must preserve visible source rect");
    var fill = GpuDeliveryGeometry.Create(SequenceSettings.Default, 1920, 1080, 1080, 1920, CanvasFit.Fill);
    Expect(fill.Layer.Z == 1 && fill.Layer.W > 3 && fill.Layer.Y < 0 &&
        fill.RasterWidth == 1920 && fill.RasterHeight == 3414, "Fill must crop, not stretch or include decoder padding");
    var stretch = GpuDeliveryGeometry.Create(SequenceSettings.Default, 1920, 1080, 1080, 1920, CanvasFit.Stretch);
    Expect(stretch.Layer == new System.Numerics.Vector4(0,0,1,1) && stretch.RasterWidth == 1920 && stretch.RasterHeight == 1080,
        "Stretch must map only visible source to canvas");
    var letterbox = GpuDeliveryGeometry.Create(SequenceSettings.Default, 1080, 1920, 1920, 1080, CanvasFit.Fit);
    Expect(letterbox.Canvas.Z == 1 && letterbox.Canvas.W < .32 &&
        letterbox.Canvas.Y > .34 && letterbox.Layer == new System.Numerics.Vector4(0,0,1,1),
        "Output letterbox must preserve sequence aspect");
    var uhd = GpuDeliveryGeometry.Create(SequenceSettings.Default, 3840, 2160, 1080, 1920, CanvasFit.Fill);
    Expect(uhd.RasterWidth == 3840 && uhd.RasterHeight == 6826, "4K portrait Fill was incorrectly rejected");
    var near = GpuDeliveryGeometry.Create(SequenceSettings.Default, 1920, 1080, 1919, 1080, CanvasFit.Fill);
    Expect(near.RasterWidth == 1920 && near.RasterHeight == 1080, "Fill divisibility rounding must match FFmpeg");
    var odd = GpuDeliveryGeometry.Create(SequenceSettings.Default, 1920, 1080, 1000, 1002, CanvasFit.Fit);
    Expect(odd.RasterHeight == 1080 && odd.RasterWidth == 1078,
        "Fit raster must follow integral FFmpeg scaling");
    var geometryFile = Path.GetTempFileName();
    try
    {
        var mixed = sequence with { Clips = new[] { clip with { SourcePath = geometryFile } } };
        var asset = new MediaAsset { FilePath = geometryFile, Width = 1080, Height = 1920,
            HasVideo = true, DurationSeconds = 5, FramesPerSecond = rate.Value };
        var plan = GpuCompositePlan.Build(mixed, new[] { asset }, deliveryCanvas: true,
            deliveryWidth: 1920, deliveryHeight: 1080);
        Expect(plan.Layers.Single().DeliveryGeometry == fit, "Delivery plan omitted mixed source raster");
        var layer = plan.EvaluateExport(0, rate).Layers.Single();
        Expect(layer.Operation.Y == -2 && layer.Polygon5 == fit.Canvas && layer.Polygon6 == fit.Layer,
            "Worker uniforms omitted delivery rectangle");
        var header = NativeExportWorker.Header(plan.SourcePaths, 1920, 1080, "test.mp4", false,
            rate.Numerator, rate.Denominator, 8000, 120,
            geometry: plan.Layers.Select(l => l.DeliveryGeometry).ToArray());
        Expect(BitConverter.ToInt32(header, header.Length - 8) == 608 &&
            BitConverter.ToInt32(header, header.Length - 4) == 1080,
            "Export protocol omitted dedicated decoder dimensions");
        bool previewRejected = false;
        try { GpuCompositePlan.Build(mixed, new[] { asset }); }
        catch (NotSupportedException) { previewRejected = true; }
        var rotated = GpuCompositePlan.Build(mixed with { Clips = new[] { mixed.Clips[0] with {
            Effects = new ClipEffects(RotationDegrees: 15,
                EffectStack: new[] { StackEffectRules.Create(StackEffectKind.Grayscale) }) } } },
            new[] { asset }, deliveryCanvas: true, deliveryWidth: 1920, deliveryHeight: 1080);
        var uniform = rotated.EvaluateExport(0, rate).Layers.Single();
        Expect(previewRejected && uniform.Operation.Y == -2 && uniform.Polygon1.X == 1 &&
            uniform.AdvancedColour.W == 1 && uniform.OrderedStack[0].Value.X == 1,
            "Dedicated delivery raster must apply ordered effects before pixel-space rotation");
    }
    finally { File.Delete(geometryFile); }
    Expect(!NativeGpuExportService.SupportsSettings(sequence, settings, background: true),
        "background export unexpectedly opted in");
    Expect(!NativeGpuExportService.SupportsSettings(sequence with {
        DurationSeconds = sequence.DurationSeconds + .003 }, settings, false),
        "partial frame silently rounded");
    Expect(!NativeGpuExportService.SupportsSettings(sequence with {
        Clips = new[] { clip with { ColourInfo = new MediaColourInfo(BitDepth: 10) } }
    }, settings, false), "10-bit source quantized");
    Expect(NativeGpuExportService.FrameCount(sequence) == 120, "rational frame count wrong");
    Expect(NativeGpuExportService.ParityFrames(sequence).SequenceEqual(
        new long[] { 0, 1, 30, 60, 89, 118, 119 }),
        "native parity samples do not cover the complete timeline");
    var pulse=StackEffectRules.Create(StackEffectKind.Vignette) with {
        Parameter1Keys=new[]{new StackAmountKeyframe(SequenceTimecode.SecondsAt(43,rate),.2),
            new StackAmountKeyframe(SequenceTimecode.SecondsAt(46,rate),.8)} };
    var effectSamples=NativeGpuExportService.ParityFrames(sequence with { Clips=new[]{clip with {
        Effects=clip.Effects with { EffectStack=new[]{pulse} } }} });
    Expect(new long[]{42,43,44,45,46,47}.All(effectSamples.Contains),
        "native delivery proof omitted secondary effect keys");
    var maskPulse = new ClipMask("pulse", Application: MaskApplication.Effects, Track: new[] {
        new MaskTrackPoint(SequenceTimecode.SecondsAt(43,rate), .3, .5),
        new MaskTrackPoint(SequenceTimecode.SecondsAt(46,rate), .7, .5) });
    var maskSamples = NativeGpuExportService.ParityFrames(sequence with { Clips = new[] { clip with {
        Effects = new ClipEffects(Masks: new[] { maskPulse }) } } });
    Expect(new long[]{42,43,44,45,46,47}.All(maskSamples.Contains),
        "native delivery proof omitted visibility/effects mask tracking keys");
    // Hundreds of smooth tracking points no longer exhaust the proof
    // budget, but one brief non-linear excursion must remain sampled.
    var dense = maskPulse with { Track = Enumerable.Range(0,120)
        .Select(i=>new MaskTrackPoint(SequenceTimecode.SecondsAt(i,rate),
            .2+.005*i+(i==47?.12:0),.5)).ToArray() };
    var denseScene=sequence with { Clips = new[]{clip with {
        Effects=new ClipEffects(Masks:new[]{dense}) } } };
    var denseSamples=NativeGpuExportService.ParityFrames(denseScene,3840,2160);
    Expect(denseSamples.Length<=NativeGpuExportService.MaximumParitySamples &&
        new long[]{46,47,48}.All(denseSamples.Contains),
        "Dense tracking proof lost a brief excursion or exceeded its budget");
    Expect(denseSamples.SequenceEqual(NativeGpuExportService.ParityFrames(denseScene,3840,2160)),
        "Adaptive mask parity is nondeterministic");
    var jagged=dense with { Track=Enumerable.Range(0,120)
        .Select(i=>new MaskTrackPoint(SequenceTimecode.SecondsAt(i,rate), i%2==0?.2:.8,.5)).ToArray() };
    bool denseRejected=false;
    try { NativeGpuExportService.ParityFrames(denseScene with { Clips=new[]{clip with {
        Effects=new ClipEffects(Masks:new[]{jagged}) } } }); }
    catch(NotSupportedException){denseRejected=true;}
    Expect(denseRejected,"Unrepresentable dense tracking silently dropped proof boundaries");
    var quad = new[]{new MaskVertex(.2,.2),new MaskVertex(.6,.2),
        new MaskVertex(.6,.6),new MaskVertex(.2,.6)};
    var contour = new ClipMask("generated-contour", ClipMaskShape.Polygon,
        PolygonVertices: quad, PolygonKeys: Enumerable.Range(0,120)
            .Select(i=>new MaskPolygonKey(SequenceTimecode.SecondsAt(i,rate),
                quad.Select((v,k)=>v with { X = v.X+.001*i,
                    OutY = i==47 && k==0 ? .15 : 0 }).ToArray(),Generated:true)).ToArray());
    var contourSamples=NativeGpuExportService.ParityFrames(sequence with { Clips=new[]{clip with {
        Effects=new ClipEffects(Masks:new[]{contour}) } } },3840,2160);
    Expect(contourSamples.Length<=32 && new long[]{46,47,48}.All(contourSamples.Contains),
        "Generated contour handle excursion was lost");
    var trimmedDense=clip with { MaskLocalStart=SequenceTimecode.SecondsAt(30,rate),
        Duration=SequenceTimecode.SecondsAt(80,rate), Effects=new ClipEffects(Masks:new[]{dense}) };
    var trimmedSamples=NativeGpuExportService.ParityFrames(sequence with {
        Clips=new[]{trimmedDense},DurationSeconds=trimmedDense.Duration },3840,2160);
    Expect(new long[]{16,17,18}.All(trimmedSamples.Contains),"Dense mask proof ignored clip-local trim offset");
    Expect(NativeGpuExportService.ParityFrames(sequence with {
        DurationSeconds = SequenceTimecode.SecondsAt(1, rate),
        Clips = new[] { clip with { Duration = SequenceTimecode.SecondsAt(1, rate) } }
    }).SequenceEqual(new long[] { 0 }), "one-frame sample duplicated");
    foreach (var bad in new[] {
        clip with { Start = .003 },
        clip with { SourceIn = .003 },
        clip with { Duration = clip.Duration - .003 },
        clip with { VideoFadeIn = .25 },
        clip with { SoftwareEffectStack = Array.Empty<StackEffect>() },
        clip with { SoftwareEffectTimeOffset = .25 } })
        Expect(!NativeGpuExportService.SupportsSettings(
            sequence with { Clips = new[] { bad } }, settings, false),
            "unsupported timing or software override was accepted");
    var late = clip with {
        Start = SequenceTimecode.SecondsAt(300, rate),
        Duration = SequenceTimecode.SecondsAt(60, rate),
        Keyframes = new[] { new ClipKeyframe(ClipKeyframeProperty.Zoom,
            SequenceTimecode.SecondsAt(20, rate), 1.2) }
    };
    var lateScene = sequence with {
        DurationSeconds = SequenceTimecode.SecondsAt(400, rate),
        Clips = new[] { clip, late }
    };
    var lateSamples = NativeGpuExportService.ParityFrames(lateScene);
    Expect(new long[] { 299, 300, 301, 319, 320, 321, 359, 360, 361, 399 }
        .All(lateSamples.Contains), "late cuts/keyframes/final frame were not validated");
    try
    {
        NativeGpuExportService.ParityFrames(lateScene with {
            Clips = Enumerable.Range(0, 12).Select(i => clip with {
                Start = SequenceTimecode.SecondsAt(i * 30, rate),
                Duration = SequenceTimecode.SecondsAt(10, rate)
            }).ToArray()
        });
        throw new InvalidOperationException("Over-budget parity plan was accepted.");
    }
    catch (NotSupportedException) { }
    var inputs = new ProcessStartInfo();
    Expect(TimelineRenderService.AppendExportInputs(inputs, sequence) == 1 &&
        inputs.ArgumentList.Contains("fixture.mp4"), "production input numbering changed");
});

Check("native delivery validator fails closed on wrong timing, colour, streams or frame count", () =>
{
    var rate = SequenceFrameRate.Fps29_97;
    var settings = new ExportSettings("fixture.mp4", "auto", 1920, 1080, 8000,
        Mode: ExportEncoderMode.Automatic);
    const string valid = """
        {"streams":[{"codec_type":"video","codec_name":"h264","width":1920,"height":1080,
        "pix_fmt":"yuv420p","avg_frame_rate":"30000/1001","nb_frames":"300","start_time":"0.000000",
        "duration":"10.010000","color_range":"tv","color_space":"bt709","color_transfer":"bt709",
        "color_primaries":"bt709"},{"codec_type":"audio","codec_name":"aac","sample_rate":"48000","channels":2,"start_time":"0.000000","duration":"10.010000"}]}
        """;
    NativeGpuExportService.ValidateMetadata(valid, settings, rate, 300, true);
    NativeGpuExportService.ValidateMetadata(valid.Replace("h264", "av1"),
        settings with { Codec = ExportVideoCodec.Av1 }, rate, 300, true);
    var surroundSettings = settings with { AudioLayout = AudioDeliveryLayout.Surround51 };
    NativeGpuExportService.ValidateMetadata(valid.Replace("\"channels\":2", "\"channels\":6,\"channel_layout\":\"5.1\""),
        surroundSettings, rate, 300, true);
    try
    {
        NativeGpuExportService.ValidateMetadata(valid, surroundSettings, rate, 300, true);
        throw new Exception("Stereo accepted as 5.1");
    }
    catch (InvalidOperationException) { }
    void Reject(string bad, bool audio = true)
    {
        try { NativeGpuExportService.ValidateMetadata(bad, settings, rate, 300, audio); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Invalid native delivery metadata was accepted.");
    }
    Reject(valid.Replace("\"300\"", "\"299\""));
    Reject(valid.Replace("30000/1001", "30/1"));
    Reject(valid.Replace("10.010000", "10.000000"));
    Reject(valid.Replace("yuv420p", "yuv420p10le"));
    Reject(valid.Replace("bt709", "bt2020"));
    Reject(valid.Replace("\"tv\"", "\"pc\""));
    Reject(valid.Replace("\"48000\"", "\"44100\""));
    Reject(valid.Replace("\"channels\":2,\"start_time\":\"0.000000\"", "\"channels\":2,\"start_time\":\"0.200000\""));
    Reject(valid.Replace("\"channels\":2,\"start_time\":\"0.000000\",\"duration\":\"10.010000\"", "\"channels\":2,\"start_time\":\"0.000000\",\"duration\":\"11.010000\""));
    var shortAudio = valid.Replace("\"channels\":2,\"start_time\":\"0.000000\",\"duration\":\"10.010000\"",
        "\"channels\":2,\"start_time\":\"0.000000\",\"duration\":\"5.000000\"");
    Reject(shortAudio);
    NativeGpuExportService.ValidateMetadata(shortAudio, settings, rate, 300, true, expectedAudioSamples: 240000);
    bool truncatedRejected = false;
    try { NativeGpuExportService.ValidateMetadata(shortAudio, settings, rate, 300, true, expectedAudioSamples: 384000); }
    catch (InvalidOperationException) { truncatedRejected = true; }
    Expect(truncatedRejected, "Truncated short audio programme passed validation");
    Reject(valid, audio: false);
    var hdrSettings=settings with { Codec=ExportVideoCodec.Hevc, OutputColour=VideoColourSpace.Rec2020Pq };
    var hdr=valid.Replace("h264","hevc").Replace("yuv420p","yuv420p10le")
        .Replace("\"width\":1920", "\"profile\":\"Main 10\",\"chroma_location\":\"left\",\"width\":1920")
        .Replace("\"color_space\":\"bt709\"","\"color_space\":\"bt2020nc\"")
        .Replace("\"color_transfer\":\"bt709\"","\"color_transfer\":\"smpte2084\"")
        .Replace("\"color_primaries\":\"bt709\"","\"color_primaries\":\"bt2020\"");
    NativeGpuExportService.ValidateMetadata(hdr,hdrSettings,rate,300,true);
    foreach(var bad in new[]{hdr.Replace("Main 10","Main"),hdr.Replace("\"left\"","\"center\""),
        hdr.Replace("smpte2084","bt709"),hdr.Replace("yuv420p10le","yuv420p")})
    {
        bool rejected=false;
        try { NativeGpuExportService.ValidateMetadata(bad,hdrSettings,rate,300,true); }
        catch(InvalidOperationException) { rejected=true; }
        Expect(rejected,"HDR delivery with wrong profile, siting or transfer was accepted");
    }
});

Check("isolated native worker protocol is bounded, preserves uniforms and rejects bad handshakes", () =>
{
    var times = new[] { -1d, 1.25d };
    var uniforms = new[] {
        new GpuLayerConstants { Transform = new System.Numerics.Vector4(1, 2, 3, 4) },
        new GpuLayerConstants { Operation = new System.Numerics.Vector4(5, 6, 7, 8) }
    };
    var packet = NativeExportWorker.Frame(times, uniforms);
    Expect(packet.Length == 2 * (sizeof(double) + GpuLayerConstants.AbiBytes)+sizeof(int), "worker frame protocol size changed");
    var decodedTimes = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, double>(
        packet.AsSpan(0, 2 * sizeof(double)));
    var decodedLayers = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, GpuLayerConstants>(
        packet.AsSpan(2 * sizeof(double),2*GpuLayerConstants.AbiBytes));
    Expect(decodedTimes[0] == -1 && decodedTimes[1] == 1.25 &&
        decodedLayers[0].Transform.W == 4 && decodedLayers[1].Operation.X == 5,
        "worker frame serialization changed");
    var info = NativeExportWorker.CreateStartInfo();
    Expect(info.RedirectStandardInput && info.RedirectStandardOutput &&
        info.RedirectStandardError && info.ArgumentList.Last() == NativeExportWorker.Argument,
        "worker not launched with isolated redirected handles");
    using var child = Process.Start(info) ?? throw new InvalidOperationException("Worker could not start.");
    try
    {
        child.StandardInput.BaseStream.Write(new byte[] { 0, 0, 0, 0 });
        child.StandardInput.Close();
        if (!child.WaitForExit(10000))
            throw new TimeoutException("Malformed native worker handshake hung.");
        Expect(child.ExitCode != 0, "worker accepted an invalid handshake");
    }
    finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
});

Check("global resource admission prioritises visible work, cancels waiters and returns leases", () =>
{
    var manager = new GlobalResourceManager(3, 3);
    using var first = manager.AcquireAsync(GlobalResourceManager.Priority.Visible, 3, 3,
        CancellationToken.None).GetAwaiter().GetResult();
    using var cancellation = new CancellationTokenSource();
    var cancelled = manager.AcquireAsync(GlobalResourceManager.Priority.Idle, 1, 1,
        cancellation.Token);
    var low = manager.AcquireAsync(GlobalResourceManager.Priority.Low, 1, 1,
        CancellationToken.None);
    var visible = manager.AcquireAsync(GlobalResourceManager.Priority.Visible, 3, 3,
        CancellationToken.None);
    Expect(!low.IsCompleted && !visible.IsCompleted, "budget exceeded");
    cancellation.Cancel();
    try { cancelled.GetAwaiter().GetResult(); throw new Exception("cancel ignored"); }
    catch (OperationCanceledException) { }
    first.Dispose();
    using (visible.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult())
        Expect(!low.IsCompleted, "lower priority bypassed visible request");
    using (low.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult())
        Expect(manager.GetSnapshot().Active == 1, "incorrect lease count");
    Expect(manager.GetSnapshot().CpuInUse == 0 && manager.GetSnapshot().DiskInUse == 0 &&
        manager.GetSnapshot().Waiting == 0, "resource leak");
});

Check("long normal work leaves a visible slot even on the minimum budget", () =>
{
    var manager = new GlobalResourceManager(3, 3);
    using var first = manager.AcquireAsync(GlobalResourceManager.Priority.Normal, 2, 2,
        CancellationToken.None).GetAwaiter().GetResult();
    using var stop = new CancellationTokenSource();
    var second = manager.AcquireAsync(GlobalResourceManager.Priority.Normal, 1, 1, stop.Token);
    Expect(!second.IsCompleted, "normal work consumed visible reserve");
    using (manager.AcquireAsync(GlobalResourceManager.Priority.Visible, 1, 1,
        CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult())
        Expect(manager.GetSnapshot().Active == 2, "visible work blocked by long normal job");
    stop.Cancel();
    try { second.GetAwaiter().GetResult(); throw new Exception("cancel ignored"); }
    catch (OperationCanceledException) { }
    first.Dispose();
    Expect(manager.GetSnapshot().Active == 0 && manager.GetSnapshot().Waiting == 0,
        "minimum-budget leases leaked");
});

Check("visible work does not consume the non-visible budget and normal jobs cannot starve", () =>
{
    long clock = 0;
    var manager = new GlobalResourceManager(3, 3, () => Interlocked.Read(ref clock));
    using var first = manager.AcquireAsync(GlobalResourceManager.Priority.Visible, 1, 1,
        CancellationToken.None).GetAwaiter().GetResult();
    using (manager.AcquireAsync(GlobalResourceManager.Priority.Normal, 2, 2,
        CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult())
        Expect(manager.GetSnapshot().CpuInUse == 3, "visible reserve charged twice");
    using var second = manager.AcquireAsync(GlobalResourceManager.Priority.Visible, 1, 1,
        CancellationToken.None).GetAwaiter().GetResult();
    var normal = manager.AcquireAsync(GlobalResourceManager.Priority.Normal, 2, 2,
        CancellationToken.None);
    Expect(!normal.IsCompleted, "normal admitted beyond total capacity");
    Interlocked.Exchange(ref clock, 3 * Stopwatch.Frequency);
    var visible = manager.AcquireAsync(GlobalResourceManager.Priority.Visible, 1, 1,
        CancellationToken.None);
    Expect(!visible.IsCompleted, "aged normal job was bypassed");
    second.Dispose();
    using (normal.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult())
        Expect(!visible.IsCompleted, "new visible work exceeded capacity");
    using (visible.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult())
        Expect(manager.GetSnapshot().Active == 2, "visible work did not resume");
    first.Dispose();
    Expect(manager.GetSnapshot().Active == 0 && manager.GetSnapshot().Waiting == 0,
        "aged queue leaked");
});

Check("resource manager dispatches and cancels named jobs without polling waiters", () =>
{
    var manager = new GlobalResourceManager(6, 3);
    manager.ApplyPressure(true, true, true);
    using var normal = manager.AcquireAsync(GlobalResourceManager.Priority.Normal, 2, 2,
        CancellationToken.None, "normal").GetAwaiter().GetResult();
    var low = manager.AcquireAsync(GlobalResourceManager.Priority.Low, 1, 1,
        CancellationToken.None, "low");
    var jobs = manager.GetJobs();
    Expect(jobs.Count == 2 && jobs.Any(j => j.Name == "normal" && j.Active),
        "job registry missing active job");
    Expect(manager.GetSnapshot().CpuLimit == 3 && manager.GetSnapshot().DiskLimit == 2 &&
        !low.IsCompleted, "pressure not applied");
    using (manager.AcquireAsync(GlobalResourceManager.Priority.Visible, 1, 1,
        CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult())
        Expect(manager.GetSnapshot().Active == 2, "pressure removed visible reserve");
    Expect(manager.Cancel(jobs.Single(j => j.Name == "low").Id), "queued cancel failed");
    try { low.GetAwaiter().GetResult(); throw new Exception("cancel ignored"); }
    catch (OperationCanceledException) { }
    Expect(manager.Cancel(jobs.Single(j => j.Name == "normal").Id) &&
        normal.Token.IsCancellationRequested, "active cancellation not propagated");
    Expect(manager.GetSnapshot().Active == 1, "cancel released live work too soon");
    normal.Dispose();
    manager.ApplyPressure(false, false, false);
    using var resumed = manager.AcquireAsync(GlobalResourceManager.Priority.Low, 2, 2,
        CancellationToken.None).GetAwaiter().GetResult();
    Expect(manager.GetSnapshot().CpuLimit == 6, "capacity did not recover");
});

Check("scheduled helper launch failure and awaited disposal release admission", () =>
{
    var manager = new GlobalResourceManager(3, 3);
    var missing = new ProcessStartInfo { FileName = Path.Combine(Path.GetTempPath(),
        "crypticvideo-missing-" + Guid.NewGuid().ToString("N")) };
    try
    {
        ChildProcess.StartScheduledAsync(missing, "missing test helper", CancellationToken.None,
            GlobalResourceManager.Priority.Normal, cpu: 2, disk: 2, manager: manager)
            .GetAwaiter().GetResult();
        throw new Exception("missing process unexpectedly started");
    }
    catch (System.ComponentModel.Win32Exception) { }
    Expect(manager.GetSnapshot().Active == 0, "failed start leaked admission");
    var info = new ProcessStartInfo { FileName = OperatingSystem.IsWindows() ?
        Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh" };
    foreach (var argument in OperatingSystem.IsWindows() ?
        new[] { "/d", "/c", "exit", "0" } : new[] { "-c", "exit 0" })
        info.ArgumentList.Add(argument);
    var child = ChildProcess.StartScheduledAsync(info, "test helper", CancellationToken.None,
        GlobalResourceManager.Priority.Normal, cpu: 2, disk: 2, manager: manager)
        .GetAwaiter().GetResult();
    Expect(manager.GetSnapshot().Active == 1, "child not charged");
    child.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
    child.DisposeAsync().AsTask().GetAwaiter().GetResult();
    Expect(manager.GetSnapshot().Active == 0 && manager.GetSnapshot().CpuInUse == 0,
        "awaited disposal did not release exactly once");
});

Check("scheduled helper watchdog and monitor cancellation stop a real helper", () =>
{
    var manager = new GlobalResourceManager(3, 3);
    ProcessStartInfo Slow()
    {
        var info = new ProcessStartInfo { FileName = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh" };
        foreach (var arg in OperatingSystem.IsWindows()
            ? new[] { "/d", "/c", "ping", "-n", "30", "127.0.0.1" }
            : new[] { "-c", "sleep 30" }) info.ArgumentList.Add(arg);
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        return info;
    }
    void Run(bool monitor)
    {
        var child = ChildProcess.StartScheduledAsync(Slow(), "slow helper",
            CancellationToken.None, GlobalResourceManager.Priority.Normal,
            manager: manager, executionLimit: monitor ? TimeSpan.FromSeconds(30) :
                TimeSpan.FromMilliseconds(200)).GetAwaiter().GetResult();
        try
        {
            if (monitor)
                Expect(manager.Cancel(manager.GetJobs().Single().Id), "monitor cancel failed");
            try
            {
                child.WaitAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                throw new Exception("cancelled helper reported success");
            }
            catch (OperationCanceledException) { }
        }
        finally { child.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult(); }
        Expect(manager.GetSnapshot().Active == 0, "stopped helper leaked admission");
    }
    Run(false);
    Run(true);
});

Check("idle proxy project resets do not retain cancellation generations", () =>
{
    using var proxies = new ProxyMediaService();
    for (var i = 0; i < 100; i++) proxies.ResetProject();
    Expect(proxies.RetiringGenerationCount == 0, "idle proxy generations accumulated");
});

Check("global resource admission reserves interactive headroom", () =>
{
    long clock = 0;
    var manager = new GlobalResourceManager(4, 3, () => Interlocked.Read(ref clock));
    manager.ObserveInteractive();
    using var cancellation = new CancellationTokenSource();
    var low = manager.AcquireAsync(GlobalResourceManager.Priority.Low, 2, 2,
        cancellation.Token);
    Expect(!low.IsCompleted, "speculative work started during interaction");
    using (manager.AcquireAsync(GlobalResourceManager.Priority.Visible, 1, 1,
        CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult())
        Expect(!low.IsCompleted, "background bypassed interactive window");
    cancellation.Cancel();
    try { low.GetAwaiter().GetResult(); throw new Exception("cancel ignored"); }
    catch (OperationCanceledException) { }
    Expect(manager.GetSnapshot().Waiting == 0, "cancelled request leaked");
});

Check("audio graph admission bounds overlapping work and releases cancellation", () =>
{
    var budget = new AudioGraphAdmission(12);
    using var primary = budget.AcquirePrimaryAsync(8, CancellationToken.None).GetAwaiter().GetResult();
    Expect(budget.TryAcquireReplacement(5, false) is null, "oversized overlap admitted");
    Expect(budget.TryAcquireReplacement(4, true) is null, "speculation under pressure admitted");
    using var replacement = budget.TryAcquireReplacement(4, false)!;
    Expect(replacement is not null && budget.Snapshot.Graphs == 2, "valid overlap rejected");
    using var cancel = new CancellationTokenSource();
    var waiting = budget.AcquirePrimaryAsync(6, cancel.Token);
    Expect(!waiting.IsCompleted && budget.Snapshot.WaitingPrimary == 1, "primary bypassed capacity");
    cancel.Cancel();
    try { waiting.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
    Expect(budget.Snapshot.WaitingPrimary == 0, "cancelled admission stranded");
    replacement!.Dispose();
    primary.Dispose();
    Expect(budget.Snapshot.Graphs == 0 && budget.Snapshot.Cost == 0, "resource lease leaked");
});

Check("managed output limiter prefetches and flushes short graph without moving sample positions", () =>
{
    var clip = new RenderClip("audio", "fixture.wav", 3, 0, 1, 0,
        new ClipEffects(), true, true, "", Array.Empty<ClipKeyframe>(),
        VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0);
    var seq = new RenderSequence(new[] { clip }, 1, SequenceSettings.Default,
        Enumerable.Range(0, 5).Select(_ => new AudioTrackSettings()).ToArray(),
        new MasterAudioSettings(LimiterEnabled: true, LimiterCeilingDb: -6));
    var mix = RealtimeAudioMix.TryCreate(seq)!;
    var pcm = new NAudio.Wave.BufferedWaveProvider(NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48000, 2))
        { ReadFully = false };
    var input = new byte[160 * 8];
    System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(input.AsSpan(79 * 8, 4), 2f);
    pcm.AddSamples(input, 0, input.Length);
    var provider = new RealtimeAudioOutputProvider(new[] { pcm }, mix, 0, 160 / 48000d);
    var result = new byte[200 * 4];
    provider.Read(result, 0, 17 * 4);
    provider.Read(result, 17 * 4, 183 * 4);
    Expect(Math.Abs(BitConverter.ToInt16(result, 79 * 4) - 16423) <= 2,
        "lookahead moved or truncated the impulse");
    Expect(result.Skip(160 * 4).All(b => b == 0) && provider.UnderrunFrames == 0 &&
        pcm.BufferedBytes == 0, "limiter tail read beyond available samples");
});

Check("managed lookahead limiter preserves sample order, peak ceiling and tail", () =>
{
    var limiter = new RealtimeAudioDsp.LookaheadLimiter();
    var samples = new List<double>();
    for (var i = 0; i < 1000 + RealtimeAudioDsp.LookaheadLimiter.Frames; i++)
    {
        var sample = i == 500 ? 2d : i < 1000 ? .2 : 0;
        if (limiter.Push(sample, sample * .5, true, .8, out var l, out var r))
        {
            Expect(Math.Abs(l) <= .800001 && Math.Abs(r - l * .5) < .000001, "ceiling/stereo link violated");
            samples.Add(l);
        }
    }
    Expect(samples.Count == 1000 && Math.Abs(samples[500] - .8) < .000001,
        "limiter shifted peak or output length");
    Expect(samples[499] < .2, "limiter did not anticipate next peak");
});

Check("managed compressor matches FFmpeg reference stereo RMS step response", () =>
{
    var channel = new RealtimeAudioDsp.Channel();
    channel.Set(RealtimeAudioDsp.Strip.From(new AudioTrackSettings(
        CompressorEnabled: true, CompressorThresholdDb: -18, CompressorRatio: 4)));
    for (var i = 0; i < 48000; i++)
    {
        double l = i < 12000 ? .03 : .6;
        double r = i < 12000 ? .03 : .2;
        channel.Process(ref l, ref r);
        if (i == 12100) Expect(Math.Abs(l - .37464777) < .00001, "attack response differs");
        if (i == 24000) Expect(Math.Abs(l - .2521194) < .00001, "steady RMS response differs");
    }
});

Check("audio graph handoff is sample exact and retires the old source", () =>
{
    AudioGraphLease Lease(short sample, int frames)
    {
        var pcm = new NAudio.Wave.BufferedWaveProvider(new NAudio.Wave.WaveFormat(48000, 16, 2))
            { ReadFully = false };
        var bytes = new byte[frames * 4];
        for (var i = 0; i < bytes.Length; i += 2)
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i, 2), sample);
        pcm.AddSamples(bytes, 0, bytes.Length);
        var output = new RealtimeAudioOutputProvider(new[] { pcm }, null, 0, frames / 48000d);
        return new AudioGraphLease(output, new[] { pcm }, null, null,
            new CancellationTokenSource(), Task.CompletedTask, true);
    }
    var a = Lease(1000, 1000);
    var b = Lease(3000, 1000);
    var source = new AudioSwitchProvider(a);
    Expect(source.TrySchedule(b, 100, 0), "valid sample boundary rejected");
    var result = new byte[500 * 4];
    source.Read(result, 0, result.Length);
    short Sample(int i) => BitConverter.ToInt16(result, i * 4);
    Expect(Sample(99) == 1000 && Sample(100) > 1000 && Sample(339) == 3000 &&
        Sample(340) == 3000 && source.SubmittedFrames == 500,
        "handoff shifted samples or failed crossfade");
    Expect(ReferenceEquals(source.Active, b) && ReferenceEquals(source.TakeRetired(), a) &&
        source.UnderrunFrames == 0, "handoff lease not retired");
    a.RetireAsync().GetAwaiter().GetResult();
    b.RetireAsync().GetAwaiter().GetResult();
});

Check("large track automation envelopes use a bounded expression depth", () =>
{
    var points = Enumerable.Range(0, 1024)
        .Select(i => new AudioAutomationPoint(i * .1, -i % 12)).ToArray();
    var filters = AudioMixerFilterBuilder.TrackFilters(new AudioTrackSettings(GainAutomation: points));
    var depth = 0;
    var maxDepth = 0;
    foreach (var ch in filters)
    {
        if (ch == '(') maxDepth = Math.Max(maxDepth, ++depth);
        else if (ch == ')') depth--;
    }
    Expect(depth == 0 && maxDepth < 20, "automation parser nesting is unbounded");
});

Check("spectral denoise preserves programme sample range and automation clock", () =>
{
    var filter = AudioMixerFilterBuilder.TrackFilters(new AudioTrackSettings(NoiseReductionEnabled: true));
    Expect(filter.Contains("apad=pad_len=1200,afftdn=") &&
        filter.Contains("atrim=start_sample=1200,asetpts=PTS-STARTPTS"),
        "denoise introduces uncorrected sample delay");
});

Check("persistent reference filter scripts preserve graph labels and avoid command-line limits", () =>
{
    var longFilter = string.Join(",", Enumerable.Repeat("volume=1", 5000));
    var simple = Vst3RealtimePreview.StageFilterGraph(longFilter, "anull", false);
    Expect(simple.Length > 32767 && simple.StartsWith("[0:a]") && simple.EndsWith("[vstout]"),
        "long stage graph was truncated or lost its output label");
    var complex = Vst3RealtimePreview.StageFilterGraph("[0:a]anull[aout]", "anull", true);
    Expect(complex == "[0:a]anull[aout];[aout]anull[vstout]", "complex stage labels changed");
});

Check("bounded trim loop repeats PCM without gaps or resetting sample phase", () =>
{
    var pcm = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };
    var source = new LoopPcmProvider(pcm);
    var first = new byte[17];
    var next = new byte[51];
    source.Read(first, 0, first.Length);
    source.Read(next, 2, 47);
    var result = first.Concat(next.Skip(2).Take(47)).ToArray();
    Expect(result.SequenceEqual(Enumerable.Range(0, 64).Select(i => pcm[i % pcm.Length])),
        "loop lost samples at buffer boundary");
    Expect(LoopPcmProvider.Frames(1.001, 2.002) == 48048, "fractional-frame loop length drift");
});

Check("VST3 live latency mapping retains sample count and rejects unrecoverable gaps", () =>
{
    var map = new Vst3AdaptiveDelay(1024, 128);
    var block = new byte[512 * 8];
    var first = map.Map(block, 128);
    Expect(first.Length == 384 * 8, "initial compensation differs");
    var second = map.Map(block, 192);
    Expect(second.Length == 448 * 8, "overlapping wet history duplicated");
    var final = map.Map(new byte[192 * 8], 128);
    Expect(final.Length == 192 * 8 && map.Remaining == 0, "short gap shifted programme length");
    var bad = new Vst3AdaptiveDelay(2048, 512);
    bad.Map(block, 512);
    var rejected = false;
    try { bad.Map(block, 0); }
    catch (Vst3LatencyChangedException) { rejected = true; }
    Expect(rejected, "unrecoverable wet history accepted");
});

Check("VST3 parameter deltas ignore unchanged lanes and include removal", () =>
{
    var effect = new Vst3EffectInstance("a", "fake.vst3", new string('0', 32), "fake",
        Parameters: new[] { new Vst3ParameterSetting(1, .5) });
    var old = new[] { effect, effect with { Id = "b" } };
    var next = new[] { effect with { Parameters = effect.Parameters!.ToArray() },
        old[1] with { Parameters = null } };
    var changes = Vst3StreamingProtocol.Deltas(old, next);
    Expect(changes.Length == 1 && changes[0].Index == 1 && changes[0].Settings.Length == 0,
        "unrelated settings resent or removal ignored");
});

Check("VST3 startup latency is negotiated after queued controller changes", () =>
{
    var blocks = 0;
    Vst3StreamingProtocol.SettleInitialLatency(
        () => new[] { 0, blocks == 0 ? 0 : 1024 },
        () => blocks++);
    Expect(blocks == 3, "latency was negotiated before the processor applied its initial state");
    var rejected = false;
    try
    {
        Vst3StreamingProtocol.SettleInitialLatency(() => new[] { 0, blocks }, () => blocks++);
    }
    catch (InvalidOperationException) { rejected = true; }
    Expect(rejected, "unstable initial latency accepted");
});

Check("VST3 streaming delay compensation: serial and parallel chains", () =>
{
    var prefix = Vst3StreamingProtocol.PrefixLatencies(new long[] { 333, 700 });
    Expect(prefix.SequenceEqual(new[] { 0, 333, 1033 }), "incorrect serial latency");
    Near(Vst3StreamingProtocol.AutomationTime(12, 48000, 4800), 12.9,
        "downstream automation clock ignored upstream delay");
    foreach (var delay in new[] { 0, 1, 511, 512, 1033, 4800 })
    foreach (var length in new[] { 1, 17, 511, 512, 513, 1200 })
    {
        var plan = new Vst3DelayCompensation(length, delay);
        var result = new List<int>();
        var consumed = 0;
        void Process(int count)
        {
            var keep = plan.Take(count);
            for (var i = 0; i < keep.Count; i++)
                result.Add(consumed + keep.Offset + i - delay);
            consumed += count;
        }
        while (consumed < length) Process(Math.Min(512, length - consumed));
        while (plan.FlushFrames > 0) Process(plan.FlushFrames);
        Expect(result.SequenceEqual(Enumerable.Range(0, length)),
            $"compensation shifted or lost frames: {length}/{delay}");
        Expect(consumed == length + delay, "unnecessary/missing latency flush");
    }
    var invalid = false;
    try { Vst3StreamingProtocol.PrefixLatencies(new long[] { 480000, 1 }); }
    catch (InvalidDataException) { invalid = true; }
    Expect(invalid, "unbounded chain latency accepted");

    var effect = new Vst3EffectInstance("id", "fixture.vst3",
        new string('0', 32), "Test");
    var clip = new RenderClip("audio", "fixture.wav", 3, 0, 10, 0,
        new ClipEffects(), true, true, "", Array.Empty<ClipKeyframe>(),
        VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0,
        Vst3Effects: new[] { effect });
    var strips = Enumerable.Range(0, 5).Select(_ => new AudioTrackSettings()).ToArray();
    var sequence = new RenderSequence(new[] { clip }, 10, SequenceSettings.Default,
        strips, new MasterAudioSettings());
    Expect(Vst3RealtimePreview.CanStream(sequence), "clip chain rejected with default limiter");
    Near(Vst3RealtimePreview.WarmStart(sequence, 3), 2, "seek warmup not bounded");
    Near(Vst3RealtimePreview.WarmStart(sequence, .2), 0, "warmup crossed timeline start");
    var changed = sequence with { Clips = new[] { clip with
        { Vst3Effects = new[] { effect with { StateBase64 = "AA==" } } } } };
    Expect(Vst3RealtimePreview.Identity(sequence) != Vst3RealtimePreview.Identity(changed),
        "plugin state missing from live identity");
    var live = Vst3LiveControls.TryCreate(sequence)!;
    var parameters = sequence with { Clips = new[] { clip with
        { Vst3Effects = new[] { effect with { Parameters = new[] { new Vst3ParameterSetting(3, .7) } } } } } };
    var update = Vst3LiveControls.TryCreate(parameters)!;
    Expect(live.CompatibleWith(update), "parameter edit rebuilt plugin chain");
    Expect(!live.CompatibleWith(Vst3LiveControls.TryCreate(changed)!), "preset edit retained native chain");
    live.Publish(update);
    Near(live.Chain(Vst3LiveControls.ClipKey(clip))![0].Parameters![0].Value, .7,
        "parameter update did not reach retained chain");
    strips[3] = strips[3] with { DuckingEnabled = true };
    Expect(Vst3RealtimePreview.CanStream(sequence), "staged ducking rejected");
    Expect(Vst3RealtimePreview.DuckGraph(strips[3]).Contains("sidechaincompress="),
        "staged graph lost reference ducking");
    var nestedClip = clip with { ClipId = "nested", Vst3Effects = null, NestedSequence = sequence };
    var nested = sequence with { Clips = new[] { nestedClip }, AudioTracks = null };
    Expect(Vst3RealtimePreview.CanStream(nested), "aligned nested VST chain rejected");
    Expect(Vst3LiveControls.TryCreate(nested)?.Chain("nested:nested/" +
        Vst3LiveControls.ClipKey(clip))?.Length == 1, "nested chain scope lost");
    var masterOnly = sequence with { Clips = new[] { clip with { Vst3Effects = null } },
        MasterAudio = new MasterAudioSettings(Vst3Effects: new[] { effect }) };
    Expect(Vst3RealtimePreview.CanStream(masterOnly), "master-only streaming should preserve ducking");
});

Check("managed seek history matches uninterrupted DSP and limiter output", () =>
{
    var clip = new RenderClip("audio", "fixture.wav", 0, 0, 1.1, 0,
        new ClipEffects(), true, true, "", Array.Empty<ClipKeyframe>(),
        VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0);
    var seq = new RenderSequence(new[] { clip }, 1.1, SequenceSettings.Default,
        new[] { new AudioTrackSettings(EqLowDb: 6, CompressorEnabled: true) },
        new MasterAudioSettings(LimiterEnabled: true));
    var pcm = new byte[52800 * 8];
    for (var i = 0; i < 52800; i++)
    {
        var sample = (float)(.4 * Math.Sin(i * Math.PI / 64));
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(pcm.AsSpan(i * 8, 4), sample);
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(pcm.AsSpan(i * 8 + 4, 4), sample);
    }
    RealtimeAudioOutputProvider Create()
    {
        var buffer = new NAudio.Wave.BufferedWaveProvider(
            NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48000, 2)) { ReadFully = false };
        buffer.AddSamples(pcm, 0, pcm.Length);
        return new RealtimeAudioOutputProvider(new[] { buffer }, RealtimeAudioMix.TryCreate(seq)!, 0, 1.1);
    }
    var continuous = Create();
    continuous.Read(new byte[48000 * 4], 0, 48000 * 4);
    var expected = new byte[4800 * 4];
    continuous.Read(expected, 0, expected.Length);
    var seek = Create();
    using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
    seek.PrimeHistoryAsync(0, 1, cancel.Token).GetAwaiter().GetResult();
    var actual = new byte[expected.Length];
    seek.Read(actual, 0, actual.Length);
    Expect(actual.SequenceEqual(expected) && seek.UnderrunFrames == 0,
        "seek lost preceding DSP state or limiter lookahead");
});

Check("5.1 endpoint policy requires the actual back-speaker channel mask", () =>
{
    Expect(SurroundEndpointPolicy.SupportsDiscrete51(new NAudio.Wave.WaveFormatExtensible(48000, 16, 6)), "valid back layout rejected");
    Expect(!SurroundEndpointPolicy.SupportsDiscrete51(new NAudio.Wave.WaveFormatExtensible(48000, 32, 2)), "stereo endpoint accepted");
    Expect(!SurroundEndpointPolicy.SupportsDiscrete51(new NAudio.Wave.WaveFormat(48000, 16, 6)), "unknown channel mask accepted");
});

Check("oversized primary audio graph cannot bypass the hardware budget", () =>
{
    var budget = new AudioGraphAdmission(12);
    Expect(!budget.CanFitPrimary(48) && budget.CanFitPrimary(12), "primary budget bypass");
    var rejected = false;
    try { using var lease = budget.AcquirePrimaryAsync(48, CancellationToken.None).GetAwaiter().GetResult(); }
    catch (InvalidOperationException) { rejected = true; }
    Expect(rejected && budget.Snapshot.Graphs == 0, "oversized graph obtained a lease");
});

Check("continuous restoration is identified before preview slicing", () =>
{
    Expect(DialogueCleanupFilterBuilder.RequiresContinuousHistory(new DialogueCleanupSettings(ReduceRoomTail: true)), "room tail missed");
    Expect(DialogueCleanupFilterBuilder.RequiresContinuousHistory(new DialogueCleanupSettings(RemoveClicks: true)), "declick missed");
    Expect(!DialogueCleanupFilterBuilder.RequiresContinuousHistory(new DialogueCleanupSettings(LoudnessMatchGainDb: 3)), "stateless gain bounced");
});

Check("six-channel VST3 delay preserves timing and bounded degraded recovery is explicit", () =>
{
    byte[] Pcm(int count)
    {
        var bytes = new byte[count * 24];
        for (var i = 0; i < count; i++)
            for (var c = 0; c < 6; c++)
                System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 24 + c * 4, 4), (c + 1) / 16f);
        return bytes;
    }
    var strict = new Vst3AdaptiveDelay(2048, 512, 6);
    Expect(strict.Map(Pcm(512), 512).Length == 0, "leading native latency leaked");
    Expect(strict.Map(Pcm(512), 512).Length == 512 * 24, "six-channel delay wrong");
    var rejected = false;
    try { strict.Map(Pcm(512), 0); }
    catch (Vst3LatencyChangedException) { rejected = true; }
    Expect(rejected, "strict export accepted missing wet history");
    var recovery = new Vst3AdaptiveDelay(2048, 512, 6, (position, frames) =>
    {
        Expect(position == 512 && frames == 512, "dry bridge read wrong programme region");
        return Pcm(frames);
    });
    Expect(recovery.Map(Pcm(512), 512).Length == 0, "initial delay incorrect");
    var first = recovery.Map(Pcm(512), 512);
    var next = recovery.Map(Pcm(512), 0);
    var last = recovery.Map(Pcm(512), 0);
    Expect(first.Length + next.Length + last.Length == 2048 * 24 &&
        recovery.RecoveredFrames == 512 && recovery.Remaining == 0, "recovery moved sample clock");
    for (var c = 0; c < 6; c++)
        Near(System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(next.AsSpan(256 * 24 + c * 4, 4)),
            (c + 1) / 16d, "dry bridge mixed discrete channels");
    var oversized = new Vst3AdaptiveDelay(20000, 6000, 6, (_, count) => Pcm(count));
    for (var i = 0; i < 12; i++) oversized.Map(Pcm(512), 6000);
    rejected = false;
    try { oversized.Map(Pcm(512), 0); }
    catch (Vst3LatencyChangedException) { rejected = true; }
    Expect(rejected, "oversized recovery gap accepted");
});

Check("surround live control topology tracks layouts and accepts parameter-only edits", () =>
{
    var effect = new Vst3EffectInstance("bed", "fake.vst3", new string('0', 32), "bed");
    var clip = new RenderClip("native", "fixture.wav", 0, 0, 1, 0,
        new ClipEffects(), true, true, "", Array.Empty<ClipKeyframe>(),
        VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0,
        ClipId: "bed-clip", Vst3Effects: new[] { effect }, SourceAudioLayout: "5.1");
    var strip = new AudioTrackSettings(Routing: new TrackAudioRouting(MasterSpeaker: MixerSpeakerPosition.Source51));
    var seq = new RenderSequence(new[] { clip }, 1, SequenceSettings.Default, new[] { strip },
        new MasterAudioSettings(LimiterEnabled: false));
    var controls = Vst3LiveControls.TryCreate(seq, true)!;
    var changed = seq with { Clips = new[] { clip with { Vst3Effects = new[] {
        effect with { Parameters = new[] { new Vst3ParameterSetting(1, .5) } } } } } };
    var next = Vst3LiveControls.TryCreate(changed, true)!;
    Expect(controls is not null && next is not null && controls.CompatibleWith(next), "surround parameter edit required graph replacement");
    controls.Publish(next);
    Expect(controls.Chain(Vst3LiveControls.ClipKey(clip))![0].Parameters![0].Value == .5, "live parameter not published");
    Expect(!controls.CompatibleWith(Vst3LiveControls.TryCreate(seq)!),
        "stereo controls accepted for a surround session");
    Expect(AudioGraphAdmission.Estimate(seq, null, true, true, true) > AudioGraphAdmission.Estimate(seq, null, true, true),
        "surround graph had no extra admission cost");
    Expect(Vst3StreamingProtocol.BytesPerFrame(6) == 24 && Vst3StreamingProtocol.SurroundMagic != Vst3StreamingProtocol.Magic,
        "surround wire format did not distinguish frame width");
});

Check("native bed layout propagates through sends and nested submix buses", () =>
{
    var bank = new MixerBusBank().Set("Dialogue", new MixerBusSettings(OutputBusId: "Music"));
    var strip = new AudioTrackSettings(Routing: new TrackAudioRouting(
        OutputBusId: "Dialogue", MasterSpeaker: MixerSpeakerPosition.Source51,
        SendEnabled: true, SendBusId: "Auxiliary"));
    var clip = new RenderClip("native", "fixture.wav", 0, 0, 1, 0,
        new ClipEffects(), true, true, "", Array.Empty<ClipKeyframe>(),
        VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0, SourceAudioLayout: "5.1");
    var child = new RenderSequence(new[] { clip }, 1, SequenceSettings.Default,
        new[] { strip }, new MasterAudioSettings(LimiterEnabled: false, Buses: bank));
    var beds = NativeSurroundRouting.BedBuses(child);
    Expect(beds.SetEquals(new[] { "Dialogue", "Music", "Auxiliary" }), "native bed propagation failed");
    var parent = child with { Clips = new[] { clip with { NestedSequence = child } } };
    NativeSurroundRouting.Validate(parent);
    var graph = TimelinePreviewGraph.AudioFilter(parent, true);
    Expect(graph.Contains("BL-BL|BR-BR") && graph.Contains("routeBus"), "nested discrete routing missing");
    // Two children each have a stereo send into a promoted bed. Their
    // stereo-to-bed send outputs must be prefixed, not shared graph labels.
    var stereoStrip = new AudioTrackSettings(Routing: new TrackAudioRouting(
        OutputBusId: "Master", SendEnabled: true, SendBusId: "Dialogue"));
    var mixed = child with { AudioTracks = new[] { strip, stereoStrip },
        Clips = new[] { clip, clip with { TrackIndex = 1, SourceAudioLayout = "stereo" } } };
    var siblings = parent with { DurationSeconds = 2,
        Clips = new[] { clip with { NestedSequence = mixed }, clip with { Start = 1, NestedSequence = mixed } } };
    var nestedGraph = TimelinePreviewGraph.AudioFilter(siblings, true);
    Expect(nestedGraph.Contains("[n0_routeSend1_1_0_0]") && nestedGraph.Contains("[n1_routeSend1_1_0_0]"),
        "nested send conversion labels collided");
    Expect(AudioStemExportService.Plan(child, false, true, AudioDeliveryLayout.Surround51)
        .Single(x => x.Bus == "Music").Channels == 6, "promoted bus stem lost channels");
});

Check("native 5.1 route preserves source layout and six-channel gain", () =>
{
    var clip = new RenderClip("native", "fixture.wav", 0, 0, 1, 0,
        new ClipEffects(), true, true, "", Array.Empty<ClipKeyframe>(),
        VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0, SourceAudioLayout: "5.1(side)");
    var strip = new AudioTrackSettings(Routing: new TrackAudioRouting(MasterSpeaker: MixerSpeakerPosition.Source51),
        GainAutomation: new[] { new AudioAutomationPoint(0, 0), new AudioAutomationPoint(1, -6) });
    var sequence = new RenderSequence(new[] { clip }, 1, SequenceSettings.Default,
        new[] { strip }, new MasterAudioSettings(LimiterEnabled: false));
    var graph = TimelinePreviewGraph.AudioFilter(sequence, true);
    Expect(graph.Contains("SL-BL|SR-BR") && graph.Contains("val(5)*") &&
        graph.Contains("aformat=channel_layouts=5.1"), "native channel graph downmixed or lost gain");
    Expect(!TimelinePreviewGraph.AudioFilter(sequence).Contains("SL-BL"), "stereo mode unexpectedly used surround graph");
    Expect(AudioStemExportService.Plan(sequence, true, false, AudioDeliveryLayout.Surround51).Single(x => x.Track == 0).Channels == 6,
        "native track stem lost channel count");
    Expect(TimelinePreviewGraph.AudioFilter(sequence with { RoutingTrackTap = 0 }, true).Contains("val(5)*"),
        "native track tap lost discrete gain");
    using var stream = new MemoryStream();
    var header = Vst3PcmWave.WriteHeader(stream, 2, 6);
    stream.Write(new byte[48]);
    stream.Position = 0;
    Expect(Vst3PcmWave.ReadHeader(stream, 6) == 2 && stream.Position == header, "six-channel extensible WAV invalid");
});

Check("5.1 object panning has constant bed power and explicit LFE", () =>
{
    foreach (var x in new[] { -1d, -.5, 0, .5, 1 })
    foreach (var y in new[] { -1d, -.5, 0, .5, 1 })
    foreach (var center in new[] { 0d, .5, 1 })
    {
        var pan = new SurroundPanSettings(x, y, center, .25);
        var gains = AudioRoutingGraph.SurroundGains(pan);
        Near(gains.Where((_, i) => i != 3).Sum(v => v * v), 1, "bed power");
        Near(gains[3], .25, "LFE send");
    }
    var rear = AudioRoutingGraph.SurroundGains(new SurroundPanSettings(1, 1));
    Near(rear[5], 1, "rear right corner");
    var front = AudioRoutingGraph.SurroundGains(new SurroundPanSettings(0, -1, 1));
    Near(front[2], 1, "front center focus");
    Expect(!TrackAudioRouting.Valid(new TrackAudioRouting(SurroundPan: new SurroundPanSettings(X: double.NaN))),
        "invalid surround object position accepted");
    Expect(AudioRoutingGraph.SpeakerFilter(MixerSpeakerPosition.Pan51, new()).StartsWith("pan=5.1|"),
        "continuous pan not mapped into reference graph");
});

Check("5.1 PCM monitoring preserves discrete samples and frame count", () =>
{
    var format = new NAudio.Wave.WaveFormatExtensible(48000, 16, 6);
    var buffer = new NAudio.Wave.BufferedWaveProvider(format) { ReadFully = false };
    var pcm = new byte[4800 * 12];
    for (var i = 0; i < 4800; i++)
        for (var c = 0; c < 6; c++)
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(
                pcm.AsSpan(i * 12 + c * 2, 2), (short)((c + 1) * 1024));
    buffer.AddSamples(pcm, 0, pcm.Length);
    var output = new RealtimeAudioOutputProvider(new[] { buffer }, null, 0, .1);
    AudioMonitorSnapshot? snapshot = null;
    var meter = new SurroundPeakMeter(output, (_, _) => { }, value => snapshot = value);
    var read = new byte[pcm.Length];
    Expect(meter.Read(read, 0, read.Length) == read.Length && read.SequenceEqual(pcm),
        "5.1 raw monitor changed channel samples");
    Expect(snapshot?.SurroundPeaks?.Length == 6, "5.1 monitor lost channel peaks");
    for (var i = 0; i < 6; i++) Near(snapshot!.SurroundPeaks![i], (i + 1) / 32d, "channel order");
    var loop = new LoopPcmProvider(pcm, format);
    var repeated = new byte[pcm.Length * 2];
    loop.Read(repeated, 0, repeated.Length);
    Expect(repeated.Take(pcm.Length).SequenceEqual(pcm) && repeated.Skip(pcm.Length).SequenceEqual(pcm),
        "5.1 loop changed sample order");
});

Check("full export reference graph enforces bounded input and delay cost", () =>
{
    var clip = new RenderClip("audio", "fixture.wav", 0, 0, 1, 0,
        new ClipEffects(), true, true, "", Array.Empty<ClipKeyframe>(),
        VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0);
    var seq = new RenderSequence(new[] { clip }, 1, SequenceSettings.Default,
        new[] { new AudioTrackSettings() }, new MasterAudioSettings(LimiterEnabled: false));
    Expect(AudioReferencePolicy.CanRender(seq), "simple reference graph rejected");
    Expect(!AudioReferencePolicy.CanRender(seq with { Clips = Enumerable.Repeat(clip, 33).ToArray() }),
        "reference graph admitted unbounded inputs");
    Expect(!AudioReferencePolicy.CanRender(seq with { Clips = new[] { clip with { Start = 1000 } }, DurationSeconds = 1001 }),
        "reference graph admitted excessive delay buffer");
});

Check("5.1 loudness excludes LFE and weights rear channels", () =>
{
    AudioMonitorSnapshot Measure(int channel)
    {
        var analyzer = new AudioLiveAnalyzer(6);
        var pcm = new byte[4800 * 12];
        for (var i = 0; i < 4800; i++)
        {
            var value = (short)Math.Round(10000 * Math.Sin(i * Math.PI / 24));
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 12 + channel * 2, 2), value);
        }
        AudioMonitorSnapshot? result = null;
        for (var block = 0; block < 40; block++) result = analyzer.AddPcm(pcm, 0, pcm.Length);
        return result!;
    }
    var front = Measure(0);
    var center = Measure(2);
    var rear = Measure(4);
    var lfe = Measure(3);
    Near(center.IntegratedLufs, front.IntegratedLufs, "center weight");
    Near(rear.IntegratedLufs - front.IntegratedLufs, 10 * Math.Log10(1.41), "surround weight");
    Near(lfe.IntegratedLufs, -70, "LFE included in loudness");
    Expect(lfe.TruePeakEstimate > .2 && lfe.SurroundPeaks![3] > .2, "LFE peak not measured");
});

Check("room tail reduction is opt-in and validated", () =>
{
    var settings = new DialogueCleanupSettings(ReduceRoomTail: true);
    Expect(DialogueCleanupSettings.IsValid(settings), "valid tail settings rejected");
    Expect(!DialogueCleanupSettings.IsValid(settings with { RoomTailReleaseMs = double.NaN }), "invalid release accepted");
    Expect(DialogueCleanupFilterBuilder.Audio(settings).Contains("agate=mode=downward"), "tail filter missing");
    Expect(DialogueCleanupFilterBuilder.Audio(settings with { RoomTailReductionDb = 0 }) == "", "zero strength changed audio");
});

Check("advanced true peak captures intersample peaks and reset", () =>
{
    var meter = new AudioTruePeakMeter();
    for (var i = 0; i < 4800; i++)
    {
        var sample = .9 * Math.Sin(i * Math.PI / 2 + Math.PI / 4);
        meter.Add(sample, -sample);
    }
    Expect(meter.Peak > .88 && meter.Peak < .93, "four-times intersample peak was not reconstructed");
    Expect(new AudioTruePeakMeter().Peak == 0, "true peak inherited previous session");
});

Check("advanced dialogue repair settings validated and shared filter syntax", () =>
{
    var settings = new DialogueCleanupSettings(RemoveClicks: true, RepairClipping: true,
        ReduceNoise: true, AdaptiveNoise: true, NoiseSmoothing: 8);
    Expect(DialogueCleanupSettings.IsValid(settings), "valid restoration rejected");
    Expect(!DialogueCleanupSettings.IsValid(settings with { ClickThreshold = double.NaN }),
        "invalid click threshold accepted");
    Expect(!DialogueCleanupSettings.IsValid(settings with { NoiseSmoothing = 51 }),
        "unbounded smoothing accepted");
    var filter = DialogueCleanupFilterBuilder.Audio(settings);
    Expect(filter.Contains("adeclip=w=20:o=75:t=10") &&
        filter.Contains("adeclick=w=20:o=75:t=2") &&
        filter.Contains(":tn=1:gs=8"), "restoration controls not emitted");
    Expect(DialogueCleanupFilterBuilder.Audio(new DialogueCleanupSettings()) == "",
        "legacy cleanup now alters audio");
    var gain = AudioMixerFilterBuilder.TrackFader(new AudioTrackSettings(
        GainAutomation: new[] { new AudioAutomationPoint(0, 0), new AudioAutomationPoint(1, -12) }));
    Expect(gain.Contains("aeval=exprs=") && !gain.Contains("eval=frame"), "gain not sample-accurate");
});

Check("advanced audio automation cursor preserves sample-clock interpolation", () =>
{
    var points = Enumerable.Range(0, 256).Select(i =>
        new AudioAutomationPoint(i * .0005, Math.Sin(i * .25) * 12)).ToArray();
    var cursor = new AudioAutomationCursor(points, 0);
    foreach (var offset in new[] { 0d, .08, .01, .13, -.001 })
        for (var i = 0; i < 8000; i++)
        {
            var time = offset + i / 48000d;
            Near(cursor.At(time), RealtimeAudioMix.ValueAt(points, time, 0), "automation cursor diverged");
        }
    var empty = new AudioAutomationCursor(null, -3);
    Near(empty.At(100), -3, "empty automation lost fallback");
});

Check("advanced audio monitor measures bounded loudness range and peak hold", () =>
{
    var analyzer = new AudioLiveAnalyzer();
    AudioMonitorSnapshot? snapshot = null;
    var pcm = new byte[4800 * 4];
    for (var block = 0; block < 160; block++)
    {
        var amplitude = block < 80 ? .1 : .5;
        for (var frame = 0; frame < 4800; frame++)
        {
            var sample = (short)Math.Round(Math.Sin(frame * Math.PI / 24) * amplitude * 32768);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(frame * 4, 2), sample);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(frame * 4 + 2, 2), sample);
        }
        snapshot = analyzer.AddPcm(pcm, 0, pcm.Length);
    }
    Expect(snapshot?.LoudnessRangeLu is double range && range > 10 && range < 16,
        "two-level programme did not produce expected loudness range");
    Near(snapshot!.SessionPeak, .5, "session peak hold");
    var reset = new AudioLiveAnalyzer().AddPcm(new byte[4800 * 4], 0, 4800 * 4);
    Expect(reset?.LoudnessRangeLu is null && reset?.SessionPeak == 0, "new monitor inherited old state");
});

Check("advanced audio graph admits twenty-four bounded managed stems", () =>
{
    var clip = new RenderClip("audio", "fixture.wav", 0, 0, 1, 0,
        new ClipEffects(), true, true, "", Array.Empty<ClipKeyframe>(),
        VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0);
    var strips = Enumerable.Range(0, 25).Select(_ => new AudioTrackSettings()).ToArray();
    var clips = Enumerable.Range(0, 25).Select(i => clip with { ClipId = "audio" + i, TrackIndex = i }).ToArray();
    var seq = new RenderSequence(clips.Take(24).ToArray(), 1, SequenceSettings.Default,
        strips, new MasterAudioSettings(LimiterEnabled: false));
    Expect(RealtimeAudioMix.TryCreate(seq)?.Stems.Length == 24, "twenty-four stems rejected");
    Expect(RealtimeAudioMix.TryCreate(seq with { Clips = clips }) is null, "unbounded managed fanout");
});

Check("persistent realtime audio: stem eligibility, controls and bounded windows", () =>
{
    var clip = new RenderClip("audio", "fixture.wav", 3, 0, 300, 0,
        new ClipEffects(), true, true, "", Array.Empty<ClipKeyframe>(),
        VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0);
    var strips = Enumerable.Range(0, 5).Select(_ => new AudioTrackSettings()).ToArray();
    var sequence = new RenderSequence(new[] { clip, clip with { TrackIndex = 4 } },
        300, SequenceSettings.Default, strips, new MasterAudioSettings(LimiterEnabled: false));
    var plan = RealtimeAudioMix.TryCreate(sequence) ?? throw new InvalidOperationException("no realtime plan");
    Expect(plan.Stems.Length == 2, "not one stem per bus");
    var changed = strips.ToArray();
    changed[3] = changed[3] with { Mute = true, GainDb = -6, Pan = 1 };
    var next = RealtimeAudioMix.TryCreate(sequence with { AudioTracks = changed })!;
    Expect(plan.CompatibleWith(next), "fader/mute edit changed stem graph");
    changed[3] = changed[3] with { EqLowDb = 3 };
    Expect(plan.CompatibleWith(RealtimeAudioMix.TryCreate(sequence with { AudioTracks = changed })!),
        "EQ edit rebuilt the dry stem");
    Expect(RealtimeAudioMix.TryCreate(sequence with { MasterAudio = new MasterAudioSettings() }) is not null,
        "default master limiter prevented live processing");
    Expect(RealtimeAudioMix.TryCreate(sequence with { MasterAudio = new MasterAudioSettings(
        LoudnessNormalizeEnabled: true) }) is null, "EBU normalization lost its reference path");
    var limiter = new RealtimeAudioDsp.Limiter();
    double left = 2, right = -.5;
    limiter.Process(true, .8, ref left, ref right);
    Near(left, .8, "linked limiter exceeded ceiling");
    Near(right, -.2, "limiter changed stereo balance");
    var channel = new RealtimeAudioDsp.Channel();
    channel.Set(RealtimeAudioDsp.Strip.From(new AudioTrackSettings(EqLowDb: 6,
        CompressorEnabled: true, CompressorThresholdDb: -18, CompressorRatio: 4)));
    for (var i = 0; i < 48000; i++)
    {
        left = right = .5;
        channel.Process(ref left, ref right);
        Expect(double.IsFinite(left) && double.IsFinite(right), "unstable EQ/compressor");
    }
    Expect(Math.Abs(left) < .5, "compressor did not reduce steady level");
    Near(RealtimeAudioMix.WindowSeconds(sequence, 0, 300), 300, "simple graph restarted");
    var distant = sequence with { Clips = new[] { clip with { Start = 100, Duration = 10 } } };
    Expect(RealtimeAudioMix.WindowSeconds(distant, 0, 300) <= 60, "distant delay not bounded");
    var scheduled = sequence with { Clips = new[] { clip with { Start = 1.0 / 48000 } } };
    Expect(TimelinePreviewGraph.AudioFilter(scheduled).Contains("adelay=1S:all=1"),
        "clip start rounded to milliseconds");
    Near(RealtimeAudioMix.ValueAt(new[] { new AudioAutomationPoint(0, 0),
        new AudioAutomationPoint(2, -12) }, 1, 0), -6, "automation interpolation");

    var buffers = Enumerable.Range(0, 2).Select(_ => new NAudio.Wave.BufferedWaveProvider(
        NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48000, 2)) { ReadFully = false }).ToArray();
    var input = new byte[480 * 8];
    for (var i = 0; i < input.Length; i += 4)
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(input.AsSpan(i, 4), .25f);
    foreach (var pcm in buffers) pcm.AddSamples(input, 0, input.Length);
    var output = new RealtimeAudioOutputProvider(buffers, plan, 0, .01);
    var result = new byte[240 * 4];
    output.Read(result, 0, result.Length);
    Expect(BitConverter.ToInt16(result, 0) == 16384, "float buses not mixed");
    plan.Publish(next.Parameters);
    output.Read(result, 0, result.Length);
    Expect(BitConverter.ToInt16(result, result.Length - 4) == 8192, "live mute did not ramp");
    output.Read(result, 0, result.Length);
    Expect(result.All(b => b == 0) && output.UnderrunFrames == 0, "final device padding counted as underrun");
    var empty = new NAudio.Wave.BufferedWaveProvider(new NAudio.Wave.WaveFormat(48000, 16, 2))
        { ReadFully = false };
    var starved = new RealtimeAudioOutputProvider(new[] { empty }, null, 0, .005);
    starved.Read(result, 0, result.Length);
    Expect(starved.UnderrunFrames == 240 && result.All(b => b == 0), "underrun not detected");
});

Check("timeline interval index agrees with linear queries on 10,000 clips and live edits", () =>
{
    var project = new EditorProject();
    var random = new Random(617);
    for (var i = 0; i < 10000; i++)
        project.Clips.Add(new TimelineClip { TrackIndex = i % 5,
            Start = random.NextDouble() * 3600, Duration = .1 + random.NextDouble() * 18 });
    var longClip = new TimelineClip { TrackIndex = 2, Start = 0, Duration = 3600 };
    project.Clips.Insert(0, longClip);
    var index = TimelineClipIndex.For(project);
    void Compare(double first, double last, int track)
    {
        var expected = project.Clips.Where(c => c.TrackIndex == track &&
            c.Start <= last && c.Start + c.Duration >= first).ToArray();
        Expect(index.Visible(first, last, track).SequenceEqual(expected), "visible paint order differs");
        Expect(index.Hit(track, first) == project.Clips.LastOrDefault(c =>
            c.TrackIndex == track && c.Start <= first && c.Start + c.Duration >= first),
            "topmost hit differs");
    }
    for (var i = 0; i < 100; i++)
    {
        var first = random.NextDouble() * 3600;
        Compare(first, first + 8, i % 5);
    }
    var moving = project.Clips[1];
    moving.TrackIndex = 2; moving.Start = 22; moving.Duration = 100;
    Compare(23, 24, 2);
    moving.Start = 2000;
    Compare(23, 24, 2);
    Compare(2001, 2002, 2);
    project.Clips.Remove(longClip);
    Compare(23, 24, 2);
    project.Clips.Move(1, project.Clips.Count - 1);
    Compare(23, 24, 2);
    index.CommitEdits();
    var sequence = project.CreateSequence("Other");
    project.SelectSequence(sequence.Id);
    Expect(TimelineClipIndex.For(project).Visible(0, 3600).Count == 0, "sequence index leaked");
});

Check("large multi-clip drags keep a live index overlay without rebuilding on every pointer event", () =>
{
    var project = new EditorProject();
    for (var i = 0; i < 256; i++)
        project.Clips.Add(new TimelineClip { TrackIndex = 0, Start = i, Duration = .6 });
    var index = TimelineClipIndex.For(project);
    Expect(index.Visible(0, 256, 0).Count == 256, "initial spatial index incomplete");
    var builds = index.BuildCount;
    index.BeginLiveEdits();
    try
    {
        for (var tick = 0; tick < 30; tick++)
        {
            for (var i = 0; i < 128; i++)
                project.Clips[i].Start = 1000 + i + tick / 10d;
            var nearOld = index.Visible(0, 10, 0);
            var nearNew = index.Visible(1000, 1010, 0);
            Expect(nearOld.Count == 0 && nearNew.Count > 0, "live changes leaked old clip bounds");
            Expect(index.NearEdges(1000 + tick / 10d, null, .1).Any(),
                "live snap candidates did not follow moved clips");
            Expect(index.BuildCount == builds,
                "index rebuilt repeatedly during a multi-clip pointer gesture");
        }
    }
    finally { index.CommitEdits(); }
    var actual = index.Visible(1000, 1150, 0);
    Expect(actual.Count == 128 && index.BuildCount == builds + 1,
        "gesture completion did not rebuild spatial snapshot exactly once");
});

Check("timeline compaction only rebuilds touched lanes and extent follows live edits", () =>
{
    var project = new EditorProject();
    for (var i = 0; i < 10000; i++)
        project.Clips.Add(new TimelineClip { TrackIndex = i % 5, Start = i, Duration = 1 });
    var index = TimelineClipIndex.For(project);
    Expect(index.EndTime() == 10000, "initial extent wrong");
    var builds = index.TrackBuildCount;
    var clip = project.Clips[9999];
    index.BeginLiveEdits();
    clip.Start = 10;
    Expect(index.EndTime() == 9999, "stale end after moving longest clip");
    clip.TrackIndex = 2;
    clip.Start = 15000;
    Expect(index.EndTime() == 15001, "live extent missed cross-lane move");
    Expect(index.Hit(2, 15000.5) == clip && index.Hit(4, 9999.5) is null,
        "overlay retained stale lane");
    index.CommitEdits();
    Expect(index.EndTime() == 15001 && index.TrackBuildCount == builds + 2,
        "compaction rebuilt unrelated lanes");
    Expect(index.NearEdges(15001, null, .01).Contains(clip), "snap edge lost on compaction");
    Expect(index.Hit(2, 15000.5) == clip && index.Hit(4, 9999.5) is null,
        "compaction retained stale lane");
    project.Clips.Remove(clip);
    Expect(index.EndTime() == 9999, "removed clip retained stale extent");
});

Check("synchronous collection view observers see updated index and media identities", () =>
{
    var project = new EditorProject();
    var index = TimelineClipIndex.For(project);
    index.EndTime();
    _ = TimelineMediaLookup.For(project.Media);
    double observed = -1;
    project.Clips.CollectionChanged += (_, _) => observed = index.EndTime();
    var clip = new TimelineClip { TrackIndex = 0, Start = 12, Duration = 2 };
    project.Clips.Add(clip);
    Expect(observed == 14, "view observer saw stale insert extent");
    project.Clips[0] = new TimelineClip { TrackIndex = 0, Start = 2, Duration = 1 };
    Expect(observed == 3, "same-count replacement left stale extent");
    project.Clips.Clear();
    Expect(observed == 0, "view observer saw stale removal extent");
    var media = new MediaAsset { FilePath = "fake.wav", HasAudio = true };
    bool observedMedia = false;
    project.Media.CollectionChanged += (_, _) =>
        observedMedia = TimelineMediaLookup.For(project.Media).ContainsKey(media.Id);
    project.Media.Add(media);
    Expect(observedMedia, "view observer missed media insertion");
    project.Media.Remove(media);
    Expect(!observedMedia, "view observer retained removed media");
});

Check("structural timeline edits preserve unaffected lane snapshots", () =>
{
    var project = new EditorProject();
    for (var i = 0; i < 1000; i++)
        project.Clips.Add(new TimelineClip { TrackIndex = i % 5, Start = i, Duration = 1 });
    var index = TimelineClipIndex.For(project);
    index.EndTime();
    var builds = index.TrackBuildCount;
    var added = new TimelineClip { TrackIndex = 2, Start = 1001, Duration = 2 };
    project.Clips.Add(added);
    Expect(index.EndTime() == 1003 && index.TrackBuildCount == builds + 1, "insert rebuilt unrelated lanes");
    project.Clips.Move(project.Clips.Count - 1, 0);
    Expect(index.Hit(2, 1002) == added && index.TrackBuildCount == builds + 1, "reorder rebuilt spatial lanes");
    project.Clips.Remove(added);
    Expect(index.ById(added.Id) is null && index.EndTime() == 1000 &&
        index.TrackBuildCount == builds + 2, "remove retained stale geometry");
    project.Clips.Clear();
    Expect(index.EndTime() == 0 && index.Visible(0, 2000).Count == 0, "reset retained clips");
});

Check("timeline cancelled single-flight waiter holds slot until worker retirement", () =>
{
    var flight = new CacheSingleFlight<int>();
    var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var stopped = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var cancel = new CancellationTokenSource();
    var pending = flight.RunAsync("timeline", async token =>
    {
        started.TrySetResult(true);
        return await stopped.Task;
    }, cancel.Token, waitForRetiredWorker: true);
    Expect(started.Task.Wait(5000), "worker did not start");
    cancel.Cancel();
    Expect(!pending.IsCompleted, "cancelled waiter returned before retirement");
    stopped.TrySetResult(1);
    try { pending.Wait(TimeSpan.FromSeconds(5)); }
    catch (AggregateException ex) when (ex.InnerException is OperationCanceledException) { }
    Expect(pending.IsCanceled, "cancelled waiter failed to retire");
});

Check("timeline media admission retains other lanes and cancels obsolete active requests", () =>
{
    var callbacks = new System.Collections.Concurrent.ConcurrentQueue<Action>();
    var jobs = new System.Collections.Concurrent.ConcurrentDictionary<int,
        (CancellationToken Token, TaskCompletionSource<float[]> Completion)>();
    using var cache = new TimelineMediaCache((path, chunk, generation, token) =>
    {
        var completion = new TaskCompletionSource<float[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Deliberately ignore cancellation until the test completes the old
        // worker: a cancelled slot must not admit a third active decoder.
        jobs[chunk] = (token, completion);
        return completion.Task;
    }, callbacks.Enqueue);
    var media = new MediaAsset { FilePath = "fake.wav", HasAudio = true };
    void Drain() { while (callbacks.TryDequeue(out var callback)) callback(); }
    void Wait(Func<bool> condition, string reason)
    {
        Expect(SpinWait.SpinUntil(() => { Drain(); return condition(); }, 5000), reason);
    }
    void Lane(int lane, params (int Chunk, double Priority)[] requests)
    {
        cache.BeginLane(lane);
        foreach (var request in requests)
        {
            cache.SetRequestPriority(request.Priority);
            cache.GetAudioPyramid(media, request.Chunk);
        }
        cache.EndLane(lane);
    }
    Lane(0, (1, 100), (2, 0), (3, 10));
    Wait(() => jobs.ContainsKey(2) && jobs.ContainsKey(3), "nearest jobs not admitted first");
    Expect(!jobs.ContainsKey(1) && cache.ActiveJobs == 2, "decoder admission exceeded limit");
    Lane(1, (4, 0));
    Expect(!jobs[2].Token.IsCancellationRequested && !jobs[3].Token.IsCancellationRequested,
        "retained lane lost its active jobs");
    cache.SetVisibleLanes(new[] { 1 });
    Wait(() => jobs[2].Token.IsCancellationRequested && jobs[3].Token.IsCancellationRequested, "obsolete jobs were not cancelled");
    Expect(jobs[2].Token.IsCancellationRequested && jobs[3].Token.IsCancellationRequested &&
        cache.ActiveJobs == 2 && !jobs.ContainsKey(4), "obsolete worker released a slot before exit");
    jobs[2].Completion.TrySetResult(new[] { .2f });
    Wait(() => jobs.ContainsKey(4), "current viewport failed to acquire released slot");
    Expect(!jobs.ContainsKey(1), "obsolete queued work was dispatched");
    jobs[3].Completion.TrySetResult(new[] { .3f });
    jobs[4].Completion.TrySetResult(new[] { .4f });
    Wait(() => cache.ActiveJobs == 0, "workers failed to drain");
    cache.BeginLane(1);
    var peaks = cache.GetAudio(media, 4);
    cache.EndLane(1);
    Expect(peaks is { Length: 1 } && peaks[0] == .4f, "current result missing");
    Expect(cache.EntryCount == 1, "obsolete results repopulated the cache");
});

Check("timeline and caption consumers arbitrate globally and retry saturated video demand", () =>
{
    var callbacks = new System.Collections.Concurrent.ConcurrentQueue<Action>();
    var video = new System.Collections.Concurrent.ConcurrentDictionary<long,
        (CancellationToken Token, TaskCompletionSource<byte[][]> Done)>();
    var audio = new System.Collections.Concurrent.ConcurrentDictionary<int,
        (CancellationToken Token, TaskCompletionSource<float[]> Done)>();
    using var cache = new TimelineMediaCache((path, chunk, generation, token) =>
    {
        var done = new TaskCompletionSource<float[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        audio[chunk] = (token, done);
        return done.Task;
    }, callbacks.Enqueue, (path, chunk, ms, generation, token) =>
    {
        var done = new TaskCompletionSource<byte[][]>(TaskCreationOptions.RunContinuationsAsynchronously);
        video[ms] = (token, done);
        return done.Task;
    }, bitmapBudget: 1);
    var media = new MediaAsset { FilePath = "fake.mp4", HasVideo = true, HasAudio = true };
    var caption = new object();
    void Drain() { while (callbacks.TryDequeue(out var action)) action(); }
    void Wait(Func<bool> predicate, string message) =>
        Expect(SpinWait.SpinUntil(() => { Drain(); return predicate(); }, 5000), message);
    cache.BeginLane(0);
    cache.SetRequestPriority(100);
    cache.GetVideoFrame(media, 1);
    cache.EndLane(0);
    cache.BeginLane(1);
    cache.SetRequestPriority(1);
    cache.GetVideoFrame(media, 2);
    cache.EndLane(1);
    cache.BeginConsumer(caption);
    cache.GetAudio(media, 7);
    cache.EndConsumer(caption);
    Wait(() => video.ContainsKey(2000) && audio.ContainsKey(7), "global priority or caption admission failed");
    Expect(!video.ContainsKey(1000), "first lane bypassed global bitmap budget");
    cache.SetVisibleLanes(new[] { 0 });
    Wait(() => video[2000].Token.IsCancellationRequested, "departed lane did not cancel");
    Expect(!audio[7].Token.IsCancellationRequested, "caption consumer lost demand");
    video[2000].Done.TrySetResult(Array.Empty<byte[]>());
    Wait(() => video.ContainsKey(1000), "previously denied demand did not retry automatically");
    video[1000].Done.TrySetResult(Array.Empty<byte[]>());
    audio[7].Done.TrySetResult(new[] { .7f });
    Wait(() => cache.ActiveJobs == 0, "workers did not retire");
    cache.BeginConsumer(caption);
    var peaks = cache.GetAudio(media, 7);
    cache.EndConsumer(caption);
    Expect(peaks is { Length: 1 } && peaks[0] == .7f, "caption result missing");
    cache.ReleaseConsumer(caption);
    cache.Clear();
    Drain();
    Expect(cache.EntryCount == 0, "sequence reset retained old demand");
});

Check("scrub snapshot cache isolates revision, proxy, bypass, intermediate and project identities", () =>
{
    long ticks = 0;
    var cache = new ScrubSnapshotCache(() => ticks);
    var project = new EditorProject();
    var key = new ScrubSnapshotCache.Key(project, project.ActiveSequenceId, 1, 0,
        ProxyMode.Auto, false, null, null, 0);
    var captures = 0;
    RenderSequence Capture() => new(Array.Empty<RenderClip>(), ++captures, SequenceSettings.Default);
    RenderSequence Read() => cache.Get(key, Capture, () => key);
    var first = Read();
    for (var i = 0; i < 100; i++) Expect(ReferenceEquals(first, Read()), "unchanged transport recaptured graph");
    Expect(captures == 1, "snapshot reuse count incorrect");
    foreach (var next in new[]
    {
        key with { RenderRevision = 2 },
        key with { ProxyRevision = 1 },
        key with { ProxyMode = ProxyMode.Off },
        key with { Bypass = true, BypassClipId = "clip", BypassSequenceId = key.SequenceId },
        key with { IntermediateEpoch = 1 },
        key with { SequenceId = "other-sequence" },
        key with { Project = new EditorProject() }
    })
    {
        var prior = Read();
        key = next;
        Expect(!ReferenceEquals(prior, Read()), "changed dependency reused snapshot");
    }
    var old = Read();
    ticks += Stopwatch.Frequency * 3;
    Expect(!ReferenceEquals(old, Read()), "idle snapshot failed to expire");
    old = Read();
    for (var i = 0; i < 4; i++) { ticks += Stopwatch.Frequency; Expect(ReferenceEquals(old, Read()), "active snapshot expired early"); }
    ticks += Stopwatch.Frequency;
    Expect(!ReferenceEquals(old, Read()), "maximum-age source revalidation missing");
    old = Read();
    cache.Clear();
    Expect(!ReferenceEquals(old, Read()), "explicit readiness invalidation failed");
    cache.Clear();
    var raced = cache.Get(key, () => { key = key with { ProxyRevision = 5 }; return Capture(); }, () => key);
    Expect(!ReferenceEquals(raced, Read()), "snapshot published under a raced proxy revision");
});

Check("media completion coalesces affected consumers and ignores released lanes", () =>
{
    var callbacks = new System.Collections.Concurrent.ConcurrentQueue<Action>();
    var jobs = new System.Collections.Concurrent.ConcurrentDictionary<int, TaskCompletionSource<float[]>>();
    using var cache = new TimelineMediaCache((path, chunk, generation, token) =>
    {
        var done = new TaskCompletionSource<float[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        jobs[chunk] = done;
        return done.Task;
    }, callbacks.Enqueue);
    var media = new MediaAsset { FilePath = "fake.wav", HasAudio = true };
    var caption = new object();
    var notifications = new List<object[]>();
    var resets = 0;
    cache.ConsumersUpdated += consumers => notifications.Add(consumers.ToArray());
    cache.Updated += () => resets++;
    void Demand(object consumer, params int[] chunks)
    {
        cache.BeginConsumer(consumer);
        foreach (var chunk in chunks) cache.GetAudio(media, chunk);
        cache.EndConsumer(consumer);
    }
    void Drain() { while (callbacks.TryDequeue(out var action)) action(); }
    Demand(0, 1);
    Demand(1, 1, 2);
    Demand(2, 3);
    Demand(caption, 2);
    Expect(SpinWait.SpinUntil(() => { Drain(); return jobs.ContainsKey(1) && jobs.ContainsKey(2); }, 5000),
        "shared demand did not start");
    jobs[1].TrySetResult(new[] { .1f });
    jobs[2].TrySetResult(new[] { .2f });
    Expect(SpinWait.SpinUntil(() => callbacks.Count >= 4, 5000), "completion callbacks not posted");
    cache.ReleaseConsumer(0);
    Drain();
    Expect(notifications.Count == 1 && notifications[0].ToHashSet().SetEquals(new object[] { 1, caption }),
        "completion invalidated unrelated/released consumers or was not batched");
    Expect(resets == 0, "ordinary completion performed a full reset");
    Demand(1, 1, 2);
    Demand(caption, 2);
    Expect(notifications.Count == 1, "unchanged demand created spurious notification");
    Expect(SpinWait.SpinUntil(() => { Drain(); return jobs.ContainsKey(3); }, 5000), "unrelated pending lane starved");
    jobs[3].TrySetResult(new[] { .3f });
    Expect(SpinWait.SpinUntil(() => { Drain(); return cache.ActiveJobs == 0; }, 5000), "remaining worker failed to retire");
    Drain();
    Expect(notifications.Count == 2 && notifications[1].SequenceEqual(new object[] { 2 }), "wrong lane completion target");
    cache.Clear();
    Drain();
    Expect(resets == 1 && notifications.Count == 2, "generation clear leaked notifications");
});

Check("continuous scrub trace distinguishes supersession and stale final submissions", () =>
{
    long ticks = 0;
    var trace = new ScrubAcceptanceTrace("test", 16, () => ticks);
    trace.Request(5, true, 2, false, true);
    ticks += Stopwatch.Frequency / 100;
    trace.Request(20, false, 0, false, false);
    ticks += Stopwatch.Frequency / 100;
    trace.Submitted(20, "software", true);
    var good = trace.Snapshot();
    Expect(good.Passed && good.Completed == 1 && good.Superseded == 1 &&
        good.FinalRequestedFrame == 20 && good.GpuPressureRequests == 1 &&
        good.DecoderBusyRequests == 1 && good.MediaContentionRequests == 1,
        "valid superseding requests misclassified");
    trace.Submitted(5, "native", true);
    var bad = trace.Snapshot();
    Expect(!bad.Passed && !bad.FinalCompleted && bad.StaleSubmissions == 1,
        "late wrong frame not detected");
    trace.Submitted(20, "native", false);
    Expect(!trace.Snapshot().Passed && !trace.Snapshot().FinalCompleted && trace.Snapshot().ObsoleteRevisionSubmissions == 1,
        "old revision accepted as valid");
    var timeout = new ScrubAcceptanceTrace("timeout", 16, () => ticks);
    timeout.Request(1, false, 0, false, false);
    timeout.Request(2, false, 0, false, false);
    Expect(!timeout.Snapshot().Passed && !timeout.Snapshot().FinalCompleted, "missing final frame accepted");
});

Check("source timestamp index uses measured VFR floors and rejects unknown coverage", () =>
{
    var index = new SourceTimestampIndex();
    index.Add("source-a", new[] { 0d, .041, .089, .101, .201 });
    Expect(index.TryFloor("source-a", .09, out var t) && t == .089, "VFR floor incorrect");
    Expect(index.TryFloor("source-a", .101, out t) && t == .101, "exact PTS incorrect");
    Expect(!index.TryFloor("source-a", .201, out _) && !index.TryFloor("source-a", 1, out _),
        "unknown probe tail treated as verified");
    Expect(!index.TryFloor("source-b", .09, out _), "source generation crossed");
    Expect(index.TryAdjacent("source-a", .089, 1, out t) && t == .101, "VFR next frame incorrect");
    Expect(index.TryAdjacent("source-a", .089, -1, out t) && t == .041, "VFR previous frame incorrect");
    Expect(!index.TryAdjacent("source-a", .201, 1, out _), "unverified next frame invented");
});

Check("indexed snap candidates preserve exclusions, secondary edges and tie order", () =>
{
    var project = new EditorProject();
    for (var i = 0; i < 1000; i++)
        project.Clips.Add(new TimelineClip { Start = i * 2, Duration = 1, TrackIndex = i % 5 });
    var index = TimelineClipIndex.For(project);
    var excluded = new[] { project.Clips[3].Id };
    void Compare(double proposed, double? other)
    {
        var expected = TimelineEditing.SnapDetailed(project, proposed, excluded, 24, other);
        var actual = TimelineEditing.SnapDetailed(project, proposed, excluded, 24, other,
            clipCandidates: index.NearEdges(proposed, other, 9d / 24));
        Expect(actual == expected, "indexed snap changed target, delta or priority");
    }
    for (var i = 0; i < 100; i++) Compare(i * 1.13, i * 1.13 + 4.25);
    project.Clips[7].Start = 11.25;
    Compare(11.2, 12.2);
    Compare(6, 7);
    Compare(10.375, null);
});

Check("timeline sync badges and media lookup remain live after edits", () =>
{
    var project = new EditorProject();
    var asset = new MediaAsset { HasAudio = true, HasVideo = true };
    project.Media.Add(asset);
    var a = new TimelineClip { MediaId = asset.Id, LinkGroupId = "pair", Start = 3, Duration = 4 };
    var b = new TimelineClip { MediaId = asset.Id, LinkGroupId = "pair", Start = 4, Duration = 4, IsAudio = true };
    project.Clips.Add(a); project.Clips.Add(b);
    var index = TimelineClipIndex.For(project);
    void Compare()
    {
        var offsets = ProfessionalTrimEditing.SyncOffsets(project);
        foreach (var c in project.Clips)
            Expect(index.SyncOffset(c, project.FrameRate) == offsets.GetValueOrDefault(c.Id), "sync offset differs");
    }
    Compare();
    b.SourceIn = 1; Compare();
    b.LinkGroupId = "other"; Compare();
    b.LinkGroupId = "pair"; Compare();
    b.TimeRemap = new ClipTimeRemap(Enabled: true); Compare();
    var replacement = new MediaAsset { Id = asset.Id, FilePath = "replacement.mov" };
    Expect(TimelineMediaLookup.For(project.Media)[asset.Id] == asset, "asset lookup failed");
    project.Media[0] = replacement;
    Expect(TimelineMediaLookup.For(project.Media)[asset.Id] == replacement, "replacement was stale");
});

Check("waveform max pyramid preserves every measured range including odd tails", () =>
{
    var random = new Random(6);
    foreach (var count in new[] { 0, 1, 3, 400, 401 })
    {
        var peaks = Enumerable.Range(0, count).Select(_ => (float)random.NextDouble()).ToArray();
        var pyramid = new WaveformPeakPyramid(peaks);
        Expect(pyramid.Count == count, "wrong sample count");
        if (count == 0) { Expect(pyramid.Max(0, 1) == 0, "empty waveform"); continue; }
        for (var i = 0; i < 1000; i++)
        {
            var first = random.Next(count);
            var last = random.Next(first, count);
            Expect(pyramid.Max(first, last) == peaks.Skip(first).Take(last - first + 1).Max(),
                "transient lost or invented");
        }
    }
});

Check("source workflow validates exact annotations and stereo routing", () =>
{
    var valid = new SourceMediaSettings(new SourceCorrection(.25, .1, -.2),
        SourceAudioMapping.SwapStereo,
        new[] { new SourceMarker("m", "Action", 61d / 60) },
        new[] { new SourceSubclip("s", "Take", 61d / 60, 4.125) },
        new[] { new StackEffect("fx", StackEffectKind.Blur, 2) });
    Expect(SourceMediaSettings.IsValid(valid, 10, true, true, "stereo"), "valid source rejected");
    Expect(!SourceMediaSettings.IsValid(valid, 4, true, true, "stereo"), "out-of-range subclip accepted");
    Expect(!SourceMediaSettings.IsValid(valid, 10, true, true, "mono"), "unverified channel map accepted");
    Expect(!SourceMediaSettings.IsValid(valid with { Correction = new SourceCorrection(double.NaN) },
        10, true, true, "stereo"), "non-finite correction accepted");
    Expect(!SourceMediaSettings.IsValid(valid with { Effects = new[]
        { new StackEffect("fx", StackEffectKind.Blur, 100) } }, 10, true, true, "stereo"),
        "invalid source effect accepted");
    Expect(SourceMediaSettings.AudioFilter(SourceAudioMapping.SwapStereo) ==
        "pan=stereo|c0=c1|c1=c0,", "incorrect channel swap");
});

Check("source workflow capture, graph, save and template isolation", () =>
{
    var root = Path.Combine(Path.GetTempPath(), "cv-source-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
        var mediaPath = Path.Combine(root, "source.mov");
        // Graph serialization checks use file identity only: no FFmpeg process.
        File.WriteAllText(mediaPath, "graph-only fixture");
        var project = new EditorProject();
        var asset = new MediaAsset
        {
            FilePath = mediaPath, DurationSeconds = 12, HasVideo = true, HasAudio = true,
            Width = 1920, Height = 1080, FramesPerSecond = 30, AudioChannelLayout = "stereo",
            Camera = new CameraMetadata("Camera make", "Model", Reel: "A001"),
            SourceSettings = new SourceMediaSettings(new SourceCorrection(.25, .1, 0),
                SourceAudioMapping.LeftToBoth,
                new[] { new SourceMarker("m", "Action", 61d / 60) },
                new[] { new SourceSubclip("s", "Take", 61d / 60, 4.125) },
                new[] { new StackEffect("fx", StackEffectKind.Blur, 2) })
        };
        project.Media.Add(asset);
        var clip = project.AddLinkedToTimeline(asset, 2, 0);
        clip.Grade = new ColorGrade(Exposure: -.5);
        project.AddLinkedToTimeline(asset, 2, 12);
        var snapshot = TimelineRenderService.Capture(project);
        Expect(snapshot.Clips.Where(c => !c.IsAudio).All(c =>
            c.SourceCorrection?.Exposure == .25 && c.SourceEffects?.Count == 1),
            "source grade/effects not inherited");
        Expect(snapshot.Clips.Where(c => c.IsAudio).All(c =>
            c.SourceAudioMapping == SourceAudioMapping.LeftToBoth), "audio routing not inherited");
        var graph = TimelineRenderService.BuildFilterGraph(snapshot,
            new ExportSettings("fixture.mp4", "libx264", 960, 540, 2000));
        var sourceGrade = graph.IndexOf("exposure=exposure=0.25", StringComparison.Ordinal);
        var localGrade = graph.IndexOf("exposure=exposure=-0.5", StringComparison.Ordinal);
        Expect(sourceGrade >= 0 && localGrade > sourceGrade && graph.Contains("gblur=sigma=2"),
            "source effects did not precede local grade");
        Expect(graph.Contains("pan=stereo|c0=c0|c1=c0"), "channel map not compiled");
        var identity = PlaybackAudioIdentity.Of(snapshot);
        var path = Path.Combine(root, "project.crypticvideo");
        var captured = ProjectFileService.Capture(project, path, false, 300, 300);
        ProjectFileService.SaveAsync(captured, path).GetAwaiter().GetResult();
        var restored = ProjectFileService.ToModel(ProjectFileService.ReadAsync(path).GetAwaiter().GetResult(), path);
        var saved = restored.Media.Single();
        Near(saved.SourceSettings.SubclipList.Single().In, 61d / 60, "subclip precision lost");
        Expect(saved.Camera.Reel == "A001" && saved.SourceSettings.EffectList.Count == 1 &&
            saved.SourceSettings.AudioMapping == SourceAudioMapping.LeftToBoth, "source metadata lost");
        var replaced = MediaLibraryService.WithRelinkedFile(asset, asset);
        Expect(replaced.SourceSettings == asset.SourceSettings && replaced.Id == asset.Id,
            "relink discarded source annotations");
        asset.SourceSettings = asset.SourceSettings with { AudioMapping = SourceAudioMapping.Original };
        Expect(PlaybackAudioIdentity.Of(TimelineRenderService.Capture(project)) != identity,
            "audio identity did not change");
        Expect(snapshot.Clips.First().SourceAudioMapping == SourceAudioMapping.LeftToBoth,
            "previous snapshot changed");
        var template = ProjectFileService.Capture(project, path, false, 300, 300);
        ProjectTemplateService.Prepare(template, layoutOnly: true);
        Expect(template.Media.Count == 0 && template.Sequences.All(s => s.Clips.Count == 0) &&
            project.Media.Count == 1 && project.Clips.Count == 4, "template altered the original project");
        Expect(template.Sequences.Single().Tracks.Count == project.Tracks.Count,
            "template lost track layout");
    }
    finally { Directory.Delete(root, recursive: true); }
});

Check("source processing shares audio order and rejects stale sampled dialogue results", () =>
{
    var asset = new MediaAsset { HasAudio = true, HasVideo = true, DurationSeconds = 15,
        AudioChannelLayout = "stereo", SourceSettings = new SourceMediaSettings(
            new SourceCorrection(.4), SourceAudioMapping.LeftToBoth,
            Effects: new[] { new StackEffect("gain", StackEffectKind.AudioGain, 12),
                new StackEffect("blur", StackEffectKind.Blur, 2) }) };
    var settings = asset.SourceSettings;
    var prefix = SourceProcessingService.AudioAnalysisPrefix(settings);
    Expect(prefix == SourceProcessingService.AudioMapping(settings.AudioMapping) +
        SourceProcessingService.AudioAfterTiming(settings.EffectList), "analysis/render source prefix differs");
    Expect(prefix.StartsWith("pan=stereo|c0=c0|c1=c0,aresample=48000,") &&
        prefix.Contains(",volume=12dB,") && !prefix.Contains("gblur"), "wrong audio processing order");
    var video = SourceProcessingService.Video(settings.Correction, settings.EffectList);
    Expect(video.Contains("exposure=exposure=0.4") && video.Contains("gblur=sigma=2") &&
        !video.Contains("volume"), "wrong source video chain");
    var identity = SourceProcessingService.AudioIdentity(asset);
    var learned = new DialogueCleanupSettings(ReduceNoise: true, NoiseBands: new double[15],
        LoudnessMatchGainDb: -12, NoiseSourceIdentity: identity, LoudnessSourceIdentity: identity);
    Expect(SourceProcessingService.EffectiveCleanup(learned, asset) == learned, "fresh analysis rejected");
    asset.SourceSettings = settings with { Correction = new SourceCorrection(.8),
        Markers = new[] { new SourceMarker("m", "Notes", 1) } };
    Expect(SourceProcessingService.AudioIdentity(asset) == identity, "video/metadata changed audio identity");
    asset.SourceSettings = settings with { AudioMapping = SourceAudioMapping.RightToBoth };
    var stale = SourceProcessingService.EffectiveCleanup(learned, asset);
    Expect(stale.NoiseBands is null && !stale.ReduceNoise && stale.LoudnessMatchGainDb == 0,
        "stale analysis from history could affect rendering");
    Expect(SourceProcessingService.EffectiveCleanup(learned with { NoiseSourceIdentity = null,
        LoudnessSourceIdentity = null }, asset).NoiseBands is null, "legacy raw profile used for mapped audio");
    asset.SourceSettings = new();
    var legacy = learned with { NoiseSourceIdentity = null, LoudnessSourceIdentity = null };
    Expect(SourceProcessingService.EffectiveCleanup(legacy, asset) == legacy, "legacy neutral analysis lost");
});

Check("source repair retains independent valid settings", () =>
{
    var damaged = new SourceMediaSettings(new SourceCorrection(.5), SourceAudioMapping.SwapStereo,
        new[] { new SourceMarker("bad", "Out of range", 99), new SourceMarker("m", "Good", 2),
            new SourceMarker("m", "Duplicate", 3) },
        new[] { new SourceSubclip("s", "Good", 1, 4), new SourceSubclip("m", "Duplicate", 1, 3) },
        new[] { new StackEffect("bad", StackEffectKind.Blur, 999),
            new StackEffect("fx", StackEffectKind.Blur, 1) });
    var notes = new List<string>();
    var repaired = SourceMediaSettings.Repair(damaged, 10, true, true, "stereo", notes.Add);
    Expect(SourceMediaSettings.IsValid(repaired, 10, true, true, "stereo"), "repaired settings invalid");
    Expect(repaired.MarkerList.Single().Id == "m" && repaired.SubclipList.Single().Id == "s" &&
        repaired.EffectList.Single().Id == "fx" && repaired.Correction == damaged.Correction &&
        repaired.AudioMapping == damaged.AudioMapping && notes.Count == 3, "valid settings lost in repair");
    notes.Clear();
    var mono = SourceMediaSettings.Repair(repaired, 10, true, true, "mono", notes.Add);
    Expect(mono.AudioMapping == SourceAudioMapping.Original && mono.SubclipList.Count == 1 &&
        mono.Correction == repaired.Correction && notes.Count == 1, "mapping repair erased other settings");
});

Check("source selection and commit validation preserve offline annotations", () =>
{
    var folder = Path.Combine(Path.GetTempPath(), "cv-source-commit-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    try
    {
        var onlinePath = Path.Combine(folder, "online.mov");
        File.WriteAllText(onlinePath, "first contents");
        var project = new EditorProject();
        var offline = new MediaAsset { FilePath = Path.Combine(folder, "missing.mov"),
            HasVideo = true, HasAudio = true, DurationSeconds = 12, AudioChannelLayout = "stereo" };
        var online = new MediaAsset { FilePath = onlinePath, HasVideo = true, HasAudio = true,
            DurationSeconds = 11.9, AudioChannelLayout = "stereo" };
        project.Media.Add(offline); project.Media.Add(online);
        var sources = project.Media.ToArray();
        Expect(ReferenceEquals(MediaLibraryService.ResolveSourceSelection(sources, offline.Id), offline),
            "offline request silently substituted unrelated footage");
        Expect(MediaLibraryService.ResolveSourceSelection(sources, "removed-id") is null,
            "removed source silently substituted unrelated footage");
        Expect(MediaLibraryService.IsSuitableReplacement(offline, online, 0), "initial candidate unexpectedly rejected");
        offline.SourceSettings = new SourceMediaSettings(Subclips: new[] { new SourceSubclip("s", "Late", 11, 12) });
        Expect(MediaLibraryService.RequiredSourceEnd(project, offline) == 12 &&
            !MediaLibraryService.IsSuitableReplacement(offline, online,
                MediaLibraryService.RequiredSourceEnd(project, offline)), "new annotation not revalidated");
        var stamp = MediaSourceFileStamp.Capture(onlinePath);
        Expect(stamp.Matches(onlinePath), "unchanged probe rejected");
        File.AppendAllText(onlinePath, "changed");
        Expect(!stamp.Matches(onlinePath), "changed destination accepted");
    }
    finally { Directory.Delete(folder, recursive: true); }
});

Check("oversized source metadata cannot replace a readable project", () =>
{
    var folder = Path.Combine(Path.GetTempPath(), "cv-project-size-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    var path = Path.Combine(folder, "project.crypticvideo");
    try
    {
        var project = new EditorProject();
        var baseline = ProjectFileService.Capture(project, path, false, 300, 300);
        ProjectFileService.SaveAsync(baseline, path).GetAwaiter().GetResult();
        var oldBytes = File.ReadAllBytes(path);
        var markers = Enumerable.Range(0, SourceMediaSettings.MaxAnnotations)
            .Select(i => new SourceMarker(i.ToString(), new string('m', 128), 1)).ToArray();
        var settings = new SourceMediaSettings(Markers: markers);
        for (var i = 0; i < 200; i++)
            project.Media.Add(new MediaAsset { FilePath = Path.Combine(folder, i + ".mov"),
                DurationSeconds = 10, HasVideo = true, SourceSettings = settings });
        var oversized = ProjectFileService.Capture(project, path, false, 300, 300);
        bool refused = false;
        try { ProjectFileService.SaveAsync(oversized, path).GetAwaiter().GetResult(); }
        catch (InvalidDataException) { refused = true; }
        Expect(refused && File.ReadAllBytes(path).SequenceEqual(oldBytes), "oversized save replaced prior valid project");
        var reopened = ProjectFileService.ReadAsync(path).GetAwaiter().GetResult();
        Expect(reopened.Media.Count == 0, "previous project no longer readable");
    }
    finally { Directory.Delete(folder, recursive: true); }
});

Check("recording generations protect relink history, persisted analysis and attribute clipboard", () =>
{
    var folder = Path.Combine(Path.GetTempPath(), "cv-recording-generation-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    try
    {
        var originalPath = Path.Combine(folder, "original.mov");
        var copyPath = Path.Combine(folder, "same.mov");
        var changedPath = Path.Combine(folder, "changed.mov");
        File.WriteAllText(originalPath, "original recording");
        File.Copy(originalPath, copyPath);
        File.WriteAllText(changedPath, "different recording");
        MediaAsset Asset(string path, double duration = 20) => new()
        {
            FilePath = path, HasAudio = true, HasVideo = true, DurationSeconds = duration,
            FramesPerSecond = 30, Width = 1920, Height = 1080, AudioChannelLayout = "stereo"
        };
        var source = Asset(originalPath);
        var stamp = MediaSourceFileStamp.Capture(originalPath);
        source.ContentSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            File.ReadAllBytes(originalPath))).ToLowerInvariant();
        source.FingerprintSize = stamp.Size;
        source.FingerprintWriteTicks = stamp.LastWriteTicks;
        File.Delete(originalPath);
        var exact = Asset(copyPath);
        MediaLibraryService.VerifyEquivalentRecordingAsync(source, exact,
            MediaSourceFileStamp.Capture(copyPath)).GetAwaiter().GetResult();
        var same = MediaLibraryService.WithRelinkedFile(source, exact);
        Expect(!MediaSourceTransaction.RecordingChanged(source, same) &&
            SourceProcessingService.AudioIdentity(same) == SourceProcessingService.AudioIdentity(source),
            "verified identical relink invalidated source identity");

        var project = new EditorProject();
        project.Media.Add(source);
        var clip = project.AddToTimeline(source, 2, 0);
        clip.Duration = 4;
        clip.DialogueCleanup = new DialogueCleanupSettings(EnhanceVoice: true, ReduceNoise: true,
            NoiseBands: new double[15], LoudnessMatchGainDb: 3,
            NoiseSourceIdentity: SourceProcessingService.AudioIdentity(source),
            LoudnessSourceIdentity: SourceProcessingService.AudioIdentity(source));
        clip.Masks.Add(new ClipMask("tracked", Track: new[] { new MaskTrackPoint(0, .5, .5) }));
        clip.Zoom = 1.5;
        var clipboard = ClipAttributeSnapshot.Capture(clip, source);
        var different = MediaLibraryService.WithRelinkedFile(source, Asset(changedPath, 8));
        Expect(different.Id == source.Id && MediaSourceTransaction.RecordingChanged(source, different) &&
            SourceProcessingService.AudioIdentity(source) != SourceProcessingService.AudioIdentity(different),
            "different recording retained analysis identity");
        Expect(MediaSourceTransaction.Problem(project, source, different) is not null,
            "unverified recording accepted with tracked masks");
        var safeClipboard = clipboard.ForTarget(different);
        Expect(safeClipboard.Values.Zoom == 1.5 && safeClipboard.Values.Masks.Count == 1 &&
            safeClipboard.Values.Masks[0].Track is null && safeClipboard.Values.DialogueCleanup.NoiseBands is null &&
            safeClipboard.Values.DialogueCleanup.LoudnessMatchGainDb == 0 &&
            safeClipboard.Values.DialogueCleanup.EnhanceVoice, "unsafe attributes survived or reusable settings lost");
        Expect(clipboard.ForTarget(same).Values.Masks[0].Track?.Count == 1 &&
            clipboard.ForTarget(same).Values.DialogueCleanup.NoiseBands?.Length == 15,
            "verified recording lost reusable analysis");
        clip.Masks.Clear();
        var old = clip.DialogueCleanup;
        var legacy = old with { NoiseSourceIdentity = null, LoudnessSourceIdentity = null };
        Expect(SourceProcessingService.EffectiveCleanup(legacy, different).NoiseBands is null,
            "untagged legacy analysis revived after recording switch");
        var history = new TimelineEditHistory();
        var unsafeState = TimelineState.Capture(project, Array.Empty<string>());
        clip.DialogueCleanup = new DialogueCleanupSettings();
        clip.Duration = 12;
        var longState = TimelineState.Capture(project, Array.Empty<string>());
        clip.Duration = 4;
        var safe = TimelineState.Capture(project, Array.Empty<string>());
        history.Record(unsafeState, longState); history.Record(longState, safe);
        Expect(MediaSourceTransaction.Problem(project, source, different) is null &&
            history.PruneForSource(different, true) == 2 && !history.CanUndo,
            "relink preserved incompatible range or old analysis history");
        clip.DialogueCleanup = old;
        var inactive = project.CreateSequence("Other sequence");
        inactive.Clips.Add(clip.Copy(0, 4, 0));
        Expect(MediaSourceTransaction.InvalidateAudioAnalysis(project, source, different) == 2 &&
            project.Sequences.SelectMany(s => s.Clips).All(c => c.DialogueCleanup.NoiseBands is null),
            "source switch did not invalidate all sequences");
        project.Media[0] = different;
        var path = Path.Combine(folder, "generation.crypticvideo");
        ProjectFileService.SaveAsync(ProjectFileService.Capture(project, path, false, 300, 300), path)
            .GetAwaiter().GetResult();
        var reopened = ProjectFileService.ToModel(ProjectFileService.ReadAsync(path).GetAwaiter().GetResult(), path);
        Expect(reopened.Media.Single().SourceGeneration == different.SourceGeneration &&
            SourceProcessingService.AudioIdentity(reopened.Media.Single()) == SourceProcessingService.AudioIdentity(different),
            "recording generation did not survive save/reopen");
        var conformed = MediaIngestService.WithActivePath(different, Asset(copyPath, 8), changedPath, copyPath);
        Expect(MediaSourceTransaction.RecordingChanged(different, conformed),
            "conformed signal reused prior analysis generation");
    }
    finally { Directory.Delete(folder, recursive: true); }
});

Check("bounded project stream stops before the byte limit", () =>
{
    using var output = new MemoryStream();
    using var bounded = new BoundedProjectWriteStream(output, 8);
    bounded.Write(new byte[5], 0, 5);
    bounded.WriteAsync(new byte[3].AsMemory()).AsTask().GetAwaiter().GetResult();
    var refused = false;
    try { bounded.WriteByte(1); }
    catch (InvalidDataException) { refused = true; }
    Expect(refused && output.Length == 8, "bounded writer crossed its byte limit");
});

Check("source preview pads mixed-frame-rate input before selecting output", () =>
{
    var source = new MediaAsset { FilePath = "24fps.mov", HasVideo = true,
        DurationSeconds = 10, FramesPerSecond = 24 };
    var canvas = SequenceSettings.Default with { FrameRate = SequenceFrameRate.Fps60 };
    foreach (var time in new[] { 0d, .02, 1.137, 9.99 })
    {
        var window = SourceProcessingService.PreviewSequence(source, new(), canvas, new(), time);
        var frame = SourceProcessingService.PreviewFrame(window, time);
        Expect(window.DurationSeconds >= 3d / 24 && window.Clips[0].SourceIn <= time &&
            frame >= 0 && frame < Math.Ceiling(window.DurationSeconds * 60), "insufficient source decode window");
        var represented = window.Clips[0].SourceIn + frame / 60d;
        Expect(represented <= time + 1e-6 && time - represented <= 2d / 60,
            "padded window selected wrong output frame");
    }
});

Check("source edits have independent bounded history and shorter replacements retain static masks", () =>
{
    var project = new EditorProject();
    var source = new MediaAsset { Id = "source", FilePath = "original.mov",
        DurationSeconds = 20, HasVideo = true, Width = 1920, Height = 1080, FramesPerSecond = 30 };
    var replacement = new MediaAsset { Id = source.Id, FilePath = "replacement.mov",
        DurationSeconds = 8, HasVideo = true, Width = 1920, Height = 1080, FramesPerSecond = 30 };
    project.Media.Add(source);
    var clip = project.AddToTimeline(source, 2, 0);
    clip.Duration = 4; clip.SourceIn = 1;
    clip.Masks.Add(new ClipMask("static"));
    Expect(SourceReplacementPolicy.Problem(project, source, replacement) is null,
        "valid shorter source or static mask rejected");
    var history = new TimelineEditHistory();
    var safe = TimelineState.Capture(project, Array.Empty<string>());
    clip.Duration = 12;
    var unsafeState = TimelineState.Capture(project, Array.Empty<string>());
    Expect(history.Record(safe, unsafeState), "compatible history entry missing");
    clip.Duration = 4;
    var after = TimelineState.Capture(project, Array.Empty<string>());
    Expect(history.Record(unsafeState, after), "incompatible history entry missing");
    Expect(history.PruneForSource(replacement) == 2 && !history.CanUndo,
        "undo crossed an incompatible history boundary");
    clip.Masks[0] = clip.Masks[0] with { Track = new[] { new MaskTrackPoint(0, .5, .5) } };
    Expect(SourceReplacementPolicy.Problem(project, source, replacement) is not null &&
        !SourceReplacementPolicy.SnapshotCompatible(TimelineClipState.Capture(clip), replacement),
        "old source tracking could be restored");
    clip.Masks.Clear();
    source.SourceSettings = new SourceMediaSettings(Subclips: new[] { new SourceSubclip("late", "Late", 7, 9) });
    Expect(SourceReplacementPolicy.Problem(project, source, replacement) is not null,
        "replacement cut off a named subclip");
    var before = new SourceMediaSettings();
    var next = before with { Markers = new[] { new SourceMarker("marker", "Action", 2) } };
    var other = new MediaAsset();
    var edits = new SourceEditHistory();
    var first = new SourceEdit(source, source, before, next, "marker", Array.Empty<SourceCleanupChange>());
    var second = new SourceEdit(other, other, before, next, "other marker", Array.Empty<SourceCleanupChange>());
    edits.Record(first); edits.Record(second);
    Expect(ReferenceEquals(edits.Peek(false), second), "wrong source undo order");
    edits.Complete(false, second);
    Expect(ReferenceEquals(edits.Peek(true), second) && ReferenceEquals(edits.Peek(false), first),
        "source redo/undo did not preserve history");
    edits.ForgetAsset(source.Id);
    Expect(edits.Peek(false) is null && ReferenceEquals(edits.Peek(true), second),
        "external source switch removed unrelated source edits");
});

Check("source history discard releases blocked asset chain only", () =>
{
    var a = new MediaAsset { FilePath = "blocked.mov" };
    var b = new MediaAsset { FilePath = "unrelated.mov" };
    var neutral = new SourceMediaSettings();
    var next = neutral with { Markers = new[] { new SourceMarker("m", "Note", 1) } };
    var older = new SourceEdit(a, a, neutral, next, "older", Array.Empty<SourceCleanupChange>());
    var unrelated = new SourceEdit(b, b, neutral, next, "unrelated", Array.Empty<SourceCleanupChange>());
    var blocked = new SourceEdit(a, a, next, neutral, "blocked", Array.Empty<SourceCleanupChange>());
    var later = new SourceEdit(a, a, neutral, next, "later", Array.Empty<SourceCleanupChange>());
    var history = new SourceEditHistory();
    history.Record(older); history.Record(unrelated); history.Record(blocked); history.Record(later);
    history.Complete(false, later);
    Expect(history.DiscardChain(false, older) == 0 && ReferenceEquals(history.Peek(false), blocked),
        "stale discard confirmation changed the history");
    Expect(history.DiscardChain(false, blocked) == 3 && history.Peek(true) is null &&
        ReferenceEquals(history.Peek(false), unrelated), "blocked chain discarded unrelated history or left dependencies");
});

Check("timeline source compatibility boundary preserves contiguous undo and redo", () =>
{
    var project = new EditorProject();
    var source = new MediaAsset { FilePath = "long.mov", HasVideo = true, DurationSeconds = 20 };
    var target = new MediaAsset { Id = source.Id, FilePath = "short.mov", HasVideo = true, DurationSeconds = 8 };
    project.Media.Add(source);
    var clip = project.AddToTimeline(source, 2, 0);
    TimelineState State(double duration, double zoom)
    {
        clip.Duration = duration; clip.Zoom = zoom;
        return TimelineState.Capture(project, Array.Empty<string>());
    }
    var a = State(4, 1);
    var bad = State(12, 1);
    var c = State(4, 1.2);
    var d = State(4, 1.4);
    var e = State(4, 1.6);
    var history = new TimelineEditHistory();
    history.Record(a, bad); history.Record(bad, c); history.Record(c, d); history.Record(d, e);
    Expect(history.PruneForSource(target) == 2, "undo boundary removed wrong prefix");
    Expect(ReferenceEquals(history.Undo(e), d) && ReferenceEquals(history.Undo(d), c) &&
        history.Undo(c) is null, "undo skipped a state or crossed boundary");
    Expect(ReferenceEquals(history.Redo(c), d) && ReferenceEquals(history.Redo(d), e) &&
        history.Redo(e) is null, "retained undo entries did not redo one step at a time");
    var redo = new TimelineEditHistory();
    redo.Record(a, c); redo.Record(c, d); redo.Record(d, bad); redo.Record(bad, e);
    redo.Undo(e); redo.Undo(bad); redo.Undo(d); redo.Undo(c);
    Expect(redo.PruneForSource(target) == 2 &&
        ReferenceEquals(redo.Redo(a), c) && ReferenceEquals(redo.Redo(c), d) &&
        redo.Redo(d) is null, "redo skipped incompatible future state");
});

Check("source draft preview and adaptive workload include inherited effects without mutation", () =>
{
    var asset = new MediaAsset { FilePath = "draft.mov", HasVideo = true, DurationSeconds = 180 };
    var draft = new SourceMediaSettings(new SourceCorrection(.25), Effects:
        Enumerable.Range(0, 20).Select(i => new StackEffect("fx" + i, StackEffectKind.Blur, 2)).ToArray());
    var sequence = SourceProcessingService.PreviewSequence(asset, draft,
        SequenceSettings.Default, new ColourManagementSettings(), 1);
    var render = sequence.Clips.Single();
    Expect(asset.SourceSettings.Correction is null && asset.SourceSettings.EffectList.Count == 0,
        "draft preview mutated project source");
    Expect(render.SourceCorrection == draft.Correction && render.SourceEffects?.Count == 20 &&
        AdaptivePreviewPolicy.EffectiveVideoEffects(render) == 21, "inherited workload missing");
    var heavy = sequence with { DurationSeconds = 180,
        Clips = new[] { render with { Duration = 180, SourceIn = 0 } } };
    var neutral = heavy with { Clips = new[] { heavy.Clips[0] with {
        SourceCorrection = null, SourceEffects = null } } };
    Expect(TimelinePreviewGraph.VideoWindowSeconds(heavy, 0) <
        TimelinePreviewGraph.VideoWindowSeconds(neutral, 0), "source FX did not shorten decoder window");
    var refused = false;
    try { GpuCompositePlan.Build(heavy, new[] { asset }); }
    catch (NotSupportedException) { refused = true; }
    Expect(refused, "native backend accepted unsupported source effects");
});

Check("layout templates strip all VST3 automation and round trip without mutating plugin settings", () =>
{
    var folder = Path.Combine(Path.GetTempPath(), "cv-template-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    try
    {
        var path = Path.Combine(folder, "layout" + ProjectTemplateService.Extension);
        var project = new EditorProject();
        var plug = new Vst3EffectInstance("fx", Path.Combine(folder, "test.vst3"),
            new string('A', 32), "Test plugin", Parameters: new[]
            { new Vst3ParameterSetting(1, .4, new[] { new Vst3AutomationPoint(0, .2), new Vst3AutomationPoint(3, .8) }) });
        project.AudioTracks = project.AudioTracks.Select(a => a with { Vst3Effects = new[] { plug } }).ToArray();
        project.MasterAudio = project.MasterAudio with { Vst3Effects = new[] { plug } };
        var template = ProjectFileService.Capture(project, path, false, 300, 300);
        ProjectTemplateService.Prepare(template, layoutOnly: true);
        ProjectFileService.SaveAsync(template, path).GetAwaiter().GetResult();
        var reopened = ProjectFileService.ToModel(ProjectFileService.ReadAsync(path).GetAwaiter().GetResult(), path);
        var tracks = reopened.AudioTracks.SelectMany(t => t.Vst3Effects ?? Array.Empty<Vst3EffectInstance>()).ToArray();
        var master = reopened.MasterAudio.Vst3Effects!.Single();
        Expect(tracks.Length == project.AudioTracks.Length && tracks.Append(master).All(f =>
            f.Parameters!.Single().Keys is null && f.Parameters.Single().Value == .4),
            "layout template retained plugin automation or lost default values");
        Expect(plug.Parameters!.Single().Keys?.Count == 2, "template mutated live plugin automation");
    }
    finally { Directory.Delete(folder, recursive: true); }
});

Check("professional trim range follows rational sequence frames", () =>
{
    var fps = 30000d / 1001;
    var range = ProfessionalTrimEditing.LoopRange(5, 10, fps);
    Near(range.Start * fps, Math.Round(range.Start * fps), "unaligned loop In");
    Near(range.End * fps, Math.Round(range.End * fps), "unaligned loop Out");
    Expect(range.End > range.Start && range.End <= 10, "invalid bounded loop");
    var tail = ProfessionalTrimEditing.LoopRange(10, 10, fps);
    Expect(tail.End <= 10 && tail.Start < tail.End, "tail range escaped duration");
});

Check("professional trim preserves moved retime and blocks retimed source changes", () =>
{
    var project = new EditorProject();
    project.Clips.Clear();
    var media = new MediaAsset { HasVideo = true, DurationSeconds = 30 };
    project.Media.Add(media);
    var first = new TimelineClip { MediaId = media.Id, Start = 0, Duration = 3, TrackIndex = 2 };
    var follower = new TimelineClip { MediaId = media.Id, Start = 3, Duration = 2,
        TrackIndex = 2, TimeRemap = new ClipTimeRemap(Enabled: true, Points: new[] { new SpeedRampPoint(0, 2) }) };
    project.Clips.Add(first); project.Clips.Add(follower);
    var curve = follower.TimeRemap;
    Expect(TimelinePrecisionEditing.ApplyAdvancedFrames(project, first, TimelineTool.Ripple,
        false, -1, out var applied) && applied == -1, "retimed follower blocked ripple");
    Near(follower.Start, 3 - 1 / project.FrameRate, "retimed follower start");
    Expect(follower.TimeRemap == curve && follower.SourceIn == 0 && follower.Duration == 2,
        "moving retimed clip changed source geometry");
    Expect(!TimelinePrecisionEditing.ApplyAdvancedFrames(project, follower, TimelineTool.Ripple,
        false, -1, out _), "retimed source geometry was altered");
});

Check("professional trim blocks incompatible linked split and preserves exact source marks", () =>
{
    var project = new EditorProject();
    project.Clips.Clear();
    var a = new TimelineClip { Start = 0, Duration = 4, TrackIndex = 2, LinkGroupId = "pair" };
    var b = new TimelineClip { Start = 2, Duration = 2, TrackIndex = 4, IsAudio = true, LinkGroupId = "pair" };
    project.Clips.Add(a); project.Clips.Add(b);
    Expect(!ProfessionalTrimEditing.CanRipple(project, project.Clips,
        c => c.Start < 1 ? ProfessionalTrimEditing.RippleAction.Split :
            ProfessionalTrimEditing.RippleAction.Move), "incompatible split accepted");
    var placement = TimelineWorkflowEditing.ResolveThreePoint(61d / 60, null, 2, 3, 10, 25);
    Near(placement.SourceIn, 61d / 60, "matched source timestamp was quantised");
    Near(placement.Duration, 1, "wrong duration");
});

Check("professional trim track targeting and sync lock survive history and project save", () =>
{
    var project = new EditorProject();
    project.Clips.Clear();
    var before = TimelineState.Capture(project, Array.Empty<string>());
    var id = project.Tracks[0].Id;
    project.Tracks[0] = project.Tracks[0] with { Targeted = false, SyncLocked = false };
    var after = TimelineState.Capture(project, Array.Empty<string>());
    before.Restore(project);
    Expect(project.Tracks[0].Targeted && project.Tracks[0].SyncLocked, "undo did not restore track policies");
    after.Restore(project);
    Expect(!project.Tracks[0].Targeted && !project.Tracks[0].SyncLocked, "redo did not restore policies");
    var path = Path.Combine(Path.GetTempPath(), "cv-trim-" + Guid.NewGuid().ToString("N") + ".crypticvideo");
    try
    {
        ProjectFileService.SaveAsync(ProjectFileService.Capture(project, path, false, 300, 300), path)
            .GetAwaiter().GetResult();
        var restored = ProjectFileService.ToModel(ProjectFileService.ReadAsync(path).GetAwaiter().GetResult(), path);
        var track = restored.Tracks.Single(t => t.Id == id);
        Expect(!track.Targeted && !track.SyncLocked, "track policies lost during project round-trip");
    }
    finally { if (File.Exists(path)) File.Delete(path); }
});

Check("professional trim Match Frame skips unsupported and hidden sources", () =>
{
    var project = new EditorProject();
    project.Clips.Clear();
    var path = Path.Combine(Path.GetTempPath(), "cv-match-" + Guid.NewGuid().ToString("N") + ".mp4");
    try
    {
        File.WriteAllBytes(path, new byte[] { 0 });
        var asset = new MediaAsset { FilePath = path, HasVideo = true, DurationSeconds = 5 };
        project.Media.Add(asset);
        var adjustment = new TimelineClip { IsAdjustmentLayer = true, TrackIndex = 0, Start = 0, Duration = 4 };
        var hidden = new TimelineClip { MediaId = asset.Id, TrackIndex = 1, Start = 0, Duration = 4 };
        var direct = new TimelineClip { MediaId = asset.Id, TrackIndex = 2, Start = 0, Duration = 4 };
        project.Clips.Add(adjustment); project.Clips.Add(hidden); project.Clips.Add(direct);
        project.Tracks[1] = project.Tracks[1] with { Visible = false };
        project.PlayheadSeconds = 1;
        Expect(ProfessionalTrimEditing.MatchCandidates(project, adjustment.Id).SequenceEqual(new[] { direct }),
            "unsupported or hidden media obscured direct source");
        project.Tracks[1] = project.Tracks[1] with { Visible = true };
        Expect(ProfessionalTrimEditing.MatchCandidates(project, direct.Id).First() == direct,
            "selected eligible source did not win");
        project.Tracks[2] = project.Tracks[2] with { Targeted = false };
        Expect(ProfessionalTrimEditing.AtPlayhead(project, direct.Id) == hidden,
            "untargeted source remained selectable");
    }
    finally { File.Delete(path); }
});

Check("legacy timeline tracks default to targeted and sync locked", () =>
{
    var legacy = JsonSerializer.Deserialize<TimelineTrack>(
        "{\"Id\":\"old-track\",\"Name\":\"Video\",\"Kind\":0}");
    Expect(legacy is { Targeted: true, SyncLocked: true },
        "older project track defaults changed");
});

Check("professional trim decoder reuses only aligned conformed frames and bounds resources", () =>
{
    var cfr = new MediaAsset { FilePath = "cfr.mp4", ConformedFilePath = "cfr.mp4",
        HasVideo = true, FramesPerSecond = 60, DurationSeconds = 10 };
    Expect(TrimSourceFrameCache.CanStream(cfr, 61d / 60, out var index) && index == 61,
        "aligned conformed source was not reusable");
    Expect(!TrimSourceFrameCache.CanStream(cfr, 1.01, out _), "off-grid seek used synthetic index");
    var camera = new MediaAsset { FilePath = "camera.mp4", FramesPerSecond = 60,
        HasVideo = true, DurationSeconds = 10 };
    Expect(!TrimSourceFrameCache.CanStream(camera, 1, out _), "unknown cadence assumed CFR");
    Expect(TrimSourceFrameCache.MaximumFrames <= 16 && TrimSourceFrameCache.MaximumPipes <= 4,
        "unbounded trim cache");
    Expect(EditingShortcuts.Validate(EditingShortcuts.Defaults(), out _), "trim shortcuts collide");
});

Check("one-frame and mixed-rate source marks retain exact precision", () =>
{
    var fps = 30d;
    foreach (var frames in new[] { 1, 2, 4, 30 })
    {
        var p = TimelineWorkflowEditing.ResolveThreePoint(0, frames / fps, 0, null, 10, fps);
        Near(p.Duration * fps, frames, "source duration lost a frame");
        Near(p.RecordOut * fps, frames, "record duration lost a frame");
    }
    var matched = TimelineWorkflowEditing.ResolveThreePoint(61d / 60, null, 2, 3, 10, 25);
    Near(matched.SourceIn, 61d / 60, "matched PTS changed");
});

Check("video-only overwrite preserves independent linked audio without duplicated sound", () =>
{
    var project = new EditorProject();
    var original = new MediaAsset { HasVideo = true, HasAudio = true, DurationSeconds = 10 };
    var silent = new MediaAsset { HasVideo = true, DurationSeconds = 10 };
    project.Media.Add(original); project.Media.Add(silent);
    var video = new TimelineClip { MediaId = original.Id, TrackIndex = 2, Duration = 8, LinkGroupId = "pair" };
    var audio = new TimelineClip { MediaId = original.Id, TrackIndex = 3, IsAudio = true, Duration = 8, LinkGroupId = "pair" };
    project.Clips.Add(video); project.Clips.Add(audio);
    TimelineWorkflowEditing.PlaceMedia(project, silent, 2,
        new TimelineWorkflowEditing.Placement(0, 2, 2, 4),
        TimelineWorkflowEditing.PlacementMode.Overwrite);
    var remaining = project.Clips.Where(c => !c.IsAudio && c.MediaId == original.Id).OrderBy(c => c.Start).ToArray();
    Expect(remaining.Length == 2 && remaining.All(c => c.SuppressEmbeddedAudio && c.LinkGroupId == ""),
        "retained original video would double the original audio");
    Expect(project.Clips.Contains(audio) && audio.Duration == 8 && audio.Start == 0,
        "video-only overwrite damaged original audio");
});

Check("joint paste overwrite retains matching split link groups", () =>
{
    var project = new EditorProject();
    var media = new MediaAsset { HasVideo = true, HasAudio = true, DurationSeconds = 10 };
    project.Media.Add(media);
    var video = new TimelineClip { MediaId = media.Id, TrackIndex = 2, Duration = 8, LinkGroupId = "pair" };
    var audio = new TimelineClip { MediaId = media.Id, TrackIndex = 3, Duration = 8, IsAudio = true, LinkGroupId = "pair" };
    project.Clips.Add(video); project.Clips.Add(audio);
    var clipboard = new[] {
        TimelineClipState.Capture(new TimelineClip { MediaId = media.Id, TrackIndex = 2, Duration = 2, LinkGroupId = "new" }),
        TimelineClipState.Capture(new TimelineClip { MediaId = media.Id, TrackIndex = 3, Duration = 2, IsAudio = true, LinkGroupId = "new" })
    };
    TimelineWorkflowEditing.Paste(project, clipboard, 2, TimelineWorkflowEditing.PlacementMode.Overwrite);
    var tail = project.Clips.Where(c => c.Start == 4).ToArray();
    Expect(tail.Length == 2 && tail[0].LinkGroupId != "" && tail[0].LinkGroupId == tail[1].LinkGroupId,
        "joint overwrite split A/V into different groups");
});

Check("ordinary caption split crops both halves", () =>
{
    var project = new EditorProject();
    var c = new TimelineClip { TrackIndex = 2, Duration = 4 };
    c.CaptionWords.AddRange(new[] { new CaptionWordTiming("one", 0, 1),
        new CaptionWordTiming("two", 1.5, 2.5), new CaptionWordTiming("three", 3, 4) });
    project.Clips.Add(c);
    Expect(TimelineEditing.Split(project, new[] { c.Id }, 2), "split rejected");
    var parts = project.Clips.OrderBy(x => x.Start).ToArray();
    Expect(parts.Length == 2 && parts.All(x => CaptionWordTiming.Valid(x.CaptionWords, x.Duration)),
        "caption words outside split clip");
    Near(parts[0].CaptionWords.Last().End, 2, "left crossing word not cropped");
    Near(parts[1].CaptionWords.First().Start, 0, "right crossing word not rebased");
});

Check("shared timeline transaction restores failed mutation and leaves no history entry", () =>
{
    var project = new EditorProject();
    var clip = new TimelineClip { TrackIndex = 2, Duration = 4 };
    project.Clips.Add(clip);
    project.PlayheadSeconds = 1;
    var selected = new[] { clip.Id };
    var before = TimelineState.Capture(project, selected);
    var history = new TimelineEditHistory();
    var changed = TimelineEditTransaction.TryApply(project, before, () => selected, () =>
    {
        clip.Duration = 1;
        project.Clips.Add(new TimelineClip { TrackIndex = 2, Start = 1, Duration = 1 });
        project.PlayheadSeconds = 2;
        throw new InvalidOperationException("injected failure");
    }, out var after, out var error, out var restored);
    Expect(!changed && restored && after is null && error is InvalidOperationException && !history.CanUndo,
        "failed edit published a transaction");
    Expect(before.SameClips(TimelineState.Capture(project, selected)), "rollback changed timeline");
    Near(project.PlayheadSeconds, 1, "rollback did not restore playhead");
});

Check("editing transaction rejects invalid timing and does not replace unaffected clips", () =>
{
    var project = new EditorProject();
    var first = new TimelineClip { TrackIndex = 2, Duration = 4 };
    var second = new TimelineClip { TrackIndex = 1, Start = 8, Duration = 3 };
    project.Clips.Add(first); project.Clips.Add(second);
    var before = TimelineState.Capture(project, new[] { first.Id });
    var ok = TimelineEditTransaction.TryApply(project, before, () => before.Selection, () =>
    {
        first.Duration = -1;
        return true;
    }, out var after, out var error, out var restored);
    Expect(!ok && restored && after is null && error is InvalidOperationException,
        "invalid edit was committed");
    Expect(ReferenceEquals(project.Clips[1], second), "rollback replaced unrelated clip");
    Expect(before.SameClips(TimelineState.Capture(project, before.Selection)), "rollback lost state");
    var noOp = TimelineEditTransaction.TryApply(project, before, () => before.Selection,
        () => true, out _, out _, out _);
    Expect(!noOp, "successful no-op published an edit");
});

Check("rollback recovers a clip whose keyframes cannot be serialized", () =>
{
    var project = new EditorProject();
    var clip = new TimelineClip { TrackIndex = 2, Duration = 4 };
    project.Clips.Add(clip);
    var before = TimelineState.Capture(project, Array.Empty<string>());
    var ok = TimelineEditTransaction.TryApply(project, before, () => before.Selection, () =>
    {
        // A malformed nested payload is rejected by System.Text.Json.
        clip.Keyframes.Add(new ClipKeyframe(ClipKeyframeProperty.Zoom, 0, double.NaN));
        return true;
    }, out var after, out var error, out var restored);
    Expect(!ok && restored && after is null && error is not null, "serialization failure escaped rollback");
    Expect(before.SameClips(TimelineState.Capture(project, before.Selection)), "rollback lost original clip");
});

Check("history rejection leaves cursor intact and render-only rollback stays clean", () =>
{
    var project = new EditorProject();
    var asset = new MediaAsset { FilePath = "deleted.mov", HasVideo = true, DurationSeconds = 5 };
    project.Media.Add(asset);
    var clip = project.AddToTimeline(asset, 2, 0);
    var before = TimelineState.Capture(project, Array.Empty<string>());
    project.Clips.Remove(clip);
    var after = TimelineState.Capture(project, Array.Empty<string>());
    var history = new TimelineEditHistory();
    history.Record(before, after);
    project.Media.Remove(asset);
    var target = history.Peek(false)!;
    bool rejected = false;
    try { TimelineEditValidation.Validate(project, after, target); }
    catch (InvalidOperationException) { rejected = true; }
    Expect(rejected && history.CanUndo && !history.CanRedo && ReferenceEquals(target, history.Peek(false)),
        "rejected undo moved history or accepted missing source");
    var state = new ProjectEditState();
    state.InvalidateRender();
    Expect(state.RenderRevision == 1 && state.DocumentRevision == 0 && !state.IsDirty,
        "rollback dirtied document");
});

Check("snapshot cache detects in-place nested edits and preserves prior payload", () =>
{
    var clip = new TimelineClip { TrackIndex = 2, Duration = 4 };
    var bands = new double[15];
    clip.DialogueCleanup = new DialogueCleanupSettings(NoiseBands: bands);
    var before = TimelineClipState.Capture(clip);
    var unchanged = TimelineClipState.Capture(clip);
    Expect(ReferenceEquals(before.DialogueCleanupJson, unchanged.DialogueCleanupJson), "unchanged payload serialized");
    bands[0] = -17;
    var after = TimelineClipState.Capture(clip);
    Expect(before.DialogueCleanupJson != after.DialogueCleanupJson &&
        before.Restore().DialogueCleanup.NoiseBands![0] == 0, "nested edit missed or history aliased");
});

Check("bounded history keeps contiguous ordered entries", () =>
{
    var stack = new BoundedEditStack<object>(10);
    var first = new object(); var second = new object(); var third = new object();
    stack.Push(first,1,4); stack.Push(second,2,4); stack.Push(third,3,4);
    Expect(stack.Count == 2 && stack.Bytes == 8 && stack.OldestOrder == 2 && ReferenceEquals(stack.Peek,third),
        "history did not evict the far end");
    Expect(EditHistoryOrder.Prefer(3,2,false) && EditHistoryOrder.Prefer(2,3,true),
        "mixed undo/redo ordering incorrect");
});

Check("history eviction exposes a global contiguous boundary", () =>
{
    var stack = new BoundedEditStack<object>(8);
    stack.Push(new object(),1,4); stack.Push(new object(),3,4); stack.Push(new object(),5,4);
    Expect(stack.TakeEviction()==1,"missing eviction boundary");
    var other = new BoundedEditStack<object>(32);
    other.Push(new object(),1,4); other.Push(new object(),2,4);
    other.DiscardBeyond(false,1);
    Expect(other.Count==1 && other.Order==2,"global prefix not trimmed");
});

Check("title snapshot detaches mutable shape lists", () =>
{
    var shapes = new List<MotionShape> { new(X:10) };
    var clip = new TimelineClip { TrackIndex=2,Duration=4,Title=new TitleGraphic(Shapes:shapes) };
    var before=TimelineClipState.Capture(clip);
    shapes[0]=shapes[0] with { X=20 };
    var after=TimelineClipState.Capture(clip);
    Expect(before.Title!.Shapes![0].X==10 && after.Title!.Shapes![0].X==20 &&
        before==TimelineClipState.Capture(before.Restore()),"title shape history aliased");
});

Check("disjoint edited regions preserve the intervening still cache", () =>
{
    var project = new EditorProject();
    var clip = new TimelineClip { TrackIndex=2, Start=1, Duration=2 };
    project.Clips.Add(clip);
    var before = TimelineState.Capture(project, Array.Empty<string>());
    clip.Start=10;
    var after = TimelineState.Capture(project, Array.Empty<string>());
    var impact = TimelineEditImpact.Between(before, after);
    Expect(impact.CanReuseStills && impact.Ranges.Count == 2 &&
        impact.Ranges[0].Start == 1 && impact.Ranges[0].End == 3 &&
        impact.Ranges[1].Start == 10 && impact.Ranges[1].End == 12,
        "disjoint ranges were collapsed");
    var cache = new CompositeStillCache();
    var rate = project.SequenceSettings.FrameRate;
    var gap = PreviewFrameConsistency.FrameAt(6, rate);
    var old = PreviewFrameConsistency.FrameAt(2, rate);
    cache.Store(1, gap, 0, new byte[FfmpegMediaService.FrameByteCount]);
    cache.Store(1, old, 0, new byte[FfmpegMediaService.FrameByteCount]);
    cache.AdvanceRevision(1, 2, 0, rate, impact);
    Expect(cache.TryGet(2, gap, 0, out _) && !cache.TryGet(2, old, 0, out _),
        "gap was evicted or affected frame retained");
});

Check("selective still cache promotes only unaffected current-proxy frames", () =>
{
    var project = new EditorProject();
    var clip = new TimelineClip { TrackIndex=2, Start=1, Duration=2 };
    project.Clips.Add(clip);
    var before = TimelineState.Capture(project,Array.Empty<string>());
    clip.Start=2;
    var after=TimelineState.Capture(project,Array.Empty<string>());
    var impact=TimelineEditImpact.Between(before,after);
    Expect(impact.CanReuseStills,"plain local edit not eligible");
    var stills=new CompositeStillCache();
    var rate=project.SequenceSettings.FrameRate;
    var affected=PreviewFrameConsistency.FrameAt(2,rate);
    var outside=PreviewFrameConsistency.FrameAt(8,rate);
    stills.Store(10,affected,4,new byte[FfmpegMediaService.FrameByteCount]);
    stills.Store(10,outside,4,new byte[FfmpegMediaService.FrameByteCount]);
    stills.Store(10,outside,3,new byte[FfmpegMediaService.FrameByteCount]);
    stills.AdvanceRevision(10,11,4,rate,impact);
    Expect(stills.Count==1 && stills.TryGet(11,outside,4,out _) &&
        !stills.TryGet(11,affected,4,out _) && !stills.TryGet(11,outside,3,out _),
        "stale/affected still promoted or unaffected still lost");
});

Check("timeline and source histories preserve one chronological replay order", () =>
{
    var project = new EditorProject();
    var before=TimelineState.Capture(project,Array.Empty<string>());
    project.Markers.Add(new TimelineMarker("ordered",1,"marker"));
    var after=TimelineState.Capture(project,Array.Empty<string>());
    var timeline=new TimelineEditHistory();
    timeline.Record(before,after);
    var asset=new MediaAsset { FilePath="ordered.mov", HasVideo=true, DurationSeconds=5 };
    var sources=new SourceEditHistory();
    var entry=new SourceEdit(asset,asset,new SourceMediaSettings(),new SourceMediaSettings(),
        "source",Array.Empty<SourceCleanupChange>());
    sources.Record(entry);
    Expect(EditHistoryOrder.Prefer(sources.Order(false),timeline.Order(false),false),
        "newest source edit not preferred");
    sources.Complete(false,entry);
    timeline.Complete(false,after,before);
    Expect(EditHistoryOrder.Prefer(timeline.Order(true),sources.Order(true),true),
        "oldest timeline redo not preferred");
});

Check("save point equality includes project edits but excludes navigation", () =>
{
    var project = new EditorProject();
    var path = Path.Combine(Path.GetTempPath(),"savepoint.crypticvideo");
    string Fingerprint() => ProjectSaveFingerprint.Of(ProjectFileService.Capture(project,path,false,310,290));
    var original = Fingerprint();
    project.PlayheadSeconds = 2;
    Expect(Fingerprint() == original,"navigation changed save point");
    project.Markers.Add(new TimelineMarker("save-marker",1,"marker"));
    var state = new ProjectEditState();
    state.SetSavedFingerprint(original);
    state.Changed(false);
    Expect(!state.ReconcileSavedFingerprint(Fingerprint()) && state.IsDirty,"modified project marked clean");
    project.Markers.Clear();
    Expect(state.ReconcileSavedFingerprint(Fingerprint()) && !state.IsDirty,"undo to save point still dirty");
});

Check("timeline history shares unchanged payloads and preserves unrelated clip identity", () =>
{
    var project = new EditorProject();
    var first = new TimelineClip { TrackIndex = 2, Duration = 4 };
    var second = new TimelineClip { TrackIndex = 1, Start = 8, Duration = 3 };
    project.Clips.Add(first); project.Clips.Add(second);
    var before = TimelineState.Capture(project, new[] { first.Id });
    first.Start = 5; first.TrackIndex = 0;
    var after = TimelineState.Capture(project, new[] { first.Id });
    var impact = TimelineEditImpact.Between(before, after);
    Expect(impact.RenderChanged && !impact.FullSequence && impact.Ranges.Count == 2 &&
        impact.Ranges.Any(r => r.Track == 2 && r.Start == 0 && r.End == 4) &&
        impact.Ranges.Any(r => r.Track == 0 && r.Start == 5 && r.End == 9), "old/new range lost");
    var history = new TimelineEditHistory();
    Expect(history.Record(before, after), "edit not recorded");
    Expect(ReferenceEquals(before.Clips[1], after.Clips[1]), "unchanged payload duplicated");
    history.Undo(after)!.Restore(project);
    Expect(ReferenceEquals(project.Clips[1], second), "undo replaced unrelated clip");
    history.Redo(before)!.Restore(project);
    Expect(ReferenceEquals(project.Clips[1], second), "redo replaced unrelated clip");
    Expect(after.SameClips(TimelineState.Capture(project, after.Selection)), "redo lost state");
});

Check("document revisions distinguish metadata, renders and stale save completion", () =>
{
    var state = new ProjectEditState();
    state.Changed(render: false);
    var saved = state.DocumentRevision;
    Expect(state.RenderRevision == 0 && state.IsDirty, "metadata invalidated render revision");
    state.Changed(render: true);
    state.Saved(saved);
    Expect(state.IsDirty && state.RenderRevision == 1, "stale save cleared a later edit");
    state.Saved(state.DocumentRevision);
    Expect(!state.IsDirty, "current save did not clear dirty state");
    var project = new EditorProject();
    var before = TimelineState.Capture(project, Array.Empty<string>());
    project.Markers.Add(new TimelineMarker("m", 1, "Marker"));
    var after = TimelineState.Capture(project, Array.Empty<string>());
    var impact = TimelineEditImpact.Between(before, after);
    Expect(!before.SameClips(after) && !impact.RenderChanged, "marker edit invalidated render");
    state.Replace(recovered: true);
    Expect(state.IsDirty && state.LastAutosavedRevision == state.DocumentRevision,
        "recovery revision not initialized");
});

Check("bounded native-deadline playback completes at Out without truncating snapshot", () =>
{
    var sequence = new RenderSequence(Array.Empty<RenderClip>(), 4, SequenceSettings.Default);
    var frame = 1d / sequence.FramesPerSecond;
    var start = 10 * frame;
    var end = 14 * frame;
    var shown = new List<double>();
    using var player = new FfmpegTimelinePreviewPlayer();
    var complete = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
    player.GpuFrameDue += (_, time) => { shown.Add(time); return Task.FromResult(true); };
    player.SegmentFinished += (_, time) => complete.TrySetResult(time);
    player.PlaybackFailed += (_, error) => complete.TrySetException(new InvalidOperationException(error));
    player.Play(sequence, start, PreviewDecodeMode.Software, gpuFirst: true, endAt: end);
    Near(complete.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult(), end,
        "bounded playback completed at the wrong cursor");
    Expect(shown.Count > 0 && shown.All(t => t >= start - 1e-7 && t < end - 1e-7),
        "bounded playback presented out-of-range frames");
    Near(sequence.DurationSeconds, 4, "canonical snapshot duration was changed");
});

Check("professional trim timestamp validation rejects neighboring frames", () =>
{
    var fps = 30000d / 1001;
    Expect(TrimSourceFrameCache.MatchesGrid(1.034, 31, fps), "container PTS rounding rejected");
    Expect(!TrimSourceFrameCache.MatchesGrid(1.068, 31, fps), "adjacent frame accepted");
});

Check("PR6 HDR monitor mode and GPU viewer-only shader constants", () =>
{
    var pq = new ColourManagementSettings(WorkingSpace:
        VideoColourSpace.Rec2020Pq, PreviewToneMap: SdrToneMap.Mobius,
        HdrPeakNits: 1000);
    var hlg = pq with { WorkingSpace = VideoColourSpace.Rec2020Hlg };
    var sdr = new ColourManagementSettings();
    var hdrMedia = new MediaColourInfo(
        Detected: SourceColourOverride.Rec2020Pq, BitDepth: 10,
        MaxCll: 1200, MaxFall: 400);

    Expect(ProfessionalViewerPolicy.IsHdr(pq) &&
        ProfessionalViewerPolicy.IsHdr(hlg) &&
        ProfessionalViewerPolicy.IsHdr(sdr, new[] { hdrMedia }) &&
        !ProfessionalViewerPolicy.IsHdr(sdr),
        "HDR monitor classification lost PQ, HLG or tagged source support");
    var label = ProfessionalViewerPolicy.MonitoringLabel(
        pq, gpuPrepared: true, gpuNative: true);
    Expect(label.Contains("PQ") && label.Contains("D3D11") &&
        label.Contains("NOT native HDR") &&
        !ProfessionalViewerPolicy.MonitoringLabel(
            sdr, false, false).Contains("D3D11"),
        "GPU monitor mislabeled tone-mapped Rec709 as native HDR10 output");
    Expect(ProfessionalViewerPolicy.ToneMapLabel(
            SdrToneMap.Mobius) == "Mobius" &&
        ProfessionalViewerPolicy.FalseColourBand(.01) == 0 &&
        ProfessionalViewerPolicy.FalseColourBand(.99) == 6 &&
        ProfessionalViewerPolicy.FalseColourBand(.5) == 3 &&
        ProfessionalViewerPolicy.Zebra(1, 1, 1, .90) &&
        !ProfessionalViewerPolicy.Zebra(.5, .5, .5, .90),
        "display-referred false-colour or zebra levels were misclassified");
    Near(ProfessionalViewerPolicy.ClampZebraThreshold(double.NaN),
        .90, "invalid monitor threshold was not sanitized");

    var layerConstants = new GpuLayerConstants[3];
    var times = new[] { 0d, -1d, 12d };
    ProfessionalViewerPolicy.ApplyGpuMonitor(layerConstants,
        times, ViewerSignalMode.FalseColour, .95);
    Expect(layerConstants[0].Additional == default &&
        layerConstants[1].Additional == default &&
        layerConstants[2].Additional.X == (int)ViewerSignalMode.FalseColour,
        "GPU analysis was applied to an intermediate or inactive stage");
    Near(layerConstants[2].Additional.Y, .95f,
        "GPU zebra threshold lost float precision");
    var gapConstants = new GpuLayerConstants[3];
    ProfessionalViewerPolicy.ApplyGpuMonitor(gapConstants,
        new[] { -1d, -1d, -1d }, ViewerSignalMode.FalseColour, .90);
    Expect(gapConstants[0].Additional.X == (int)ViewerSignalMode.FalseColour &&
        gapConstants[1].Additional == default && gapConstants[2].Additional == default,
        "background-only GPU monitor was not encoded");
    var unchanged = new GpuLayerConstants[1];
    ProfessionalViewerPolicy.ApplyGpuMonitor(unchanged,
        new[] { 0d }, ViewerSignalMode.Clean, .90);
    Expect(unchanged[0].Additional == default,
        "clean GPU preview modified the original shader output");

    var baseline = GpuAdvancedPreparationService.ProfileFor(false);
    var hdrMonitor = GpuAdvancedPreparationService.ProfileFor(true);
    Expect(baseline.Width == 960 && baseline.Height == 540 &&
        hdrMonitor.Width == 1920 && hdrMonitor.Height == 1080 &&
        hdrMonitor.BitrateKbps > baseline.BitrateKbps,
        "HDR monitor profile changed standard advanced preview or failed to prepare 1080p");

    var project = new EditorProject();
    var child = new EditorSequence();
    var asset = new MediaAsset { HasVideo = true, ColourInfo = hdrMedia };
    project.Media.Add(asset);
    project.Sequences.Add(child);
    child.Clips.Add(new TimelineClip { MediaId = asset.Id, TrackIndex = 0, Duration = 1 });
    project.Clips.Add(new TimelineClip { SourceSequenceId = child.Id, TrackIndex = 0, Duration = 1 });
    Expect(ProfessionalViewerPolicy.HasHdrSource(project), "nested PQ media not classified");
    asset.ColourInfo = hdrMedia with { Detected = SourceColourOverride.Rec2020Hlg };
    Expect(ProfessionalViewerPolicy.HasHdrSource(project), "nested HLG media not classified");
    asset.ColourInfo = hdrMedia with { Override = SourceColourOverride.Rec709 };
    Expect(!ProfessionalViewerPolicy.HasHdrSource(project), "manual SDR override ignored");

    var reference = new MediaAsset { HasVideo = true, Width = 1920, Height = 1080,
        DurationSeconds = 10, VideoCodec = "h264", PixelFormat = "yuv420p",
        ColourInfo = new MediaColourInfo(Detected: SourceColourOverride.Rec709) };
    Expect(GpuAdvancedPreparationService.MatchesProfile(reference, 10, 30, hdrMonitor) &&
        !GpuAdvancedPreparationService.MatchesProfile(reference, 10, 30, baseline) &&
        !GpuAdvancedPreparationService.MatchesProfile(reference, 20, 30, hdrMonitor),
        "prepared cache accepted the wrong resolution or duration");
    reference.ColourInfo = hdrMedia;
    Expect(!GpuAdvancedPreparationService.MatchesProfile(reference, 10, 30, hdrMonitor),
        "HDR-tagged file accepted as prepared SDR reference");
    Expect(GpuAdvancedPreparationService.EstimatedPreparationBytes(300, hdrMonitor) >
        1_312_500_000L, "insufficient space reservation for a five-minute HDR reference");
});

Check("predictive cache recognizes repeated jumps without expanding tile budgets", () =>
{
    var predictor = new PreviewNavigationPredictor();
    var ticks = Stopwatch.GetTimestamp();
    var interval = Stopwatch.Frequency / 10; // Deterministic 100 ms gestures
    predictor.ObserveFrame(0, ticks);
    predictor.ObserveFrame(180, ticks + interval);
    predictor.ObserveFrame(360, ticks + interval * 2);
    var hints = predictor.Hints(playing: false,
        highMemoryPressure: false, segmentCount: 30);
    Expect(hints.Direction == 1 && hints.PredictedTile == 3 &&
        hints.PredictionConfidence >= .65,
        "repeat forward jumps did not predict the next tile");
    var predicted = PreviewSchedulingPolicy.CachePriority(2, 30, hints);
    Expect(predicted[0] == 2 && predicted[1] == 3 &&
        predicted.Count <= 7 && predicted.Distinct().Count() == predicted.Count,
        "cache prediction displaced current tile, duplicated work or exceeded budget");

    // A regular 3-tile jump should be prioritised over the usual
    // immediately adjacent tile, without ever jumping beyond bounds.
    predictor.Reset();
    predictor.ObserveFrame(0, ticks);
    predictor.ObserveFrame(540, ticks + interval);
    predictor.ObserveFrame(1080, ticks + interval * 2);
    var jump = predictor.Hints(playing: false,
        highMemoryPressure: false, segmentCount: 20);
    var priority = PreviewSchedulingPolicy.CachePriority(6, 20, jump);
    Expect(jump.PredictedTile == 9 && priority[0] == 6 &&
        priority[1] == 9, "repeat long-range jumps were not promoted");

    var limited = PreviewSchedulingPolicy.CachePriority(6, 20,
        jump with { HighMemoryPressure = true });
    Expect(limited.Count <= 3 && limited[0] == 6 &&
        !limited.Contains(9),
        "prediction ignored memory pressure and scheduled speculative long seek");

    predictor.ObserveFrame(540, ticks + interval * 3);
    var back = predictor.Hints(playing: false,
        highMemoryPressure: false, segmentCount: 20,
        nowTicks: ticks + interval * 3);
    Expect(back.Direction == -1 && back.RevisitTile == 6,
        "confirmed A→B→A round-trip did not promote the other region");
    var old = predictor.Hints(false, false, 20,
        nowTicks: ticks + Stopwatch.Frequency * 12);
    Expect(old.PredictedTile == -1 && old.RevisitTile == -1 &&
        old.PredictionConfidence == 0,
        "predictive confidence remained active after a long editing pause");

    var oneWay = new PreviewNavigationPredictor();
    oneWay.ObserveFrame(0, ticks);
    oneWay.ObserveFrame(540, ticks + interval);
    var crossing = oneWay.Hints(false, false, 20,
        nowTicks: ticks + interval);
    Expect(crossing.RevisitTile == -1,
        "ordinary one-way tile crossing was misclassified as A/B navigation");
    var oneWayOrder = PreviewSchedulingPolicy.CachePriority(3, 20, crossing);
    Expect(oneWayOrder[0] == 3 && oneWayOrder[1] == 4,
        "one-way editing promoted a tile behind the playhead");

    var playing = new PreviewNavigationPredictor();
    playing.ObserveFrame(0, ticks, playback: true);
    playing.ObserveFrame(3, ticks + interval, playback: true);
    playing.ObserveFrame(6, ticks + interval * 2, playback: true);
    var predictivePlayback = playing.Hints(true, false, 30,
        framesPerSecond: 30, tileRenderSeconds: 14,
        nowTicks: ticks + interval * 2);
    Expect(predictivePlayback.PredictedTile == 4 &&
        predictivePlayback.PredictionConfidence >= .65,
        "playback predictor stayed within current tile despite slow FFV1 renders");
    var playbackOrder = PreviewSchedulingPolicy.CachePriority(0, 30,
        predictivePlayback);
    Expect(playbackOrder[0] == 0 && playbackOrder[1] == 4 &&
        playbackOrder.Count <= 7,
        "tile-level playback prediction exceeded render budget or lost current tile");
    predictor.Reset();
    var reset = predictor.Hints(false, false, 20);
    Expect(reset.PredictedTile == -1 && reset.RevisitTile == -1,
        "project change reused stale prediction from a previous timeline");
    var defaults = PreviewSchedulingPolicy.CachePriority(2, 20, default);
    Expect(defaults[0] == 2 && defaults[1] == 3,
        "default CacheHints fabricated a revisit to tile zero");
});

Check("native GPU workload predicts render pressure without quality flapping", () =>
{
    var workload = new GpuPreviewWorkloadBudget();
    Expect(workload.SampleCount == 0 && workload.SlowWindows == 0,
        "new native workload estimator inherited stale render cost");
    workload.ObserveRender(double.NaN, 30);
    workload.ObserveRender(-1, 30);
    Expect(workload.SampleCount == 0, "invalid GPU timings changed the budget");
    workload.ObserveRender(52, 30);
    Expect(workload.SlowWindows == 0,
        "one slow native frame downgraded adaptive quality prematurely");
    workload.ObserveRender(50, 30);
    Expect(workload.SlowWindows > 0 &&
        GpuPreviewWorkloadBudget.EffectiveSlowWindows(0, workload.SlowWindows) > 0,
        "consecutive 50ms compositor frames did not detect 30fps pressure");
    for (var i = 0; i < 30; i++) workload.ObserveRender(8, 30);
    Expect(workload.SlowWindows == 0,
        "sustained healthy render durations did not restore adaptive headroom");
    workload.ObserveBusy();
    workload.ObserveBusy();
    Expect(workload.SlowWindows > 0,
        "native busy responses did not register workload pressure");
    Expect(GpuPreviewWorkloadBudget.EffectiveSlowWindows(3, 1) == 3,
        "native cost predictor could override the worse audio transport pressure");
    workload.Reset();
    Expect(workload.EstimatedRenderMs == 0 && workload.SlowWindows == 0 &&
        workload.SampleCount == 0, "a new source plan retained old workload");
});

Check("native GPU memory hysteresis and timestamp source changes", () =>
{
    var workload = new GpuPreviewWorkloadBudget();
    workload.ObserveMemory(.95);
    workload.ObserveMemory(.95);
    Expect(!workload.MemoryPressured, "transient allocation pressure throttled preview");
    workload.ObserveMemory(.95);
    Expect(workload.MemoryPressured && workload.SlowWindows >= 2,
        "sustained budget pressure failed to reduce workload");
    workload.ObserveMemory(null);
    workload.ObserveMemory(double.NaN);
    for (var i = 0; i < 7; i++) workload.ObserveMemory(.70);
    Expect(workload.MemoryPressured, "memory pressure recovered prematurely");
    workload.ObserveMemory(.70);
    Expect(!workload.MemoryPressured, "healthy DXGI budget did not recover");
    workload.ObserveFrame(90, null, 30);
    workload.ObserveFrame(90, 5, 30);
    Expect(workload.EstimatedRenderMs == 5 && workload.SampleCount == 1,
        "wall estimate polluted first native timestamp");
    workload.ObserveFrame(90, null, 30);
    Expect(workload.EstimatedRenderMs == 5 && workload.SampleCount == 1,
        "unavailable query polluted valid native measurements");
    workload.Reset();
    Expect(!workload.MemoryPressured && workload.SampleCount == 0,
        "plan reset retained stale memory or timestamp state");
});

Check("offline admission protects export and releases canceled waiters", () =>
{
    var admission = new GpuWorkloadAdmission();
    var export = admission.BeginExport();
    using var token = new CancellationTokenSource();
    var deferred = admission.AcquireAsync(GpuWorkloadAdmission.Work.Proxy, token.Token);
    Expect(!deferred.IsCompleted, "proxy started during foreground export");
    token.Cancel();
    try { deferred.GetAwaiter().GetResult(); throw new Exception("canceled job admitted"); }
    catch (OperationCanceledException) { }
    export.Dispose();
    export.Dispose(); // lease must be idempotent
    using var proxy = admission.AcquireAsync(GpuWorkloadAdmission.Work.Proxy,
        CancellationToken.None).GetAwaiter().GetResult();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var cache = admission.AcquireAsync(GpuWorkloadAdmission.Work.Cache, timeout.Token);
    Expect(!cache.IsCompleted, "offline jobs ran concurrently");
    proxy.Dispose();
    using var permit = cache.GetAwaiter().GetResult();
});

Check("proxy preemption retains admission until cleanup and prioritizes explicit work", () =>
{
    var admission = new GpuWorkloadAdmission();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var proxy = admission.AcquireAsync(GpuWorkloadAdmission.Work.Proxy,
        timeout.Token).GetAwaiter().GetResult();
    var explicitJob = admission.AcquireAsync(GpuWorkloadAdmission.Work.ExplicitRender,
        timeout.Token);
    Expect(proxy.Preemption.IsCancellationRequested && admission.ProxyPreemptions == 1,
        "explicit render did not preempt active proxy");
    Expect(!explicitJob.IsCompleted, "explicit render raced proxy cleanup");
    proxy.Dispose();
    using (explicitJob.GetAwaiter().GetResult())
    {
        var retry = admission.AcquireAsync(GpuWorkloadAdmission.Work.Proxy, timeout.Token);
        Expect(!retry.IsCompleted, "preempted proxy bypassed explicit job");
        explicitJob.Result.Dispose();
        using var restarted = retry.GetAwaiter().GetResult();
        Expect(!restarted.Preemption.IsCancellationRequested, "new proxy inherited stale cancellation");
        using var export = admission.BeginExport();
        Expect(restarted.Preemption.IsCancellationRequested, "export did not preempt proxy");
    }
    using var next = admission.AcquireAsync(GpuWorkloadAdmission.Work.Proxy, timeout.Token)
        .GetAwaiter().GetResult();
    admission.ObserveInteractive(false, preempt: false);
    Expect(!next.Preemption.IsCancellationRequested, "single seek killed active proxy");
    admission.ObserveInteractive(false);
    Expect(next.Preemption.IsCancellationRequested, "sustained interactive demand did not preempt");
});

Check("speculative cache yields to proxy and explicit work, then resumes", () =>
{
    var admission = new GpuWorkloadAdmission();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    using var cache = admission.AcquireAsync(GpuWorkloadAdmission.Work.Cache,
        timeout.Token).GetAwaiter().GetResult();
    var proxy = admission.AcquireAsync(GpuWorkloadAdmission.Work.Proxy, timeout.Token);
    Expect(cache.Preemption.IsCancellationRequested && !proxy.IsCompleted,
        "speculative cache retained priority or released before cleanup");
    cache.Dispose();
    using var lease = proxy.GetAwaiter().GetResult();
    var explicitJob = admission.AcquireAsync(GpuWorkloadAdmission.Work.ExplicitRender, timeout.Token);
    Expect(lease.Preemption.IsCancellationRequested && !explicitJob.IsCompleted,
        "explicit render did not displace proxy");
    lease.Dispose();
    using var explicitLease = explicitJob.GetAwaiter().GetResult();
    admission.ObserveInteractive(true);
    Expect(!explicitLease.Preemption.IsCancellationRequested,
        "user delivery unexpectedly preempted");
});

Check("native pressure recovers after unavailable telemetry", () =>
{
    var workload = new GpuPreviewWorkloadBudget();
    for (var i = 0; i < 3; i++) workload.ObserveMemory(.95);
    workload.ResetTiming();
    Expect(workload.MemoryPressured, "shader edit discarded known device pressure");
    for (var i = 0; i < 8; i++) workload.ObserveMemory(null);
    Expect(!workload.MemoryPressured, "unavailable memory data latched pressure forever");
    workload.ObserveFrame(40, 5, 30);
    for (var i = 0; i < 8; i++) workload.ObserveFrame(70, null, 30);
    Expect(workload.EstimatedRenderMs > 60 && workload.SlowWindows > 0,
        "lost timestamps froze the adaptive cost estimate");
});

Check("preview bottleneck classifier distinguishes evidence and unknowns", () =>
{
    var cpu = new HostLoad(95, 10, 1, 0);
    var disk = new HostLoad(20, 95, 30, 0);
    var mixed = new HostLoad(95, 95, 30, 0);
    Expect(PreviewBottleneckPolicy.Classify(60, 33, 40, 0, false, cpu)
        == PreviewBottleneck.GpuExecution, "measured GPU pressure was misclassified");
    Expect(PreviewBottleneckPolicy.Classify(60, 33, 5, 0, false, cpu)
        == PreviewBottleneck.Cpu, "CPU contention missed");
    Expect(PreviewBottleneckPolicy.Classify(60, 33, 5, 30, false, disk)
        == PreviewBottleneck.Storage, "corroborated storage contention missed");
    Expect(PreviewBottleneckPolicy.Classify(60, 33, 5, 30, false, HostLoad.Unknown)
        == PreviewBottleneck.InputWait, "unverified demux wait called disk contention");
    Expect(PreviewBottleneckPolicy.Classify(60, 33, 5, 30, false, mixed)
        == PreviewBottleneck.DecodeOrScheduling, "mixed host pressure falsely attributed");
    Expect(PreviewBottleneckPolicy.Classify(10, 33, 5, 0, true, cpu)
        == PreviewBottleneck.GpuMemory, "memory pressure masked by healthy frame");
    Expect(PreviewBottleneckPolicy.Classify(10, 33, 5, 0, false, disk)
        == PreviewBottleneck.Healthy, "healthy playback falsely throttled");
    Expect(PreviewBottleneckPolicy.Classify(double.NaN, 33, null, null, false, HostLoad.Unknown)
        == PreviewBottleneck.Unknown, "missing evidence fabricated a diagnosis");
});

Check("paired predictive cache trace benchmark stays bounded and reports regressions", () =>
{
    var report = CrypticVideo.Tests.PreviewPredictionBenchmark.Run();
    Expect(report.CacheComparisons.Count == 6 &&
        report.GpuWorkloadCases.Count == 4,
        "paired cache trace benchmark dropped a scenario");
    foreach (var group in report.CacheComparisons.GroupBy(x => x.Scenario))
    {
        var baseline = group.Single(x => x.Scheduler == "PR116 directional");
        var predictive = group.Single(x => x.Scheduler == "PR117 predictive");
        Expect(baseline.Requests == predictive.Requests &&
            baseline.CacheHits + baseline.CacheMisses == baseline.Requests &&
            predictive.CacheHits + predictive.CacheMisses == predictive.Requests &&
            baseline.MaximumPlannedJobs <= 7 &&
            predictive.MaximumPlannedJobs <= 7,
            "predictor changed trace timing or exceeded one-worker cache capacity");
    }
    Expect(report.CacheComparisons.Any(x =>
        x.Scheduler == "PR117 predictive" && x.CompletedTiles > 0),
        "predictive planner completed no simulated FFV1 tiles");
    var improved = report.CacheComparisons
        .GroupBy(x => x.Scenario)
        .Any(group =>
            group.Single(x => x.Scheduler == "PR117 predictive").CacheHits >
            group.Single(x => x.Scheduler == "PR116 directional").CacheHits);
    Expect(improved,
        "predictive cache never improved modeled hit rate on repeat-jump or A/B traces");
    Expect(report.GpuWorkloadCases.All(x =>
        x.ModeledPresentedFrames + x.ModeledDroppedDeadlines ==
            x.AudioDeadlineRequests),
        "GPU cost model lost deadlines without recording a drop");
});

Check("smart preview cache prioritizes current tile and scrub direction", () =>
{
    var forward = PreviewSchedulingPolicy.CachePriority(
        8, 20, new PreviewSchedulingPolicy.CacheHints(
            Direction: 1, Playing: true));
    var reverse = PreviewSchedulingPolicy.CachePriority(
        8, 20, new PreviewSchedulingPolicy.CacheHints(
            Direction: -1, Playing: true));
    Expect(forward[0] == 8 && forward[1] == 9 &&
        forward.Contains(13) && !forward.Contains(6),
        "forward playback did not prioritize ahead of the playhead");
    Expect(reverse[0] == 8 && reverse[1] == 7 &&
        reverse.Contains(3) && !reverse.Contains(10),
        "reverse playback still planned forward-heavy tiles");

    var stationary = PreviewSchedulingPolicy.CachePriority(
        8, 20, new PreviewSchedulingPolicy.CacheHints(
            Direction: -1, Playing: false));
    Expect(stationary.Contains(7) && stationary.Contains(9) &&
        stationary.Distinct().Count() == stationary.Count,
        "stationary edit cache omitted neighbours or duplicated a tile");
    var pressure = PreviewSchedulingPolicy.CachePriority(
        8, 20, new PreviewSchedulingPolicy.CacheHints(
            Direction: 1, Playing: true, HighMemoryPressure: true));
    Expect(pressure.Count == 3 && pressure[0] == 8,
        "memory pressure retained excessive cache generation targets");
    var first = PreviewSchedulingPolicy.CachePriority(
        0, 20, new PreviewSchedulingPolicy.CacheHints());
    var last = PreviewSchedulingPolicy.CachePriority(
        19, 20, new PreviewSchedulingPolicy.CacheHints());
    Expect(first.All(x => x >= 0 && x < 20) &&
        last.All(x => x >= 0 && x < 20),
        "cache schedule planned out-of-sequence segment");
    Expect(!PreviewSchedulingPolicy.PreemptCacheTile(7, 8) &&
        PreviewSchedulingPolicy.PreemptCacheTile(7, 11),
        "cache job preemption thrashes on adjacent playhead movements");
    foreach (var count in new[] { 1, 2, 5, 50 })
        for (var center = 0; center < count; center++)
        {
            var indices = PreviewSchedulingPolicy.CachePriority(center,
                count, new PreviewSchedulingPolicy.CacheHints(-1, true));
            Expect(indices[0] == center &&
                indices.All(i => i >= 0 && i < count) &&
                indices.Distinct().Count() == indices.Count,
                "cache priority contains invalid or duplicate tiles");
        }
});

Check("background cache preemption honours graph hash and short frame steps", () =>
{
    Expect(!PreviewSchedulingPolicy.PreemptChangedCacheJob(
            8, 8, "graph-a", "graph-a") &&
        PreviewSchedulingPolicy.PreemptChangedCacheJob(
            8, 8, "graph-a", "graph-b") &&
        PreviewSchedulingPolicy.PreemptChangedCacheJob(
            8, 8, "graph-a", null) &&
        PreviewSchedulingPolicy.PreemptChangedCacheJob(
            8, 12, "graph-a", "graph-a"),
        "same-tile visual edit or distant seek failed to preempt obsolete FFV1 job");
    Expect(!PreviewSchedulingPolicy.PreemptForForeground(
            activeTile: 8, targetTile: 8, sustainedScrub: false) &&
        !PreviewSchedulingPolicy.PreemptForForeground(
            activeTile: 9, targetTile: 8, sustainedScrub: false) &&
        PreviewSchedulingPolicy.PreemptForForeground(
            activeTile: 8, targetTile: 8, sustainedScrub: true) &&
        PreviewSchedulingPolicy.PreemptForForeground(
            activeTile: 12, targetTile: 8, sustainedScrub: false),
        "nearby one-frame seek destroyed relevant tile or sustained drag failed to cancel it");
});

Check("GPU hang checks retain recovery ownership", () =>
{
    Expect(!PreviewSchedulingPolicy.StalledGpuRender(
            rendering: false, TimeSpan.FromSeconds(12)) &&
        !PreviewSchedulingPolicy.StalledGpuRender(
            rendering: true, TimeSpan.FromSeconds(4.9)) &&
        PreviewSchedulingPolicy.StalledGpuRender(
            rendering: true, TimeSpan.FromSeconds(5.1)) &&
        !PreviewSchedulingPolicy.StalledGpuImport(
            importPending: false, TimeSpan.FromSeconds(4)) &&
        !PreviewSchedulingPolicy.StalledGpuImport(
            importPending: true, TimeSpan.FromSeconds(2.9)) &&
        PreviewSchedulingPolicy.StalledGpuImport(
            importPending: true, TimeSpan.FromSeconds(3.1)),
        "duplicate GPU frame requests could bypass a hung render or texture import");
});

Check("per-interval playback lateness catches persistent slow playback", () =>
{
    var pressure = new PreviewRenderPressure();
    // The FFmpeg player resets maxLatenessMs after each telemetry event;
    // no new-all-time-maximum filter should mask subsequent slow ticks.
    Expect(!pressure.Observe(100, 0, 130) &&
        pressure.Observe(100, 0, 115),
        "two successive slow intervals failed to suspend FFV1 cache");
    Expect(pressure.Observe(100, 0, 120),
        "a third slow interval incorrectly resumed the cache");
    Expect(pressure.Observe(100, 0, 0) &&
        pressure.Observe(100, 0, 0) &&
        !pressure.Observe(100, 0, 0),
        "background cache did not resume after three healthy intervals");
});

Check("preview pressure throttles only after sustained misses and recovers", () =>
{
    var pressure = new PreviewRenderPressure();
    Expect(!pressure.Observe(90, 10, 95),
        "one high-lateness interval incorrectly suspended background rendering");
    Expect(pressure.Observe(80, 20, 120) &&
        pressure.SlowWindows == 2,
        "sustained playback drops failed to throttle FFV1 background work");
    Expect(pressure.Observe(100, 0, 0) &&
        pressure.Observe(100, 0, 0),
        "throttle recovered before stable playback");
    Expect(!pressure.Observe(100, 0, 0),
        "cache was never re-enabled after three healthy intervals");
    pressure.Reset();
    Expect(!pressure.ThrottleCache && pressure.SlowWindows == 0 &&
        !pressure.Observe(0, 0, 120),
        "empty telemetry or new playback generation inherited stale throttling");
});

Check("native GPU scheduler coalesces duplicate audio deadlines and drops stale output", () =>
{
    foreach (var rate in new[] { SequenceFrameRate.Fps24,
                 SequenceFrameRate.Fps29_97, SequenceFrameRate.Fps30,
                 SequenceFrameRate.Fps59_94, SequenceFrameRate.Fps60 })
    {
        var frame = 241;
        var time = SequenceTimecode.SecondsAt(frame, rate);
        Expect(PreviewSchedulingPolicy.GpuFrame(time, rate) == frame,
            "GPU deadline roundtrip drifted for an exact rational timebase");
        Expect(PreviewSchedulingPolicy.DuplicateGpuDeadline(
            frame, frame, samePlan: true) &&
            !PreviewSchedulingPolicy.DuplicateGpuDeadline(
                frame, frame, samePlan: false),
            "native duplicated new plan frames or rendered redundant callbacks");
        Expect(!PreviewSchedulingPolicy.ObsoleteGpuDeadline(frame, frame + 2) &&
            PreviewSchedulingPolicy.ObsoleteGpuDeadline(frame, frame + 3) &&
            !PreviewSchedulingPolicy.ObsoleteGpuDeadline(frame + 1, frame),
            "GPU presentation accepted excessively late or future audio frames");
        Expect(!PreviewSchedulingPolicy.DiscardLateGpuFrame(
                   frame, frame + 4, latestSubmittedFrame: frame - 1) &&
               !PreviewSchedulingPolicy.DiscardLateGpuFrame(
                   frame, frame + 4, latestSubmittedFrame: frame) &&
               PreviewSchedulingPolicy.DiscardLateGpuFrame(
                   frame, frame + 4, latestSubmittedFrame: frame + 1),
            "native GPU discarded the only completed frame under overload");
    }
});

Check("background cache suspension never discards completed render data", () =>
{
    using var cache = new BackgroundPreviewCache(enabled: false);
    cache.SetForegroundDemand(interactiveSeek: true,
        gpuFirstPlayback: false);
    Expect(cache.RenderingSuspended,
        "foreground seek did not suspend low-priority FFV1 rendering");
    cache.SetPlaybackPressure(true);
    cache.SetForegroundDemand(interactiveSeek: false,
        gpuFirstPlayback: false);
    Expect(cache.RenderingSuspended,
        "cache resumed despite sustained missed playback deadlines");
    cache.SetPlaybackPressure(false);
    Expect(!cache.RenderingSuspended,
        "cache stayed paused after seek and playback pressure recovered");
    cache.SetForegroundDemand(interactiveSeek: false,
        gpuFirstPlayback: true);
    Expect(cache.RenderingSuspended,
        "GPU-first playback competed with FFV1 cache background work");
    cache.SetForegroundDemand(interactiveSeek: false,
        gpuFirstPlayback: false);
    Expect(!cache.RenderingSuspended,
        "cache failed to resume after GPU-first playback ended");
});

Check("scrub decoder windows are bounded, rational and direction-aware", () =>
{
    var forward = ScrubDecoderSession.Plan(100, 99, 999, 24, false);
    Expect(forward.FirstFrame == 100 &&
        forward.FrameCount <= ScrubDecoderSession.MaximumFrames,
        "forward scrub did not start at requested frame or exceeded bound");
    var backward = ScrubDecoderSession.Plan(100, 105, 999, 24, false);
    Expect(backward.FirstFrame == 100 &&
        backward.LastFrame >= 100 &&
        ScrubDecoderSession.ReversePrefetchStart(100, 105) == 92,
        "reverse scrub decoded lookbehind before the target or lost background policy");
    var memory = ScrubDecoderSession.Plan(200, 199, 999, 40, true);
    Expect(memory.FrameCount <= 36, "memory pressure did not shrink decoder window");
    var ending = ScrubDecoderSession.Plan(998, 990, 999, 24, false);
    Expect(ending.LastFrame == 999, "decoder window crossed source end");
    var beginning = ScrubDecoderSession.Plan(0, 1, 999, 24, false);
    Expect(beginning.FirstFrame == 0, "reverse window sought negative time");
});

Check("scrub decoder retains latest target and pauses stdout read until retarget", () =>
{
    var scrub = new ScrubDecoderSession(
        new ScrubDecoderSession.Window(100, 65), 100);
    Expect(scrub.TryRetarget(102),
        "a pending forward frame did not reuse the active FFmpeg session");
    Expect(scrub.BeforeReadAsync(0, CancellationToken.None)
        .GetAwaiter().GetResult(), "initial request was blocked");
    Expect(scrub.ShouldRetain(2), "requested frame was not retained");
    Expect(!scrub.ShouldRetain(45),
        "frames far beyond current target were retained");
    var pending = scrub.BeforeReadAsync(25, CancellationToken.None);
    Expect(!pending.IsCompleted,
        "decoder read ran beyond lookahead instead of backpressuring");
    Expect(scrub.TryRetarget(130),
        "forward scrub within live session unexpectedly requested restart");
    Expect(pending.WaitAsync(TimeSpan.FromSeconds(2))
        .GetAwaiter().GetResult(), "decoder did not resume after latest target");
    Expect(scrub.Snapshot().Target == 130 &&
        scrub.ShouldRetain(30) && !scrub.ShouldRetain(5),
        "retarget did not skip obsolete frames");
    Expect(!scrub.TryRetarget(110),
        "decoder incorrectly promised to reread an already consumed frame");
    Expect(scrub.RetargetCached(110) &&
        scrub.Snapshot().Target == 110 &&
        scrub.TryRetarget(145),
        "cached reverse scrub destroyed a still-usable forward decoder");
    Expect(!scrub.TryRetarget(160),
        "distant mouse jump was decoded sequentially instead of seeking");
    Expect(!scrub.TryRetarget(170),
        "decoder reused a process beyond its bounded output window");
    scrub.Complete();
    Expect(!scrub.TryRetarget(131) &&
        !scrub.BeforeReadAsync(31, CancellationToken.None)
            .GetAwaiter().GetResult(),
        "completed session kept a read waiter alive");
});

Check("idle scrub decoder exits, and native stale epochs never flash old stills", () =>
{
    var session = new ScrubDecoderSession(
        new ScrubDecoderSession.Window(0, 30), 0);
    var at = session.BeforeReadAsync(20, CancellationToken.None);
    Expect(!at.IsCompleted, "idle decode did not stop at lookahead boundary");
    Expect(!at.WaitAsync(TimeSpan.FromSeconds(3))
        .GetAwaiter().GetResult(),
        "unrequested FFmpeg decoder failed to release its output pipe");
    Expect(session.Snapshot().Finished &&
        !session.TryRetarget(21),
        "expired decoder was reused after its lifetime ended");
    Expect(ScrubDecoderSession.IsSupersededNativeFrame(2, 3) &&
        !ScrubDecoderSession.IsSupersededNativeFrame(4, 4),
        "native frame discard ignored a later seek or rejected a current frame");
});

Check("refiner receives immediate event when first low-res target appears", () =>
{
    var session = new ScrubDecoderSession(
        new ScrubDecoderSession.Window(200, 32), 200);
    session.RequestRefinerYield(200);
    Expect(!session.Snapshot().Finished,
        "refiner prematurely stopped decoder before first low-res presentation");
    session.MarkPresented(199);
    Expect(!session.Snapshot().Finished,
        "refiner released decoder on the wrong frame");
    session.MarkPresented(200);
    Expect(session.Snapshot().Finished,
        "refiner did not release decoder immediately after exact first still");
    var earlier = new ScrubDecoderSession(
        new ScrubDecoderSession.Window(200, 32), 200);
    earlier.MarkPresented(200);
    earlier.RequestRefinerYield(200);
    Expect(earlier.Snapshot().Finished,
        "refiner missed presentation that happened just before registration");
    Expect(ScrubDecoderSession.ReversePrefetchStart(200, 199) == 200 &&
        ScrubDecoderSession.ReversePrefetchStart(0, 1) == 0,
        "background lookbehind incorrectly runs for forward/frame-zero seeks");
});

Check("manual pre-render range aligns tiles, clamps handles and rejects unbounded jobs", () =>
{
    var rate = new SequenceFrameRate(30000, 1001);
    var range = ManualPrerenderRange.Create(1, 8, 20, rate, 60, 1920);
    if (range.FirstFrame != 0 || range.EndFrame != 300 ||
        range.FirstTile != 0 || range.LastTile != 1 ||
        range.Width != 1920 || range.Height != 1080 ||
        !range.ContainsTile(1, rate) || range.ContainsTile(2, rate))
        throw new Exception("Manual pre-render range or handles are incorrect.");
    var rejected = false;
    try { ManualPrerenderRange.Create(0, 500, 500, rate, 0, 3840); }
    catch (ArgumentException) { rejected = true; }
    if (!rejected) throw new Exception("Unbounded pre-render range was accepted.");
    using var cache = new BackgroundPreviewCache(enabled: false);
    cache.SetManualRange(range);
    if (cache.ManualStatus.Total != 2) throw new Exception("Manual range lost.");
    cache.InvalidateManualPlan();
    if (cache.ManualRange != range) throw new Exception("Edit lost manual request.");
    cache.ResetProject();
    if (cache.ManualRange is not null) throw new Exception("Request leaked across projects.");
});

Check("canceled or superseded manual plans cannot resize a newer request", () =>
{
    using var cache = new BackgroundPreviewCache(enabled: true,
        folder: Path.Combine(Path.GetTempPath(), "cv-pr119-" + Guid.NewGuid()));
    var range = ManualPrerenderRange.Create(0, 6, 10, SequenceFrameRate.Fps30, 0, 1920);
    var generation = cache.ManualGeneration;
    cache.SetManualRange(range);
    var obsolete = new RenderSequence(Array.Empty<RenderClip>(), 1,
        SequenceSettings.Default with { FrameRate = SequenceFrameRate.Fps24 });
    cache.Schedule(obsolete, 0, requestGeneration: generation);
    if (cache.ManualRange != range) throw new Exception("Obsolete plan modified the request.");
    using var canceled = new CancellationTokenSource();
    canceled.Cancel();
    try { cache.Schedule(obsolete, 0, canceled.Token); }
    catch (OperationCanceledException) { }
    if (cache.ManualRange != range) throw new Exception("Canceled plan modified the request.");
    cache.ReportManualPlanningFailure(cache.ManualGeneration, "offline media");
    if (cache.ManualStatus.Failed != cache.ManualStatus.Total ||
        cache.ManualFailure != "offline media")
        throw new Exception("Capture failure was not surfaced.");
});

Check("software preview retains exact animated effect endpoints and clock across slices", () =>
{
    var effect = new StackEffect("animated-blur", StackEffectKind.Blur, 2,
        AmountKeys: new[] { new StackAmountKeyframe(0, 0, KeyframeEasing.EaseInOut),
            new StackAmountKeyframe(8, 8) });
    var clip = new RenderClip("blur", "fixture.mp4", 0, 0, 8, 0,
        new ClipEffects(EffectStack: new[] { effect }), false, false, "",
        Array.Empty<ClipKeyframe>(), VideoTransitionKind.None, 0, 0,
        AudioTransitionKind.None, 0, 0);
    var sequence = new RenderSequence(new[] { clip }, 8, SequenceSettings.Default);
    var tile = TimelinePreviewGraph.Slice(sequence, 2, 4);
    var still = TimelinePreviewGraph.Slice(sequence, 3, 1d / sequence.FramesPerSecond);
    var twice = TimelinePreviewGraph.Slice(tile, 1, 1d / sequence.FramesPerSecond);
    Expect(tile.Clips[0].SoftwareEffectStack!.Single() == effect &&
        still.Clips[0].SoftwareEffectStack!.Single() == effect &&
        twice.Clips[0].SoftwareEffectStack!.Single() == effect,
        "render-window crop changed the nonlinear effect endpoints");
    Near(twice.Clips[0].SoftwareEffectTimeOffset, 3, "cumulative software effect clock");
    var a = StackEffectFilterBuilder.Video(still.Clips[0].SoftwareEffectStack,
        timeOffset: still.Clips[0].SoftwareEffectTimeOffset);
    var b = StackEffectFilterBuilder.Video(twice.Clips[0].SoftwareEffectStack,
        timeOffset: twice.Clips[0].SoftwareEffectTimeOffset);
    Expect(a == b && a.Contains("gblur=sigma=8") && a.Contains("T+3"),
        "one-frame and repeatedly sliced graph lost endpoint/clock parity");
    Expect(!FfmpegTimelinePreviewPlayer.InspectionTileSafe(tile),
        "animated graph incorrectly qualified for high-resolution cached inspection");
});

Check("manual planning defers under pressure and bounds each normal batch", () =>
{
    Expect(BackgroundPreviewCache.ManualPlanningBudget(true) == 0 &&
        BackgroundPreviewCache.ManualPlanningBudget(false) == 4,
        "explicit range bypassed memory-pressure budget");
});

Check("incremental manual planning retains completed descriptors without exceeding a batch", () =>
{
    var folder = Path.Combine(Path.GetTempPath(), "cv-manual-plan-" + Guid.NewGuid().ToString("N"));
    try
    {
        using var cache = new BackgroundPreviewCache(enabled: true, folder: folder);
        cache.SetForegroundDemand(true, false);
        var settings = SequenceSettings.Default with { FrameRate = SequenceFrameRate.Fps30 };
        var scene = new RenderSequence(Array.Empty<RenderClip>(), 60, settings);
        cache.SetManualRange(ManualPrerenderRange.Create(0, 60, 60, scene.FrameRate, 0, 960));
        cache.Schedule(scene, 0, hints: new PreviewSchedulingPolicy.CacheHints(HighMemoryPressure: true));
        Expect(cache.ManualPlannedTileCount == 0 && cache.ManualNeedsPlanning,
            "pressure did not defer manual planning");
        cache.Schedule(scene, 0);
        Expect(cache.ManualPlannedTileCount == 4, "first explicit batch was not bounded");
        cache.Schedule(scene, 0);
        Expect(cache.ManualPlannedTileCount == 8, "second batch lost prior descriptors");
        cache.Schedule(scene, 0);
        Expect(cache.ManualPlannedTileCount == 10 && !cache.ManualNeedsPlanning,
            "incremental planner did not complete the requested range");
    }
    finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
});

Check("independent pre-render regions preserve other requests and reject tile overlaps", () =>
{
    var rate = SequenceFrameRate.Fps30;
    var a = ManualPrerenderRange.Create(0, 5, 30, rate, 0, 960);
    var b = ManualPrerenderRange.Create(12, 17, 30, rate, 0, 1920);
    var overlap = ManualPrerenderRange.Create(4, 8, 30, rate, 0, 3840);
    var normalized = ManualPrerenderRange.Normalize(new[] { a, b, overlap }, 30, rate);
    Expect(normalized.SequenceEqual(new[] { a, b }), "overlapping regions survived validation");
    using var cache = new BackgroundPreviewCache(enabled: false);
    cache.SetManualRanges(normalized);
    Expect(cache.ManualRegionStatuses.Count == 2 && cache.ManualStatus.Total == 2,
        "independent regions lost their individual progress");
    cache.SetManualRanges(new[] { b });
    Expect(cache.ManualRanges.SequenceEqual(new[] { b }) && cache.ManualStatus.Total == 1,
        "restoring one region also removed another");
    cache.ResetProject();
    Expect(cache.ManualRanges.Count == 0, "region ownership leaked into another project");
});

Check("pre-render region definitions round trip through project persistence", () =>
{
    var project = new EditorProject();
    var sequence = project.ActiveSequence;
    var media = new MediaAsset { FilePath = Path.Combine(Path.GetTempPath(), "prerender-source.mp4"),
        DurationSeconds = 30, HasVideo = true };
    project.Media.Add(media);
    sequence.Clips.Add(new TimelineClip { Name = "source", MediaId = media.Id,
        Start = 0, Duration = 30, TrackIndex = 2 });
    var rate = sequence.Settings.FrameRate;
    sequence.PrerenderRegions.Add(ManualPrerenderRange.Create(0, 3, 30, rate, 0, 960));
    sequence.PrerenderRegions.Add(ManualPrerenderRange.Create(12, 15, 30, rate, 0, 1920));
    var path = Path.Combine(Path.GetTempPath(), "cv-prerender-" + Guid.NewGuid().ToString("N") + ".crypticvideo");
    try
    {
        var doc = ProjectFileService.Capture(project, path, false, 300, 300);
        ProjectFileService.SaveAsync(doc, path).GetAwaiter().GetResult();
        var restored = ProjectFileService.ToModel(
            ProjectFileService.ReadAsync(path).GetAwaiter().GetResult(), path);
        Expect(restored.ActiveSequence.PrerenderRegions.SequenceEqual(sequence.PrerenderRegions),
            "saved pre-render regions were lost or changed");
    }
    finally { if (File.Exists(path)) File.Delete(path); }
});

Check("strong manual source identity detects metadata-identical replacement", () =>
{
    var file = Path.Combine(Path.GetTempPath(), "cv-content-" + Guid.NewGuid().ToString("N"));
    try
    {
        File.WriteAllBytes(file, new byte[] { 1, 2, 3, 4 });
        var stamp = File.GetLastWriteTimeUtc(file);
        var first = RenderingFidelitySourceIdentity.FingerprintPathsAsync(
            new[] { file }, true, CancellationToken.None).GetAwaiter().GetResult();
        File.WriteAllBytes(file, new byte[] { 4, 3, 2, 1 });
        File.SetLastWriteTimeUtc(file, stamp);
        var second = RenderingFidelitySourceIdentity.FingerprintPathsAsync(
            new[] { file }, true, CancellationToken.None).GetAwaiter().GetResult();
        Expect(first != second, "strong identity accepted different bytes with identical metadata");
    }
    finally { File.Delete(file); }
});

Check("FFV1 cache boundary math preserves absolute frame identity", () =>
{
    foreach (var rate in new[] { SequenceFrameRate.Fps24,
                 SequenceFrameRate.Fps29_97, SequenceFrameRate.Fps30,
                 SequenceFrameRate.Fps59_94, SequenceFrameRate.Fps60 })
    {
        const long start = 171;
        var roundTrip = SequenceTimecode.FrameAt(
            SequenceTimecode.SecondsAt(start, rate), rate);
        Expect(roundTrip == start, "fractional frame rate drift at FFV1 boundary");
        var chunks = new List<(long Start, int Count)>();
        var current = start;
        var remaining = 42;
        while (remaining > 0)
        {
            var tileEnd = ((current / BackgroundPreviewCache.SegmentFrames) + 1) *
                BackgroundPreviewCache.SegmentFrames;
            var count = (int)Math.Min(remaining, tileEnd - current);
            chunks.Add((current, count));
            current += count;
            remaining -= count;
        }
        Expect(chunks.Count == 2 && chunks[0] == (171, 9) &&
            chunks[1] == (180, 33) && current == 213,
            "segment streaming skips/duplicates a cached scrub frame");
    }
});

Check("fidelity reference uses original export inputs and sparse timestamps", () =>
{
    var rate = SequenceFrameRate.Fps59_94;
    var clip = new RenderClip("source", "original.mp4", 0, 0, 2, .25,
        new ClipEffects(), false, false, "", Array.Empty<ClipKeyframe>(),
        VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0,
        PreviewVideoPath: "proxy.mp4");
    var sequence = new RenderSequence(new[] { clip }, 2,
        SequenceSettings.Default with { FrameRate = rate });
    var arguments = RenderingFidelityService.FullReferenceProcessInfo(sequence,
        "filter.txt", 3, "ffmpeg").ArgumentList.ToArray();
    Expect(arguments.Contains("original.mp4") && !arguments.Contains("proxy.mp4"),
        "export reference opened preview proxy instead of source");
    int fpsMode = Array.IndexOf(arguments, "-fps_mode");
    Expect(fpsMode >= 0 && arguments[fpsMode + 1] == "passthrough",
        "sparse frame samples could be duplicated by CFR output");
    var graph = RenderingFidelityService.BuildFullReferenceGraph(sequence,
        new long[] { 0, 7, 99 }, false);
    Expect(graph.Contains("select='eq(n\\,0)+eq(n\\,7)+eq(n\\,99)',format=bgra[vout]",
        StringComparison.Ordinal), "reference rewrote or lost sparse frame identities");
    bool rejected = false;
    try
    {
        RenderingFidelityService.BuildFullReferenceGraph(sequence,
            new[] { SequenceTimecode.LastExclusive(sequence.DurationSeconds, rate) }, false);
    }
    catch (ArgumentException) { rejected = true; }
    Expect(rejected, "exclusive frame bound accepted as a playable sample");
});

Check("mixed-rate source uses the original frame sampling phase", () =>
{
    var rate = SequenceFrameRate.Fps59_94;
    var asset = new MediaAsset { HasVideo = true, FramesPerSecond = 24 };
    Expect(TimelineRenderService.RequiresStableSourceClock(asset, rate, false, false, false, false),
        "24 fps input lost source phase on a 59.94 fps timeline");
    Expect(!TimelineRenderService.RequiresStableSourceClock(asset, SequenceFrameRate.Fps24,
        false, false, false, false), "same-rate source unnecessarily expands input window");
    Expect(!TimelineRenderService.RequiresStableSourceClock(asset, rate, false, false, false, true),
        "speed-remapped source must retain its own clock");
    var vfr = new MediaAsset { HasVideo = true, FramesPerSecond = 24, NominalFramesPerSecond = 30 };
    Expect(TimelineRenderService.RequiresStableSourceClock(vfr, SequenceFrameRate.Fps24,
        false, false, false, false), "nominal/average rate disagreement was ignored");
    var unknown = new MediaAsset { HasVideo = true, FramesPerSecond = 0 };
    Expect(TimelineRenderService.RequiresStableSourceClock(unknown, rate, false, false, false, false),
        "unknown cadence must use the stable clock");
    var clip = new RenderClip("source", "original.mp4", 0, 0, 2, 0,
        new ClipEffects(), false, false, "", Array.Empty<ClipKeyframe>(),
        VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0,
        StableVideoClock: true);
    var sequence = new RenderSequence(new[] { clip }, 2,
        SequenceSettings.Default with { FrameRate = rate });
    var position = SequenceTimecode.SecondsAt(1, rate);
    var slice = TimelinePreviewGraph.Slice(sequence, position, 1 / rate.Value).Clips.Single();
    var input = TimeRemapFilterBuilder.InputSpan(slice, rate.Value);
    Expect(input.Seek == 0 && input.Length > position &&
        TimeRemapFilterBuilder.Video(slice, rate).Contains("settb=1001/60000,fps=60000/1001:start_time=",
            StringComparison.Ordinal), "one-frame preview reset the original source phase");
    var child = sequence with { Settings = SequenceSettings.Default with { FrameRate = SequenceFrameRate.Fps23_976 } };
    Expect(TimelineRenderService.RequiresStableSourceClock(null, rate, false, false, false, false, child),
        "mixed-rate nested source was ignored");
    var proxy = TemporalVideoHistory.PrepareClock(sequence with
    {
        Clips = new[] { clip with { StableVideoClock = false, PreviewVideoPath = "proxy.mp4" } }
    });
    Expect(proxy.Clips.Single().StableVideoClock, "fixed-30fps proxy clock was ignored");
    bool nativeRejected = false;
    try { GpuCompositePlan.Build(sequence, new[] { asset }); }
    catch (NotSupportedException ex) { nativeRejected = ex.Message.Contains("clock",StringComparison.OrdinalIgnoreCase); }
    Expect(nativeRejected, "native compositor bypassed the required source clock");
});

Check("fidelity fixture gate rejects matching blank output", () =>
{
    var frame = new byte[RenderingFidelityService.FrameBytes];
    Expect(!CrypticVideo.Tests.RenderingFidelityV2.HasFixtureContent(frame),
        "black fixture accepted");
    frame[0] = frame[1] = frame[2] = 255;
    Expect(CrypticVideo.Tests.RenderingFidelityV2.HasFixtureContent(frame),
        "nonuniform fixture rejected");
});

Check("sampled source cadence detects VFR even when metadata rates agree", () =>
{
    var uniform = Enumerable.Range(0, 30).Select(i => Math.Round(i * 1001d / 30) / 1000).ToArray();
    Expect(FfmpegMediaService.VariableCadence(uniform, Array.Empty<double>(), 30000d/1001, .001) == false,
        "container timebase quantisation was mistaken for VFR");
    var variable = uniform.ToArray();
    for (int i = 15; i < variable.Length; i++) variable[i] += .017;
    Expect(FfmpegMediaService.VariableCadence(variable, Array.Empty<double>(), 30000d/1001, .001) == true,
        "timestamp discontinuity was not detected");
    var source = new MediaAsset { HasVideo = true, FramesPerSecond = 30, NominalFramesPerSecond = 30,
        VariableFrameCadence = true };
    Expect(TimelineRenderService.RequiresStableSourceClock(source, SequenceFrameRate.Fps30,
        false,false,false,false), "VFR with matching metadata was admitted to ordinary clock");
});

Check("fidelity local tile metrics reject hidden regional damage", () =>
    CrypticVideo.Tests.FidelityRegionMetrics.CheckRegionContract());

Check("fidelity 2.0 HDR code-value metric retains full precision", () =>
    CrypticVideo.Tests.RenderingFidelityV2.CheckHdrMetricContract());

Check("parity measurements detect pixel errors and produce finite JSON", () =>
{
    const int pixels = 16;
    var reference = new byte[pixels * 4];
    for (var i = 0; i < pixels; i++)
    {
        reference[i * 4] = 32;
        reference[i * 4 + 1] = 96;
        reference[i * 4 + 2] = 192;
        reference[i * 4 + 3] = 255;
    }
    var exact = RenderingFidelityService.Compare(reference,
        reference, RenderingFidelityService.Limits.Native);
    Expect(exact.Passed && exact.MeanAbsoluteError == 0 &&
        exact.PsnrDb == 100 && exact.SeverePixelPercent == 0,
        "identical frames must have zero RGB error and JSON-safe PSNR");
    var damaged = (byte[])reference.Clone();
    damaged[0] = 100; // One severely mismatched blue pixel.
    var measured = RenderingFidelityService.Compare(reference,
        damaged, RenderingFidelityService.Limits.Native);
    Expect(!measured.Passed && measured.MaximumChannelError == 68 &&
        measured.SeverePixelPercent == 6.25,
        "significant local mismatch was not detected");
    Near(measured.BlueBias, 68 / 16d, "signed blue-channel bias");
    Expect(measured.RedBias == 0 && measured.GreenBias == 0,
        "unmodified channels were assigned a colour cast");

    var threw = false;
    try
    {
        RenderingFidelityService.Compare(new byte[4], new byte[8],
            RenderingFidelityService.Limits.Software);
    }
    catch (ArgumentException) { threw = true; }
    Expect(threw, "mismatched pixel buffer sizes were compared silently");
});

Check("parity sample selection uses exact rational frames and fade times", () =>
{
    var rate = SequenceFrameRate.Fps29_97;
    var clip = new RenderClip("fade", "fixture.mp4", 0, 0, 4, 0,
        new ClipEffects(), false, false, "", Array.Empty<ClipKeyframe>(),
        VideoTransitionKind.Dissolve, 1, 0.8,
        AudioTransitionKind.None, 0, 0);
    var sequence = new RenderSequence(new[] { clip }, 4,
        SequenceSettings.Default with { FrameRate = rate });
    var samples = RenderingFidelityService.SelectFrames(sequence, 0, 8);
    Expect(samples.Count <= RenderingFidelityService.MaximumSamples &&
        samples.Count == samples.Distinct().Count(),
        "parity sample list was unbounded or duplicated frames");
    Expect(samples.Contains(SequenceTimecode.FrameAt(.5, rate)),
        "fade-in midpoint was not sampled");
    Expect(samples.All(x => x >= 0 && x < 4 * rate.Value),
        "parity sample escaped source duration");
    var end = RenderingFidelityService.SelectFrames(sequence, 3.98, 8);
    Expect(end.Count == 1, "tail-end parity sample should clamp to last frame");
});

Check("parity adjudication keeps native, software and device errors independent", () =>
{
    RenderingFidelityService.Difference Metric(bool passed) =>
        new(0, 0, 100, 0, 0, 0, 0, 0, 0, passed);

    RenderingFidelityService.Report Result(bool attempted, bool compared,
        bool softwarePassed, bool nativePassed, bool nativePixelsPresent) =>
        new("Test", "full-graph", "content-hash", "BGRA",
            compared ? "Compared" : "Unavailable", null, softwarePassed,
            attempted, compared, nativePassed, 1,
            new[]
            {
                new RenderingFidelityService.FrameResult(0, 0,
                    Metric(softwarePassed),
                    nativePixelsPresent ? Metric(nativePassed) : null,
                    nativePixelsPresent ? Metric(nativePassed) : null)
            }, null);

    Expect(!RenderingFidelityService.MustFallback(Result(false, false,
        true, false, false)),
        "unsupported device incorrectly triggered a visual mismatch");
    Expect(!RenderingFidelityService.MustFallback(Result(true, false,
        true, false, false)),
        "incomplete native capture incorrectly blacklisted the GPU");
    Expect(!RenderingFidelityService.MustFallback(Result(true, true,
        false, true, true)),
        "software regression incorrectly disabled a correct native backend");
    Expect(RenderingFidelityService.MustFallback(Result(true, true,
        true, false, true)),
        "measured native-vs-export mismatch did not reject GPU FX");
    Expect(RenderingFidelityService.MustFallback(Result(true, true,
        false, false, true)),
        "simultaneous software/native mismatch was not preserved");

    Expect(RenderingFidelityService.DecideStatus(false, true, false,
        true, true, null) == "MultipleMismatches",
        "status hides concurrent render regressions");
    Expect(RenderingFidelityService.DecideStatus(false, true, true,
        false, true, null) == "SoftwareMismatch",
        "software-only failure was incorrectly blamed on native GPU");
    Expect(RenderingFidelityService.DecideStatus(true, false, false,
        false, false, "old DLL") == "NativeUnavailable",
        "device setup error was classified as a rendered pixel mismatch");
    Expect(RenderingFidelityService.DecideStatus(true, false, false,
        false, true, "readback failed") == "NativeCaptureFailed",
        "GPU readback failure was incorrectly reported as a pixel mismatch");
    var report = Result(true, true, true, true, true);
    Expect(RenderingFidelityService.ToJson(report).Contains(
        nameof(RenderingFidelityService.Report.NativePassed),
        StringComparison.Ordinal),
        "report JSON dropped native pixel verdict");
    Expect(RenderingFidelityService.ToJson(report).Contains(
        nameof(RenderingFidelityService.Report.FidelityScope),
        StringComparison.Ordinal),
        "report JSON omits tested fidelity scope");
});

Check("full export reference never slices and reports YUV420p separately", () =>
{
    var rate = SequenceFrameRate.Fps29_97;
    var clip = new RenderClip("late-transition", "fixture.mp4",
        0, 3, 4, 0, new ClipEffects(), false, false, "",
        Array.Empty<ClipKeyframe>(), VideoTransitionKind.Dissolve,
        1, .8, AudioTransitionKind.None, 0, 0);
    var sequence = new RenderSequence(new[] { clip }, 8,
        SequenceSettings.Default with { FrameRate = rate });
    var frames = new[]
    {
        SequenceTimecode.FrameAt(4.0, rate),
        SequenceTimecode.FrameAt(4.5, rate)
    };
    var baseGraph = TimelineRenderService.BuildFilterGraph(sequence,
        new ExportSettings("parity-reference.mp4", "libx264", 960, 540,
            1000, OutputColour: VideoColourSpace.Rec709,
            SdrPreview: true), includeAudio: false);
    var reference = RenderingFidelityService.BuildFullReferenceGraph(
        sequence, frames, deliveryFormat: false);
    var delivery = RenderingFidelityService.BuildFullReferenceGraph(
        sequence, frames, deliveryFormat: true);
    Expect(baseGraph.Contains("PTS+", StringComparison.Ordinal) &&
        reference.Contains("PTS+", StringComparison.Ordinal),
        "export reference no longer includes original timeline placement");
    Expect(reference.Contains("eq(n\\," + frames[0] + ")",
        StringComparison.Ordinal) &&
        reference.Contains("eq(n\\," + frames[1] + ")",
        StringComparison.Ordinal),
        "full-graph selection did not use absolute timeline frames");
    Expect(reference.Contains("format=bgra[cv_fidelity_full]",
        StringComparison.Ordinal),
        "effect parity has an unwanted final YUV420p conversion");
    Expect(delivery.Contains("format=yuv420p[cv_fidelity_full]",
        StringComparison.Ordinal),
        "delivery colour conversion was silently dropped");
    Expect(reference.EndsWith("format=bgra[vout]",
        StringComparison.Ordinal) &&
        delivery.EndsWith("format=bgra[vout]", StringComparison.Ordinal),
        "raw FFmpeg reference outputs are not BGRA8");
    var slice = TimelinePreviewGraph.Slice(sequence, 4, 1d / rate.Value);
    var sliced = TimelineRenderService.BuildFilterGraph(slice,
        new ExportSettings("parity-reference.mp4", "libx264", 960, 540,
            1000, OutputColour: VideoColourSpace.Rec709,
            SdrPreview: true), includeAudio: false);
    Expect(baseGraph != sliced && reference != sliced,
        "full production export was accidentally rebased as a preview slice");
});

Check("content fingerprints catch same-size same-timestamp media replacements", () =>
{
    var source = Path.Combine(Path.GetTempPath(),
        "cv-parity-identity-" + Guid.NewGuid().ToString("N") + ".mp4");
    File.WriteAllBytes(source, new byte[] { 1, 2, 3, 4, 5, 6 });
    try
    {
        var clip = new RenderClip("fixture", source, 0, 0, 1, 0,
            new ClipEffects(), false, false, "",
            Array.Empty<ClipKeyframe>(), VideoTransitionKind.None,
            0, 0, AudioTransitionKind.None, 0, 0);
        var seq = new RenderSequence(new[] { clip }, 1,
            SequenceSettings.Default);
        var original = RenderingFidelitySourceIdentity.FingerprintAsync(
            seq, forceContentRead: false, CancellationToken.None)
            .GetAwaiter().GetResult();
        var timestamp = File.GetLastWriteTimeUtc(source);
        File.WriteAllBytes(source, new byte[] { 6, 5, 4, 3, 2, 1 });
        File.SetLastWriteTimeUtc(source, timestamp);
        var changed = RenderingFidelitySourceIdentity.FingerprintAsync(
            seq, forceContentRead: true, CancellationToken.None)
            .GetAwaiter().GetResult();
        Expect(original != changed,
            "content hash ignored replacement with identical size and modification time");
        Expect(!RenderingFidelitySourceIdentity.InputsUnchangedAsync(
            seq, original, CancellationToken.None).GetAwaiter().GetResult(),
            "source audit accepted externally rewritten media");
    }
    finally { File.Delete(source); }
});

Check("native export frame-index evaluation snaps fractional roundoff at edit boundaries", () =>
{
    var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".mp4");
    File.WriteAllBytes(file, new byte[] { 1, 2, 3, 4 });
    try
    {
        var rate = SequenceFrameRate.Fps59_94;
        var clip = new RenderClip("source", file, 0,
            SequenceTimecode.SecondsAt(10, rate) + 1e-9,
            SequenceTimecode.SecondsAt(5, rate) + 1e-9,
            SequenceTimecode.SecondsAt(30, rate) + 1e-9,
            new ClipEffects(), false, false, "", Array.Empty<ClipKeyframe>(),
            VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0);
        var sequence = new RenderSequence(new[] { clip },
            SequenceTimecode.SecondsAt(30, rate),
            SequenceSettings.Default with { FrameRate = rate });
        var plan = GpuCompositePlan.Build(sequence, new[] { new MediaAsset {
            FilePath = file, Width = 1920, Height = 1080, HasVideo = true,
            DurationSeconds = 5, FramesPerSecond = rate.Value
        } });
        Expect(plan.EvaluateExport(9, rate).Times[0] < 0, "early activation");
        Near(plan.EvaluateExport(10, rate).Times[0],
            SequenceTimecode.SecondsAt(30, rate), "first source frame");
        Near(plan.EvaluateExport(14, rate).Times[0],
            SequenceTimecode.SecondsAt(34, rate), "last source frame");
        Expect(plan.EvaluateExport(15, rate).Times[0] < 0, "end boundary leaked a frame");

        if (OperatingSystem.IsWindows())
        {
            using (new NativeGpuExportService.SourceReadLease(sequence, CancellationToken.None))
            {
                try
                {
                    using var writer = File.Open(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                    throw new InvalidOperationException("Source mutation was allowed during export.");
                }
                catch (IOException) { }
            }
            using var released = File.Open(file, FileMode.Open, FileAccess.Write);
        }
    }
    finally { File.Delete(file); }
});

Check("GPU live plan changes transform/keyframe uniforms without replacing image source", () =>
{
    // Build-only: this test does not decode the file, open a graphics
    // device, or require a Windows GPU. The PNG filename and stage identity
    // are all the typed planner needs.
    var file = Path.Combine(Path.GetTempPath(), "cv-live-" +
        Guid.NewGuid().ToString("N") + ".png");
    File.WriteAllBytes(file, new byte[] { 137, 80, 78, 71 });
    try
    {
        RenderClip Clip(ClipEffects effects,
            IReadOnlyList<ClipKeyframe>? keys = null) =>
            new("Still", file, 0, 0, 5, 0, effects,
                false, false, "", keys ?? Array.Empty<ClipKeyframe>(),
                VideoTransitionKind.None, 0, 0,
                AudioTransitionKind.None, 0, 0,
                IsStillImage: true);

        GpuCompositePlan Plan(RenderClip clip) =>
            GpuCompositePlan.Build(new RenderSequence(new[] { clip }, 5,
                SequenceSettings.Default, Tracks: TimelineTrack.Defaults()),
                Array.Empty<MediaAsset>());

        var initial = Plan(Clip(new ClipEffects()));
        var changed = Plan(Clip(new ClipEffects(RotationDegrees: 180,
            Zoom: 1.5, PositionX: 40, Opacity: .6),
            new[] { new ClipKeyframe(ClipKeyframeProperty.Rotation, 2, 90) }));
        Expect(GpuLivePlanCompatibility.CanSwap(initial, changed),
            "shader transforms and animation keys triggered decoder rebuild");
        var before = initial.Evaluate(2).Layers[0].Transform;
        var after = changed.Evaluate(2).Layers[0].Transform;
        Expect(before != after, "live plan retained old shader uniforms");
        Expect(!GpuLivePlanCompatibility.CanSwap(initial, Plan(
            Clip(new ClipEffects()) with { SourceIn = 1 })),
            "media source trim incorrectly accepted as uniforms-only");
    }
    finally { File.Delete(file); }
});

Check("GPU live update preserves topology and changes shader parameters", () =>
{
    // A source-free adjustment makes the plan testable without opening
    // FFmpeg, a video file, a D3D device or a Windows display.
    RenderClip Adjustment(ClipEffects fx) =>
        new("Adjustment", "", 0, 0, 5, 0,
            fx, false, false, "", Array.Empty<ClipKeyframe>(),
            VideoTransitionKind.None, 0, 0,
            AudioTransitionKind.None, 0, 0,
            IsAdjustmentLayer: true);

    GpuCompositePlan Make(RenderClip clip) =>
        GpuCompositePlan.Build(new RenderSequence(new[] { clip },
            Math.Max(5, clip.Start + clip.Duration),
            SequenceSettings.Default, Tracks: TimelineTrack.Defaults()),
            Array.Empty<MediaAsset>());

    var baseClip = Adjustment(new ClipEffects());
    var initial = Make(baseClip);
    var opacity = Make(baseClip with
    {
        Effects = new ClipEffects(Opacity: .45,
            EffectPreset: ClipEffectPreset.Grayscale)
    });
    Expect(GpuLivePlanCompatibility.CanSwap(initial, opacity),
        "opacity and GPU grayscale should not recreate source decoders");
    var animated = Make(baseClip with
    {
        Keyframes = new[]
        {
            new ClipKeyframe(ClipKeyframeProperty.AdjustmentStrength, 1, .5)
        }
    });
    Expect(GpuLivePlanCompatibility.CanSwap(opacity, animated),
        "keyframe edits must be shader parameter-only");
    Expect(!GpuLivePlanCompatibility.CanSwap(initial,
        Make(baseClip with { Duration = 4 })),
        "trimming a clip was incorrectly accepted as a shader-only edit");
    Expect(!GpuLivePlanCompatibility.CanSwap(initial,
        Make(baseClip with { Start = 1 })),
        "moving a clip was incorrectly accepted as a shader-only edit");
    Expect(!GpuLivePlanCompatibility.CanSwap(initial,
        Make(baseClip with { VideoFadeIn = .3 })),
        "transition/fade topology was accepted without a full rebuild");
    Expect(!GpuLivePlanCompatibility.CanSwap(initial,
        Make(baseClip with { TrackIndex = 1 })),
        "moving a clip to another track was accepted");
    var identified = baseClip with { ClipId = "stable-adjustment" };
    var stable = Make(identified);
    var moved = Make(identified with { Start = 1, Duration = 4 });
    Expect(GpuLivePlanCompatibility.CanSwap(stable, moved),
        "same-slot timing edit unnecessarily recreated the GPU plan");
    Expect(moved.Evaluate(.5).Times[0] < 0 && moved.Evaluate(2).Times[0] == 0,
        "updated timing not applied");
    Expect(!GpuLivePlanCompatibility.CanSwap(stable, Make(identified with { ClipId = "other" })),
        "different clip identity accepted");
    Expect(!GpuLivePlanCompatibility.CanSwap(stable, Make(identified with { SourceGeneration = "replaced" })),
        "changed recording generation accepted");
    var hybrid = GpuCompositePlan.Build(
        new RenderSequence(new[] { baseClip }, 5,
            SequenceSettings.Default, Tracks: TimelineTrack.Defaults()),
        Array.Empty<MediaAsset>(), preparedByFfmpeg: true);
    Expect(!GpuLivePlanCompatibility.CanSwap(hybrid, initial),
        "FFmpeg-prepared hybrid must never take the native live-update path");
});

Check("high-fidelity preview tiers are capped and preserve the software pipe", () =>
{
    Expect(HighFidelityPreviewPolicy.StillResolution(3840, 2160,
        PreviewResolutionMode.Full) == (3840, 2160), "4K still was capped");
    Expect(HighFidelityPreviewPolicy.StillResolution(2560, 1440,
        PreviewResolutionMode.Balanced) == (1920, 1080),
        "balanced still exceeded 1080p");
    Expect(HighFidelityPreviewPolicy.StillResolution(1280, 720,
        PreviewResolutionMode.Full) == (1280, 720),
        "720p source should not be enlarged to 1080p");
    Expect(HighFidelityPreviewPolicy.StillResolution(1920, 1080,
        PreviewResolutionMode.Performance) == (0, 0),
        "performance mode started a large still renderer");
    Expect(HighFidelityPreviewPolicy.StillResolution(1080, 1920,
        PreviewResolutionMode.Full) == (3840, 2160),
        "portrait monitoring needs full height within a 16:9 canvas");
    Expect(AdaptivePreviewPolicy.Resolution(
        new RenderSequence(Array.Empty<RenderClip>(), 1,
            SequenceSettings.Default), PreviewResolutionMode.Full, 3) ==
            (960, 540), "realtime BGRA pipe changed size");
});

Check("native monitoring tiers adapt to viewer and quality mode", () =>
{
    Expect(HighFidelityPreviewPolicy.NativeResolution(
        2560, 1440, 3840, 2160, PreviewResolutionMode.Full, false)
        == (3840, 2160), "full GPU output did not reach UHD");
    Expect(HighFidelityPreviewPolicy.NativeResolution(
        1500, 844, 3840, 2160, PreviewResolutionMode.Balanced, false)
        == (1920, 1080), "balanced GPU output not 1080p");
    Expect(HighFidelityPreviewPolicy.NativeResolution(
        2560, 1440, 3840, 2160, PreviewResolutionMode.Performance, false)
        == (960, 540), "performance GPU exceeded 540p");
    Expect(HighFidelityPreviewPolicy.NativeResolution(
        2560, 1440, 3840, 2160, PreviewResolutionMode.Adaptive, false, 2)
        == (960, 540), "slow GPU previews did not lower quality");
    Expect(HighFidelityPreviewPolicy.NativeResolution(
        1000, 562, 3840, 2160, PreviewResolutionMode.Adaptive, true, 2)
        == (3840, 2160), "paused GPU still did not refine to 4K");
});

Check("full-quality FFmpeg filter graph retains high-resolution BGRA output", () =>
{
    var sequence = new RenderSequence(Array.Empty<RenderClip>(), 1,
        SequenceSettings.Default);
    var output = TimelinePreviewGraph.VideoFilter(sequence,
        renderWidth: 3840, renderHeight: 2160,
        outputWidth: 3840, outputHeight: 2160);
    Expect(output.Contains("3840", StringComparison.Ordinal) &&
        output.Contains("2160", StringComparison.Ordinal),
        "UHD composition resolution was not used");
    Expect(!output.Contains("scale=960:540", StringComparison.Ordinal),
        "full-quality still was silently downscaled to software playback");
});

Check("reject old playback generations and old graph revisions", () =>
{
    Expect(PreviewFrameConsistency.AcceptPlayback(5, true, 5, 42, 42),
        "current frame was rejected");
    Expect(!PreviewFrameConsistency.AcceptPlayback(4, true, 5, 42, 42),
        "previous decoder generation was accepted");
    Expect(!PreviewFrameConsistency.AcceptPlayback(5, true, 5, 41, 42),
        "previous effect graph was accepted");
    Expect(!PreviewFrameConsistency.AcceptPlayback(5, false, 5, 42, 42),
        "paused player delivered video");
    Expect(!PreviewFrameConsistency.AcceptPlayback(-1, true, 5, 42, 42),
        "still preview was accepted as playback");
});

Check("reject cancelled and stale still renders", () =>
{
    Expect(PreviewFrameConsistency.AcceptStill(false, 7, 7, 3, 3),
        "current still was rejected");
    Expect(!PreviewFrameConsistency.AcceptStill(true, 7, 7, 3, 3),
        "cancelled burst was accepted");
    Expect(!PreviewFrameConsistency.AcceptStill(false, 6, 7, 3, 3),
        "pre-edit burst was accepted");
    Expect(!PreviewFrameConsistency.AcceptStill(false, 7, 7, 2, 3),
        "pre-proxy burst was accepted");
});

Check("seek and step exactly on rational frames without drifting", () =>
{
    foreach (var rate in SequenceFrameRate.Standard)
    {
        var start = SequenceTimecode.SecondsAt(120000, rate);
        Near(PreviewFrameConsistency.Snap(start + .00001, 6000, rate), start,
            "snap at " + rate.Label);
        var current = start;
        for (var i = 0; i < 500; i++)
            current = PreviewFrameConsistency.Step(current, +1, 6000, rate);
        Expect(PreviewFrameConsistency.FrameAt(current, rate) == 120500,
            "forward frame stepping drifted at " + rate.Label);
        for (var i = 0; i < 500; i++)
            current = PreviewFrameConsistency.Step(current, -1, 6000, rate);
        Expect(PreviewFrameConsistency.FrameAt(current, rate) == 120000,
            "backward frame stepping drifted at " + rate.Label);
        Near(PreviewFrameConsistency.Step(0, -1, 6000, rate), 0,
            "negative cursor at " + rate.Label);
    }
});

Check("seek clamps to the end cursor", () =>
{
    var rate = SequenceFrameRate.Fps29_97;
    var end = PreviewFrameConsistency.Snap(1000, 3.25, rate);
    Expect(PreviewFrameConsistency.FrameAt(end, rate) ==
        (int)Math.Ceiling(3.25 * rate.Value - 1e-8),
        "cursor escaped the end of the sequence");
    Near(PreviewFrameConsistency.Snap(-50, 3.25, rate), 0,
        "negative seek");
});

Check("static rotation and zoom can return to their neutral values", () =>
{
    var clip = new TimelineClip { Start = 0, Duration = 5 };
    ClipTransformEditing.Set(clip, ClipKeyframeProperty.Rotation, 0, 180);
    ClipTransformEditing.Set(clip, ClipKeyframeProperty.Zoom, 0, 2);
    Near(clip.GetEffectsAt(0).RotationDegrees, 180, "initial rotation");
    ClipTransformEditing.Set(clip, ClipKeyframeProperty.Rotation, 0, 0);
    ClipTransformEditing.Set(clip, ClipKeyframeProperty.Zoom, 0, 1);
    Near(clip.GetEffectsAt(0).RotationDegrees, 0, "reset rotation");
    Near(clip.GetEffectsAt(0).Zoom, 1, "reset zoom");
});

Check("adjacent 59.94/60fps animation points remain independent", () =>
{
    foreach (var rate in new[] { SequenceFrameRate.Fps59_94,
                                 SequenceFrameRate.Fps60 })
    {
        var clip = new TimelineClip { Start = 0, Duration = 5 };
        var first = SequenceTimecode.SecondsAt(60, rate);
        var second = SequenceTimecode.SecondsAt(61, rate);
        clip.SetKeyframe(ClipKeyframeProperty.Rotation, first, 180);
        clip.SetKeyframe(ClipKeyframeProperty.Rotation, second, 90);
        Expect(clip.Keyframes.Count == 2, "adjacent keyframes merged");
        ClipTransformEditing.Set(clip, ClipKeyframeProperty.Rotation, first, 0);
        Expect(clip.Keyframes.Count == 2, "editing keyframe deleted neighbour");
        Near(clip.EffectValue(ClipKeyframeProperty.Rotation, first), 0,
            "keyed rotation reset");
        Near(clip.EffectValue(ClipKeyframeProperty.Rotation, second), 90,
            "neighbour keyframe");
        Expect(clip.RemoveKeyframe(ClipKeyframeProperty.Rotation, first),
            "unable to remove selected keyframe");
        Expect(clip.Keyframes.Count == 1, "removing keyframe deleted neighbour");
    }
});

Check("effect changes are undoable and redoable", () =>
{
    var project = new EditorProject();
    var clip = new TimelineClip { Name = "Test footage", Start = 0,
                                  Duration = 5, TrackIndex = 0 };
    project.Clips.Add(clip);
    var before = TimelineState.Capture(project, new[] { clip.Id });
    ClipTransformEditing.Set(clip, ClipKeyframeProperty.Rotation, 0, 180);
    ClipTransformEditing.Set(clip, ClipKeyframeProperty.Zoom, 0, 2);
    var after = TimelineState.Capture(project, new[] { clip.Id });
    var history = new TimelineEditHistory();
    Expect(history.Record(before, after), "edit history rejected change");
    history.Undo(after)!.Restore(project);
    Near(project.Clips.Single().RotationDegrees, 0, "undo rotation");
    Near(project.Clips.Single().Zoom, 1, "undo zoom");
    history.Redo(TimelineState.Capture(project, new[] { clip.Id }))!
        .Restore(project);
    Near(project.Clips.Single().RotationDegrees, 180, "redo rotation");
    Near(project.Clips.Single().Zoom, 2, "redo zoom");
});

Check("preview filter graph returns to neutral after a reset", () =>
{
    var clip = new TimelineClip { Start = 0, Duration = 5 };
    RenderSequence Snapshot()
    {
        var renderClip = new RenderClip("test", "fixture.mp4", 0, 0, 5, 0,
            clip.GetEffects(), false, false, "", clip.Keyframes.ToArray(),
            VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0);
        return new RenderSequence(new[] { renderClip }, 5, SequenceSettings.Default);
    }
    var neutral = TimelinePreviewGraph.VideoFilter(Snapshot());
    ClipTransformEditing.Set(clip, ClipKeyframeProperty.Rotation, 0, 180);
    ClipTransformEditing.Set(clip, ClipKeyframeProperty.Zoom, 0, 2);
    var changed = TimelinePreviewGraph.VideoFilter(Snapshot());
    Expect(changed != neutral && changed.Contains("rotate=a=", StringComparison.Ordinal),
        "the changed preview filter graph ignored rotation");
    ClipTransformEditing.Set(clip, ClipKeyframeProperty.Rotation, 0, 0);
    ClipTransformEditing.Set(clip, ClipKeyframeProperty.Zoom, 0, 1);
    var restored = TimelinePreviewGraph.VideoFilter(Snapshot());
    Expect(restored == neutral,
        "the neutral reset did not remove obsolete transform filters");
});

Check("still cache keys include project and proxy revisions", () =>
{
    var cache = new CompositeStillCache();
    var pixels = new byte[FfmpegMediaService.FrameByteCount];
    pixels[0] = 77;
    cache.Store(5, 120, 2, pixels);
    Expect(cache.TryGet(5, 120, 2, out var hit) && hit[0] == 77,
        "matching cached still not found");
    Expect(!cache.TryGet(6, 120, 2, out _), "old project still reused");
    Expect(!cache.TryGet(5, 120, 3, out _), "old proxy still reused");
    Expect(!cache.TryGet(5, 121, 2, out _), "neighbouring still reused");
    cache.Clear();
    Expect(cache.Count == 0, "cache clear retained frames");
});

Check("GPU-first deadlines are exact even on 4K/60 and NTSC timelines", () =>
{
    foreach (var rate in SequenceFrameRate.Standard)
    {
        var last = GpuFirstFrameSchedule.LastExclusive(120, rate);
        Expect(last == (long)Math.Ceiling(120 * rate.Value - 1e-8),
            "GPU-first final frame bound is wrong");
        var frame = SequenceTimecode.FrameAt(60, rate);
        var second = SequenceTimecode.SecondsAt(frame, rate);
        Expect(GpuFirstFrameSchedule.FrameAt(second, rate) == frame,
            "native frame deadline drifted from rational timebase");
        Expect(GpuFirstFrameSchedule.LastExclusive(0, rate) == 0,
            "empty timeline emitted frames");
    }
});

Check("GPU-first refuses stale plans and unavailable GPU surfaces", () =>
{
    bool Allowed(bool ready, bool present, bool project, bool sequence,
        long captured, long current, int sourceProxy = 3, int currentProxy = 3) =>
        GpuFirstFrameSchedule.IsEligible(ready, present, project,
            sequence, captured, current, sourceProxy, currentProxy);
    Expect(Allowed(true, true, true, true, 7, 7),
        "eligible current native plan refused");
    Expect(!Allowed(false, true, true, true, 7, 7),
        "missing GPU surface accepted");
    Expect(!Allowed(true, false, true, true, 7, 7),
        "missing GPU render plan accepted");
    Expect(!Allowed(true, true, false, true, 7, 7),
        "different project accepted");
    Expect(!Allowed(true, true, true, false, 7, 7),
        "different sequence accepted");
    Expect(!Allowed(true, true, true, true, 6, 7),
        "stale effect revision accepted");
    Expect(!Allowed(true, true, true, true, 7, 7, 2, 3),
        "stale proxy source accepted");
});

Check("GPU-first frame deadlines can seek without accumulating rounding error", () =>
{
    var rate = SequenceFrameRate.Fps59_94;
    var at = SequenceTimecode.FrameAt(10, rate);
    for (var index = 0; index < 10000; index++)
    {
        var seconds = SequenceTimecode.SecondsAt(at + index, rate);
        Expect(GpuFirstFrameSchedule.FrameAt(seconds, rate) == at + index,
            "GPU-first frame number drifted");
    }
});

Check("multi-lane batch moves preserve easing, spacing and other properties", () =>
{
    var clip = new TimelineClip { Start = 0, Duration = 10 };
    clip.SetKeyframe(ClipKeyframeProperty.Rotation, 1, 20, KeyframeEasing.EaseIn);
    clip.SetKeyframe(ClipKeyframeProperty.PositionX, 2, 50, KeyframeEasing.Hold);
    clip.SetKeyframe(ClipKeyframeProperty.VolumeDb, 3, -6);
    var selection = clip.Keyframes.Where(k =>
        k.Property != ClipKeyframeProperty.VolumeDb).ToArray();
    var moved = InspectorKeyframeWorkflow.Translate(clip, selection, 15, 30);
    Expect(moved.Count == 2, "batch move failed");
    Near(moved.Single(k => k.Property == ClipKeyframeProperty.Rotation).Time,
        1.5, "rotation moved incorrectly");
    Near(moved.Single(k => k.Property == ClipKeyframeProperty.PositionX).Time,
        2.5, "position moved incorrectly");
    Expect(moved.Single(k => k.Property == ClipKeyframeProperty.PositionX).Easing ==
        KeyframeEasing.Hold, "easing lost");
    Near(clip.Keyframes.Single(k => k.Property == ClipKeyframeProperty.VolumeDb).Time,
        3, "unselected lane moved");
});

Check("batch movement refuses collisions and clamps at clip edges", () =>
{
    var clip = new TimelineClip { Duration = 4 };
    clip.SetKeyframe(ClipKeyframeProperty.Rotation, 1, 5);
    clip.SetKeyframe(ClipKeyframeProperty.Rotation, 2, 50);
    var first = clip.Keyframes.Single(k => Math.Abs(k.Time - 1) < 1e-6);
    var conflict = InspectorKeyframeWorkflow.Translate(clip, new[] { first }, 30, 30);
    Expect(conflict.Count == 1 && conflict[0].Time < 2,
        "drag jumped across a neighbouring key");
    Near(conflict[0].Time, 59d / 30, "drag did not stop one frame before neighbour");
    Expect(clip.Keyframes.Count == 2, "collision changed the keyframe count");
    var moved = InspectorKeyframeWorkflow.Translate(clip,
        clip.Keyframes.ToArray(), 99999, 30);
    Expect(moved.Count == 2, "bounded movement failed");
    Expect(moved.All(k => k.Time >= 0 && k.Time <= 4), "keys exceeded clip");
    Near(moved.Max(k => k.Time), 4, "group did not stop at edge");
});

Check("curve clipboard anchors compatible X-Y curves and preserves easing", () =>
{
    var source = new TimelineClip { Duration = 8 };
    source.SetKeyframe(ClipKeyframeProperty.PositionX, .5, 40,
        KeyframeEasing.EaseOut);
    source.SetKeyframe(ClipKeyframeProperty.PositionX, 1, 100,
        KeyframeEasing.Hold);
    var copy = InspectorCurveClipboard.Copy(source, ClipKeyframeProperty.PositionX)!;
    var target = new TimelineClip { Duration = 5 };
    Expect(!copy.CanPaste(target, ClipKeyframeProperty.Rotation, 2, 30),
        "incompatible property accepted");
    Expect(!copy.CanPaste(target, ClipKeyframeProperty.PositionY, 4.8, 30),
        "out-of-bounds curve accepted");
    Expect(copy.Paste(target, ClipKeyframeProperty.PositionY, 2, 30),
        "compatible curve rejected");
    var keys = target.Keyframes.OrderBy(k => k.Time).ToArray();
    Expect(keys.Length == 2, "incorrect pasted point count");
    Near(keys[0].Time, 2, "incorrect anchored curve time");
    Near(keys[1].Time, 2.5, "incorrect relative curve spacing");
    Expect(keys[0].Easing == KeyframeEasing.EaseOut &&
           keys[1].Easing == KeyframeEasing.Hold, "curve easing changed");
});

Check("effect group bypass restores mixed states and survives JSON", () =>
{
    var clip = new TimelineClip { Duration = 5 };
    var a = StackEffectRules.Create(StackEffectKind.Blur);
    var b = StackEffectRules.Create(StackEffectKind.Contrast) with { Enabled = false };
    clip.EffectStack.AddRange(new[] { a, b });
    Expect(StackEffectGroupEditing.Group(clip, new[] { a.Id, b.Id }),
        "could not group neighbouring filters");
    var group = clip.EffectStack[0].GroupId;
    Expect(group.Length > 0 && clip.EffectStack[1].GroupId == group,
        "group membership mismatch");
    Expect(StackEffectGroupEditing.ToggleBypass(clip, group),
        "could not bypass group");
    Expect(clip.EffectStack.All(e => !e.Enabled && e.GroupEnabledBeforeBypass.HasValue),
        "bypass did not retain states");
    var json = System.Text.Json.JsonSerializer.Serialize(clip.EffectStack);
    var restored = System.Text.Json.JsonSerializer.Deserialize<StackEffect[]>(json)!;
    clip.EffectStack.Clear();
    clip.EffectStack.AddRange(restored);
    Expect(StackEffectGroupEditing.ToggleBypass(clip, group),
        "could not restore persisted bypass");
    Expect(clip.EffectStack[0].Enabled && !clip.EffectStack[1].Enabled &&
           clip.EffectStack.All(e => e.GroupEnabledBeforeBypass is null),
        "mixed original states were not restored");
    Expect(clip.EffectStack.All(e => StackEffectRules.IsValid(e, false)),
        "grouped effects failed validation");
});

Check("group ordering and undo restore without breaking adjacency", () =>
{
    var project = new EditorProject();
    var clip = new TimelineClip { Duration = 5 };
    var first = StackEffectRules.Create(StackEffectKind.Sepia);
    var second = StackEffectRules.Create(StackEffectKind.Blur);
    var third = StackEffectRules.Create(StackEffectKind.Contrast);
    clip.EffectStack.AddRange(new[] { first, second, third });
    project.Clips.Add(clip);
    var before = TimelineState.Capture(project, new[] { clip.Id });
    Expect(StackEffectGroupEditing.Group(clip, new[] { first.Id, second.Id }),
        "group failed");
    var id = clip.EffectStack[0].GroupId;
    Expect(StackEffectGroupEditing.Move(clip, id, 1), "group failed to move");
    Expect(clip.EffectStack[0].Id == third.Id &&
           clip.EffectStack[1].GroupId == id &&
           clip.EffectStack[2].GroupId == id, "group split during reorder");
    var history = new TimelineEditHistory();
    var after = TimelineState.Capture(project, new[] { clip.Id });
    Expect(history.Record(before, after), "group history not recorded");
    history.Undo(after)!.Restore(project);
    Expect(project.Clips.Single().EffectStack.All(e => e.GroupId == ""),
        "undo did not clear group metadata");
    history.Redo(TimelineState.Capture(project, new[] { clip.Id }))!
        .Restore(project);
    Expect(project.Clips.Single().EffectStack[1].GroupId == id,
        "redo did not restore grouped ordering");
});

Check("batch value edits retain per-property ranges and existing easing", () =>
{
    var clip = new TimelineClip { Duration = 5 };
    clip.SetKeyframe(ClipKeyframeProperty.Rotation, 1, 0, KeyframeEasing.Hold);
    clip.SetKeyframe(ClipKeyframeProperty.Zoom, 2, 1, KeyframeEasing.EaseIn);
    clip.SetKeyframe(ClipKeyframeProperty.VolumeDb, 3, -6);
    var selected = clip.Keyframes.Where(k =>
        k.Property != ClipKeyframeProperty.VolumeDb).ToArray();
    var moved = InspectorKeyframeWorkflow.AdjustValues(clip, selected, 10);
    Expect(moved.Count == 2, "multi-value nudge did not edit both lanes");
    Near(moved.Single(k => k.Property == ClipKeyframeProperty.Rotation).Value,
        36, "rotation nudge should use rotation range");
    Near(moved.Single(k => k.Property == ClipKeyframeProperty.Zoom).Value,
        1.375, "zoom nudge should use zoom range");
    Expect(moved.Single(k => k.Property == ClipKeyframeProperty.Rotation).Easing ==
        KeyframeEasing.Hold, "value nudge changed easing");
    Near(clip.Keyframes.Single(k => k.Property == ClipKeyframeProperty.VolumeDb).Value,
        -6, "unselected value was changed");
});

Check("VST3 validates ordered chains and rejects corrupt state", () =>
{
    var id = "0123456789abcdef0123456789abcdef";
    var plugin = new Vst3EffectInstance("a", "C:/VST3/Compressor.vst3", id,
        "Stereo compressor", Parameters: new[]
        {
            new Vst3ParameterSetting(7, .5)
        });
    Expect(Vst3EffectRules.Valid(new[] { plugin }), "valid chain rejected");
    Expect(!Vst3EffectRules.Valid(new[] { plugin, plugin }),
        "duplicate instance ID accepted");
    Expect(!Vst3EffectRules.Valid(new[]
        { plugin with { ClassId = "not-a-class" } }), "invalid class ID accepted");
    Expect(!Vst3EffectRules.Valid(new[]
        { plugin with { StateBase64 = new string('A', 2_800_001) } }),
        "oversized state accepted");
    Expect(!Vst3EffectRules.Valid(new[]
        { plugin with { Parameters = new[]
            { new Vst3ParameterSetting(7, double.NaN) } } }),
        "nonfinite parameter accepted");
});

Check("VST3 automation interpolates correctly and trim rebases clip keys", () =>
{
    var effect = new Vst3EffectInstance("sweep", "C:/VST3/EQ.vst3",
        "0123456789abcdef0123456789abcdef", "EQ", Parameters: new[]
        {
            new Vst3ParameterSetting(10, .25, new[]
            {
                new Vst3AutomationPoint(1, 0),
                new Vst3AutomationPoint(3, 1)
            })
        });
    var parameter = effect.Parameters!.Single();
    Near(parameter.At(0), 0, "automation pre-first hold");
    Near(parameter.At(2), .5, "automation linear interpolation");
    Near(parameter.At(4), 1, "automation post-last hold");
    var revised = Vst3EffectRules.Rebase(new[] { effect }, 1, 3);
    var points = revised.Single().Parameters!.Single().Keys!;
    Near(points[0].Time, 0, "trim start");
    Near(points[1].Time, 2, "trim end");
    Expect(points.SequenceEqual(new[]
    {
        new Vst3AutomationPoint(0, 0), new Vst3AutomationPoint(2, 1)
    }), "trim altered automation values");
});

Check("VST3 clip effects survive copy, JSON serialization and undo/redo", () =>
{
    var project = new EditorProject();
    var clip = new TimelineClip
    {
        Name = "Dialogue", Duration = 5, TrackIndex = 3, IsAudio = true
    };
    var effect = new Vst3EffectInstance("fx1", "C:/VST3/Delay.vst3",
        "0123456789abcdef0123456789abcdef", "Delay",
        StateBase64: Convert.ToBase64String(new byte[] { 1, 2, 3 }),
        Parameters: new[] { new Vst3ParameterSetting(8, .33) });
    clip.Vst3Effects.Add(effect);
    project.Clips.Add(clip);
    var copied = clip.Copy(0, 5, 0);
    Expect(copied.Vst3Effects.Single() == effect, "copied clip lost plugin");
    var json = System.Text.Json.JsonSerializer.Serialize(copied.Vst3Effects);
    var restored = System.Text.Json.JsonSerializer
        .Deserialize<Vst3EffectInstance[]>(json)!;
    Expect(restored.Single().StateBase64 == effect.StateBase64,
        "saved plugin state blob changed");
    var before = TimelineState.Capture(project, new[] { clip.Id });
    clip.Vst3Effects[0] = effect with { Enabled = false };
    var after = TimelineState.Capture(project, new[] { clip.Id });
    var history = new TimelineEditHistory();
    Expect(history.Record(before, after), "plugin bypass not undoable");
    history.Undo(after)!.Restore(project);
    Expect(project.Clips.Single().Vst3Effects.Single().Enabled, "undo bypass");
    history.Redo(TimelineState.Capture(project, new[] { clip.Id }))!
        .Restore(project);
    Expect(!project.Clips.Single().Vst3Effects.Single().Enabled, "redo bypass");
});

Check("VST3 track/master chain save preserves independent processing scopes", () =>
{
    var effect = new Vst3EffectInstance("track1", "C:/VST3/Filter.vst3",
        "0123456789abcdef0123456789abcdef", "Filter");
    var project = new EditorProject();
    project.AudioTracks[3] = project.AudioTracks[3] with
        { Vst3Effects = new[] { effect } };
    project.MasterAudio = project.MasterAudio with
        { Vst3Effects = new[] { effect with { Id = "master1" } } };
    var snapshot = TimelineState.Capture(project, Array.Empty<string>());
    project.AudioTracks[3] = project.AudioTracks[3] with
        { Vst3Effects = null };
    project.MasterAudio = project.MasterAudio with
        { Vst3Effects = null };
    snapshot.Restore(project);
    Expect(project.AudioTracks[3].Vst3Effects!.Single().Id == "track1",
        "track effect chain lost in history");
    Expect(project.MasterAudio.Vst3Effects!.Single().Id == "master1",
        "master effect chain lost in history");
    Expect(Vst3EffectRules.Valid(project.AudioTracks[3].Vst3Effects) &&
           Vst3EffectRules.Valid(project.MasterAudio.Vst3Effects),
        "restored mixer chain invalid");
});

Check("VST3 preparation detects enabled effects without loading plugins", () =>
{
    var effect = new Vst3EffectInstance("clip", "C:/VST3/Gain.vst3",
        "0123456789abcdef0123456789abcdef", "Gain");
    var source = new RenderClip("Test", "fake.wav", 3, 0, 5, 0,
        new ClipEffects(), true, true, "", Array.Empty<ClipKeyframe>(),
        VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0,
        Vst3Effects: new[] { effect });
    var render = new RenderSequence(new[] { source }, 5, SequenceSettings.Default);
    Expect(Vst3AudioPreparation.HasEffects(render),
        "enabled clip plugin was not discovered");
    var bypassed = render with
    {
        Clips = new[] { source with
            { Vst3Effects = new[] { effect with { Enabled = false } } } }
    };
    Expect(!Vst3AudioPreparation.HasEffects(bypassed),
        "bypassed plugin still required worker processing");
    var master = render with
    {
        Clips = bypassed.Clips,
        MasterAudio = new MasterAudioSettings(Vst3Effects: new[] { effect })
    };
    Expect(Vst3AudioPreparation.HasEffects(master),
        "master plugin was not discovered");
});

Check("interchange file URLs preserve spaces and reserved characters", () =>
{
    var folder = Path.Combine(Path.GetTempPath(), "CrypticVideo OTIO + XML #fixtures");
    var path = Path.GetFullPath(Path.Combine(folder, "Camera A #2.mov"));
    var uri = TimelineInterchangeService.FileUrl(path);
    Expect(uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase),
        "media URI is not a file URL");
    Expect(uri.Contains("%23") && uri.Contains("%20"),
        "media URI did not encode whitespace or hash");
    Expect(TimelineInterchangeService.LocalPathFromUrl(uri, folder) == path,
        "media URI was not decoded to the original local file path");
    Expect(TimelineInterchangeService.LocalPathFromUrl(
        "https://example.invalid/source.mp4", folder) is null,
        "network media URL was incorrectly treated as a local file");
});

Check("OTIO round-trip retains tracks, media, markers and overlapping dissolve", () =>
{
    var project = new EditorProject();
    var sequence = project.ActiveSequence;
    sequence.Name = "OpenTimelineIO handoff";
    var media = new MediaAsset
    {
        FilePath = Path.Combine(Path.GetTempPath(), "otio camera.mov"),
        DurationSeconds = 45, HasVideo = true, HasAudio = true
    };
    project.Media.Add(media);
    sequence.Clips.Add(new TimelineClip
    {
        Name = "A", MediaId = media.Id, TrackIndex = 2,
        Start = 0, Duration = 4, SourceIn = 1
    });
    sequence.Clips.Add(new TimelineClip
    {
        Name = "B", MediaId = media.Id, TrackIndex = 2,
        Start = 3, Duration = 4, SourceIn = 8,
        VideoTransition = VideoTransitionKind.Dissolve, VideoFadeIn = 1
    });
    sequence.Clips.Add(new TimelineClip
    {
        Name = "Overlay", MediaId = media.Id, TrackIndex = 1,
        Start = 1, Duration = 2, SourceIn = 20
    });
    sequence.Markers.Add(new TimelineMarker("marker-a", 2, "Client revision"));
    var export = TimelineInterchangeService.ExportOtio(project, sequence);
    Expect(export.Text.Contains("Transition.1") &&
           export.Text.Contains("SMPTE_Dissolve"),
        "OTIO omitted an eligible cross dissolve");
    var plan = TimelineInterchangeService.ParseOtio(export.Text,
        Path.GetTempPath());
    Expect(plan.Root.Video.Sum(t => t.Items.Count) == 3,
        "OTIO track mapping lost a clip");
    Expect(plan.Root.Video.Any(t => t.Items.Any(item =>
        item.VideoTransition == VideoTransitionKind.Dissolve &&
        Math.Abs(item.VideoFadeIn - 1) < 1e-6)),
        "OTIO transition offsets were not imported");
    Expect(plan.Root.Markers.Any(m => m.Name == "Client revision"),
        "OTIO marker was not imported");
    var copy = new EditorProject();
    copy.Media.Add(media);
    var resolved = TimelineInterchangeService.MediaNeeds(plan)
        .ToDictionary(need => need.Path, _ => media,
            StringComparer.OrdinalIgnoreCase);
    var output = TimelineInterchangeService.BuildSequences(
        copy, plan, resolved, SequenceSettings.Default, new List<string>());
    Expect(output.Clips.Count(c => !c.IsAudio) == 3,
        "OTIO built the wrong number of video clips");
    Expect(output.Clips.Any(c => c.VideoTransition == VideoTransitionKind.Dissolve),
        "OTIO built clips without the dissolve");
});

Check("OTIO active reference selection never substitutes another source", () =>
{
    var template = """
        {"OTIO_SCHEMA":"Timeline.1","tracks":{"OTIO_SCHEMA":"Stack.1","children":[
          {"OTIO_SCHEMA":"Track.1","kind":"Video","children":[
            {"OTIO_SCHEMA":"Clip.2","name":"Selected take","source_range":{"start_time":{"value":0,"rate":25},"duration":{"value":50,"rate":25}},
             "media_references":{"DEFAULT_MEDIA":{"OTIO_SCHEMA":"ExternalReference.1","target_url":"original.mov"},
                                  "PROXY":{"OTIO_SCHEMA":"ExternalReference.1","target_url":"proxy.mov"}}
             ACTIVE}
          ]}
        ]}}
        """;
    bool Rejected(string active)
    {
        try { TimelineInterchangeService.ParseOtio(template.Replace("ACTIVE", active), Path.GetTempPath()); return false; }
        catch (InvalidDataException) { return true; }
    }
    Expect(Rejected(",\"active_media_reference_key\":\"UNKNOWN\"") &&
        Rejected(",\"active_media_reference_key\":\"\"") &&
        Rejected(",\"active_media_reference_key\":null"),
        "Invalid active media key selected a different reference");
    var proxy = TimelineInterchangeService.ParseOtio(template.Replace("ACTIVE",
        ",\"active_media_reference_key\":\"PROXY\""), Path.GetTempPath());
    Expect(Path.GetFileName(TimelineInterchangeService.MediaNeeds(proxy).Single().Path) == "proxy.mov",
        "Valid explicit proxy reference was not selected");
    var fallback = TimelineInterchangeService.ParseOtio(template.Replace("ACTIVE", ""), Path.GetTempPath());
    Expect(Path.GetFileName(TimelineInterchangeService.MediaNeeds(fallback).Single().Path) == "original.mov",
        "Unspecified media key did not select the standard default");
    var ambiguous = template.Replace("DEFAULT_MEDIA", "ORIGINAL").Replace("ACTIVE", "");
    bool rejected = false;
    try { TimelineInterchangeService.ParseOtio(ambiguous, Path.GetTempPath()); }
    catch (InvalidDataException) { rejected = true; }
    Expect(rejected, "Ambiguous alternative media selection was silently accepted");
});

Check("Nested audio import omits silent child references without shifting later audio", () =>
{
    var picture = new MediaAsset { FilePath = Path.Combine(Path.GetTempPath(), "nested-silent.mov"),
        HasVideo = true, DurationSeconds = 10 };
    var sound = new MediaAsset { FilePath = Path.Combine(Path.GetTempPath(), "nested-sound.wav"),
        HasAudio = true, DurationSeconds = 10 };
    var child = new TimelineInterchangeService.StackPlan { Key = "silent" };
    var v = new TimelineInterchangeService.TrackPlan { Duration = 3 };
    v.Items.Add(new("Picture", 0, 3, 0, picture.FilePath, null, 1, false, 0, null));
    child.Video.Add(v);
    var root = new TimelineInterchangeService.StackPlan();
    var audio = new TimelineInterchangeService.TrackPlan { Duration = 5 };
    audio.Items.Add(new("Silent nest", 0, 3, 0, null, child, 1, false, null, null));
    audio.Items.Add(new("Following sound", 3, 2, 0, sound.FilePath, null, 1, false, 0, null));
    root.Audio.Add(audio);
    var project = new EditorProject();
    project.Media.Add(picture); project.Media.Add(sound);
    var warnings = new List<string>();
    var built = TimelineInterchangeService.BuildSequences(project,
        new TimelineInterchangeService.ImportPlan { Root = root },
        new Dictionary<string, MediaAsset> { [picture.FilePath] = picture, [sound.FilePath] = sound },
        SequenceSettings.Default, warnings);
    Expect(built.Clips.Count == 1 && built.Clips.Single().Start == 3 &&
        built.Clips.Single().MediaId == sound.Id && warnings.Any(w => w.Contains("silent sequences")),
        "Silent nested audio reference survived or shifted the following edit");
    v.Items[0] = v.Items[0] with { MediaPath = picture.FilePath, SuppressEmbeddedAudio = false };
    var withAudio = new MediaAsset { FilePath = picture.FilePath, HasVideo = true, HasAudio = true, DurationSeconds = 10 };
    var second = new EditorProject();
    second.Media.Add(withAudio); second.Media.Add(sound);
    var playable = TimelineInterchangeService.BuildSequences(second,
        new TimelineInterchangeService.ImportPlan { Root = root },
        new Dictionary<string, MediaAsset> { [picture.FilePath] = withAudio, [sound.FilePath] = sound },
        SequenceSettings.Default, new List<string>());
    Expect(playable.Clips.Count == 2 && playable.Clips.Any(c => c.IsAudio && c.SourceSequenceId is not null),
        "Nested child with embedded audio was discarded");
});

Check("FCP7 collections retain all top-level compositions and shared file definitions", () =>
{
    var xml = """
        <xmeml version="5"><project><children>
          <sequence id="s1"><name>First</name><rate><timebase>25</timebase></rate>
            <media><video><track><clipitem><name>One</name><start>0</start><end>50</end><in>0</in><out>50</out>
              <file id="file1"><pathurl>camera.mov</pathurl><rate><timebase>25</timebase></rate></file>
            </clipitem></track></video></media></sequence>
          <bin><children><sequence id="s2"><name>Second</name><rate><timebase>50</timebase></rate>
            <media><video><track><clipitem><name>Two</name><start>100</start><end>200</end><in>25</in><out>75</out>
              <file id="file1"/>
            </clipitem></track></video></media></sequence></children></bin>
        </children></project></xmeml>
        """;
    var plans = TimelineInterchangeService.ParseFcp7Compositions(xml, Path.GetTempPath(), SequenceSettings.Default);
    Expect(plans.Count == 2 && plans[0].Name == "First" && plans[1].Name == "Second" &&
        plans[0].FrameRate == SequenceFrameRate.Fps25 && plans[1].FrameRate?.Value == 50,
        "FCP7 collection lost a sequence or its independent timebase");
    var items = plans.Select(p => p.Root.Video.Single().Items.Single()).ToArray();
    Expect(items[0].MediaPath == items[1].MediaPath && items[1].Start == 2 &&
        items[1].Duration == 2 && items[1].SourceStart == 1 && items[1].Speed == 1,
        "FCP7 collection lost shared source definition or mixed-rate timing");
    var inferred = TimelineInterchangeService.ParseFcp7Compositions(xml.Replace("<out>75</out>", ""),
        Path.GetTempPath(), SequenceSettings.Default)[1].Root.Video.Single().Items.Single();
    Expect(inferred.SourceStart == 1 && inferred.Duration == 2 && inferred.Speed == 1,
        "Missing source-out was inferred in record frames instead of source frames");
    var one = TimelineInterchangeService.ParseFcp7Xml(xml, Path.GetTempPath(), SequenceSettings.Default);
    Expect(one.Warnings.Any(w => w.Contains("2 compositions")), "Single-plan API silently dropped compositions");
    bool conflict = false;
    try { TimelineInterchangeService.ParseFcp7Compositions(xml.Replace("<file id=\"file1\"/>",
        "<file id=\"file1\"><pathurl>different.mov</pathurl></file>"), Path.GetTempPath(), SequenceSettings.Default); }
    catch (InvalidDataException) { conflict = true; }
    Expect(conflict, "Conflicting file ID resolved to arbitrary footage");
});

Check("OTIO nested definitions share only identical sequences and reject cycles", () =>
{
    var media = new MediaAsset { FilePath = Path.Combine(Path.GetTempPath(), "nested.mov"),
        HasVideo = true, DurationSeconds = 100 };
    var parent = new TimelineInterchangeService.StackPlan { Key = "parent" };
    var track = new TimelineInterchangeService.TrackPlan { Name = "V1", Duration = 4 };
    parent.Video.Add(track);
    TimelineInterchangeService.StackPlan Child(string name, double source)
    {
        var child = new TimelineInterchangeService.StackPlan { Name = name, Key = "child" };
        var video = new TimelineInterchangeService.TrackPlan { Name = "V1", Duration = 2 };
        video.Items.Add(new TimelineInterchangeService.ItemPlan("Media", 0, 2, source,
            media.FilePath, null, 1, false, 0, null));
        child.Video.Add(video);
        return child;
    }
    var first = Child("Instance one", 0);
    var second = Child("Instance two", 0);
    TimelineInterchangeService.ItemPlan Nested(TimelineInterchangeService.StackPlan child, double start) =>
        new("Nested", start, 2, 0, null, child, 1, false, null, null);
    track.Items.Add(Nested(first, 0));
    track.Items.Add(Nested(second, 2));
    var plan = new TimelineInterchangeService.ImportPlan { Root = parent };
    var project = new EditorProject();
    project.Media.Add(media);
    var resolved = new Dictionary<string, MediaAsset> { [media.FilePath] = media };
    var output = TimelineInterchangeService.BuildSequences(project, plan, resolved,
        SequenceSettings.Default, new List<string>());
    Expect(output.Clips.Count == 2 && output.Clips[0].SourceSequenceId == output.Clips[1].SourceSequenceId &&
        project.Sequences.Count == 3, "Identical repeated nested definitions were not shared");
    bool Rejected(Action action)
    {
        try { action(); return false; }
        catch (InvalidDataException) { return true; }
    }
    track.Items[1] = Nested(Child("Conflicting", 1), 2);
    int before = project.Sequences.Count;
    Expect(Rejected(() => TimelineInterchangeService.BuildSequences(project, plan, resolved,
        SequenceSettings.Default, new List<string>())) && project.Sequences.Count == before,
        "Conflicting nested definitions modified the project");
    track.Items[1] = Nested(parent, 2);
    Expect(Rejected(() => TimelineInterchangeService.MediaNeeds(plan)), "Reference cycle accepted");
    track.Items[1] = Nested(new TimelineInterchangeService.StackPlan { Key = "parent" }, 2);
    Expect(Rejected(() => TimelineInterchangeService.MediaNeeds(plan)), "Identifier cycle accepted");
});

Check("Interchange admission rejects unrepresentable nested intervals without publishing", () =>
{
    var project = new EditorProject();
    var media = new MediaAsset { FilePath = Path.Combine(Path.GetTempPath(), "nested-gap.mov"),
        HasVideo = true, DurationSeconds = 10 };
    project.Media.Add(media);
    var child = new TimelineInterchangeService.StackPlan { Name = "Child with tail gap" };
    var childTrack = new TimelineInterchangeService.TrackPlan { Duration = 5 };
    childTrack.Items.Add(new("Media", 0, 2, 0, media.FilePath, null, 1, false, 0, null));
    child.Video.Add(childTrack);
    var parent = new TimelineInterchangeService.StackPlan();
    var parentTrack = new TimelineInterchangeService.TrackPlan { Duration = 5 };
    parentTrack.Items.Add(new("Child", 0, 5, 0, null, child, 1, false, null, null));
    parent.Video.Add(parentTrack);
    bool rejected = false;
    try
    {
        TimelineInterchangeService.BuildSequences(project, new TimelineInterchangeService.ImportPlan { Root = parent },
            new Dictionary<string, MediaAsset> { [media.FilePath] = media }, SequenceSettings.Default, new List<string>());
    }
    catch (InvalidDataException ex) { rejected = ex.Message.Contains("representable duration"); }
    Expect(rejected && project.Sequences.Count == 1 && project.Media.Single() == media,
        "Invalid nested source range was published or left partial sequences");
});

Check("Interchange admission checks native project counts and combined save document", () =>
{
    bool Rejected(Action action)
    {
        try { action(); return false; }
        catch (InvalidDataException) { return true; }
    }
    ProjectFileService.ValidateInterchangeCounts(128, 20000, 100000);
    Expect(Rejected(() => ProjectFileService.ValidateInterchangeCounts(129, 1, 1)) &&
        Rejected(() => ProjectFileService.ValidateInterchangeCounts(1, 20001, 1)) &&
        Rejected(() => ProjectFileService.ValidateInterchangeCounts(1, 1, 100001)),
        "Import exceeded native project limits");
    var path = Path.Combine(Path.GetTempPath(), "admission.crypticvideo");
    var project = new EditorProject();
    var staging = new EditorProject();
    var source = new MediaAsset { FilePath = Path.Combine(Path.GetTempPath(), "admission.mov"),
        HasVideo = true, DurationSeconds = 5, InterchangeOffline = true };
    staging.Media.Add(source);
    staging.ActiveSequence.Clips.Add(new TimelineClip { Name = "Edit", MediaId = source.Id,
        TrackIndex = 2, Duration = 2, SuppressEmbeddedAudio = true });
    var imported = ProjectFileService.Capture(staging, path, false, 310, 290);
    var ids = new HashSet<string> { source.Id };
    var current = ProjectFileService.Capture(project, path, false, 310, 290);
    ProjectFileService.ValidateInterchangeAdmission(current, imported, ids, new HashSet<string>());
    Expect(current.Media.Count == 1 && current.Sequences.Count == 2 && project.Sequences.Count == 1,
        "Admission modified the live project");
    var missing = ProjectFileService.Capture(project, path, false, 310, 290);
    Expect(Rejected(() => ProjectFileService.ValidateInterchangeAdmission(missing, imported,
        new HashSet<string>(), new HashSet<string>())), "Admission accepted dangling media references");
});

Check("Indexed link pairing handles repeated and mismatched source ranges", () =>
{
    var asset = new MediaAsset { FilePath = Path.Combine(Path.GetTempPath(), "pair.mov"),
        HasVideo = true, HasAudio = true, DurationSeconds = 100 };
    var root = new TimelineInterchangeService.StackPlan();
    var video = new TimelineInterchangeService.TrackPlan { Name = "V1", Duration = 2 };
    var audio = new TimelineInterchangeService.TrackPlan { Name = "A1", Duration = 2 };
    root.Video.Add(video); root.Audio.Add(audio);
    const int pairs = 10000;
    for (int i = 0; i < pairs; i++)
    {
        video.Items.Add(new("Picture", 0, 2, 1, asset.FilePath, null, 1, false, 0, null));
        audio.Items.Add(new("Sound", 0, 2, 1.005, asset.FilePath, null, 1, false, 0, null));
    }
    // Same record range but different source or playback speed cannot pair.
    video.Items.Add(new("Different source", 0, 2, 5, asset.FilePath, null, 1, false, 0, null));
    audio.Items.Add(new("Different speed", 0, 2, 5, asset.FilePath, null, 2, false, 0, null));
    var project = new EditorProject();
    project.Media.Add(asset);
    var output = TimelineInterchangeService.BuildSequences(project,
        new TimelineInterchangeService.ImportPlan { Root = root },
        new Dictionary<string, MediaAsset> { [asset.FilePath] = asset },
        SequenceSettings.Default, new List<string>());
    var groups = output.Clips.Where(c => !string.IsNullOrEmpty(c.LinkGroupId)).GroupBy(c => c.LinkGroupId).ToArray();
    Expect(groups.Length == pairs && groups.All(g => g.Count() == 2 && g.Count(c => c.IsAudio) == 1),
        "Indexed pairing duplicated or dropped a partner");
    Expect(output.Clips.Where(c => c.Name.StartsWith("Different")).All(c => string.IsNullOrEmpty(c.LinkGroupId)),
        "Mismatched retime was linked");
});

Check("All interchange exporters reject unresolved EDL origins in reachable nested sequences", () =>
{
    var project = new EditorProject();
    var root = project.ActiveSequence;
    var child = project.CreateSequence("Unresolved child");
    var source = new MediaAsset { FilePath = Path.Combine(Path.GetTempPath(), "unresolved.mov"),
        HasVideo = true, DurationSeconds = 3603, InterchangeOffline = true, InterchangeUnresolvedTimecode = true };
    project.Media.Add(source);
    child.Clips.Add(new TimelineClip { MediaId = source.Id, TrackIndex = 2, Start = 0,
        Duration = 2, SourceIn = 3601 });
    root.Clips.Add(new TimelineClip { SourceSequenceId = child.Id, TrackIndex = 2, Start = 0, Duration = 2 });
    foreach (var export in new Func<EditorProject, EditorSequence, InterchangeExport>[]
        { TimelineInterchangeService.ExportOtio, TimelineInterchangeService.ExportFcpxml,
          TimelineInterchangeService.ExportFcp7Xml, TimelineInterchangeService.ExportEdl })
    {
        bool blocked = false;
        try { export(project, root); }
        catch (InvalidDataException ex) { blocked = ex.Message.Contains("Relink"); }
        Expect(blocked, "An interchange exporter accepted unresolved absolute source timecode");
    }
    root.Clips.Clear();
    TimelineInterchangeService.ValidateExportSourceOrigins(project, root);
});

Check("FCPXML round-trip preserves rational frames, media components and markers", () =>
{
    var project = new EditorProject();
    var sequence = project.ActiveSequence;
    sequence.Settings = SequenceSettings.Default with
    {
        FrameRate = SequenceFrameRate.Fps29_97, DropFrame = true
    };
    var media = new MediaAsset
    {
        FilePath = Path.Combine(Path.GetTempPath(), "FCPXML # camera.mov"),
        DurationSeconds = 60, HasVideo = true, HasAudio = true, AudioStreamCount = 1
    };
    project.Media.Add(media);
    var rate = sequence.Settings.FrameRate;
    sequence.Clips.Add(new TimelineClip
    {
        Name = "Picture", MediaId = media.Id, TrackIndex = 2,
        Start = SequenceTimecode.SecondsAt(30, rate),
        Duration = SequenceTimecode.SecondsAt(90, rate),
        SourceIn = SequenceTimecode.SecondsAt(15, rate)
    });
    sequence.Markers.Add(new TimelineMarker("m1", SequenceTimecode.SecondsAt(42, rate), "Note"));
    var exported = TimelineInterchangeService.ExportFcpxml(project, sequence);
    var plan = TimelineInterchangeService.ParseFcpxml(exported.Text, Path.GetTempPath(),
        SequenceSettings.Default);
    Expect(plan.FrameRate == rate && plan.DropFrame, "FCPXML lost rational rate");
    var picture = plan.Root.Video.SelectMany(t => t.Items).Single();
    var sound = plan.Root.Audio.SelectMany(t => t.Items).Single();
    Expect(SequenceTimecode.FrameAt(picture.Start, rate) == 30 &&
        SequenceTimecode.FrameAt(picture.Duration, rate) == 90 &&
        SequenceTimecode.FrameAt(picture.SourceStart, rate) == 15 &&
        sound.Start == picture.Start, "FCPXML lost clip geometry");
    Expect(TimelineInterchangeService.MediaNeeds(plan).Single().Path == media.FilePath,
        "FCPXML lost encoded media path");
    Expect(plan.Root.Markers.Any(m => m.Name == "Note" &&
        SequenceTimecode.FrameAt(m.Time, rate) == 42), "FCPXML lost marker");
});

Check("FCPXML external connected clip coordinates and loss warnings", () =>
{
    var xml = """
        <fcpxml version="1.10"><resources>
          <format id="f" frameDuration="1/25s" width="1920" height="1080"/>
          <asset id="a" start="100s" duration="30s" hasVideo="1" hasAudio="1">
            <media-rep kind="original-media" src="source.mov"/>
          </asset>
        </resources><event><project name="External"><sequence format="f" tcStart="3600s">
          <spine><asset-clip ref="a" offset="3602s" start="104s" duration="8s">
            <asset-clip ref="a" lane="1" offset="106s" start="110s" duration="2s" srcEnable="video">
              <adjust-transform scale="1 2"/>
            </asset-clip><marker start="107s" value="Review"/>
          </asset-clip></spine>
        </sequence></project></event></fcpxml>
        """;
    var plan = TimelineInterchangeService.ParseFcpxml(xml, Path.GetTempPath(), SequenceSettings.Default);
    Expect(plan.Root.Video.Count == 2 && plan.Root.Audio.Count == 1, "FCPXML component routing");
    Expect(plan.Root.Video[1].Items.Single().Start == 4, "Connected clip offset");
    Expect(plan.Root.Markers.Single().Time == 5, "Source-relative marker offset");
    Expect(plan.Warnings.Count > 0, "Unsupported transform not reported");
});

Check("FCPXML static adjustments, linear time map and silent video", () =>
{
    var xml = """
        <fcpxml version="1.10"><resources>
          <format id="f" frameDuration="1/25s"/>
          <asset id="a" start="100s" duration="60s" hasVideo="1" hasAudio="1">
            <media-rep kind="original-media" src="take.mov"/>
          </asset>
        </resources><event><project name="Test"><sequence format="f"><spine>
          <asset-clip ref="a" start="104s" duration="4s" srcEnable="video">
            <timeMap><timept time="104s" value="110s" interp="linear"/>
            <timept time="108s" value="118s" interp="linear"/></timeMap>
            <adjust-transform position="25 -10" scale="1.5 1.5" rotation="-30"/>
            <adjust-blend amount="0.5"/>
          </asset-clip>
        </spine></sequence></project></event></fcpxml>
        """;
    var plan = TimelineInterchangeService.ParseFcpxml(xml, Path.GetTempPath(), SequenceSettings.Default);
    var item = plan.Root.Video.Single().Items.Single();
    Expect(item.Speed == 2 && item.SourceStart == 110 && item.Opacity == .5,
        "FCPXML adjustment or linear speed conversion");
    Expect(item.Zoom == 1.5 && item.Rotation == 30 && item.XHeightFraction == .25 && item.YHeightFraction == .1,
        "FCPXML transform coordinate conversion");
    Expect(item.SuppressEmbeddedAudio == true && plan.Root.Audio.Count == 0,
        "Video-only FCPXML must not restore embedded audio");
});

Check("FCPXML split edits, gap timing, default asset duration and channel safety", () =>
{
    var xml = """
        <fcpxml version="1.10"><resources>
          <format id="f" frameDuration="1/25s"/>
          <asset id="a" start="100s" duration="30s" hasVideo="1" hasAudio="1" audioChannels="2">
            <media-rep kind="original-media" src="take.mov"/>
          </asset>
          <asset id="b" start="0s" duration="2s" hasVideo="1" hasAudio="0" src="b.mov"/>
        </resources><event><project name="Test"><sequence format="f"><spine>
          <asset-clip ref="a" offset="5s" start="104s" duration="4s" audioStart="102s" audioDuration="8s">
            <adjust-blend amount="0.5" mode="0 (Normal)"/>
            <audio-channel-source srcCh="1,2"/>
          </asset-clip>
          <ref-clip ref="unknown" duration="6s"/>
          <asset-clip ref="b"/>
          <asset-clip ref="a" start="104s" duration="4s">
            <audio-channel-source srcCh="1" enabled="0"/>
            <audio-channel-source srcCh="2"/>
          </asset-clip>
        </spine></sequence></project></event></fcpxml>
        """;
    var plan = TimelineInterchangeService.ParseFcpxml(xml, Path.GetTempPath(), SequenceSettings.Default);
    var picture = plan.Root.Video.Single().Items;
    var sound = plan.Root.Audio.Single().Items.Single();
    Expect(picture.Count == 3 && picture[0].Opacity == .5 && picture[1].Start == 15 &&
        picture[1].Duration == 2 && picture[2].Start == 17, "FCPXML sequential gap or default duration");
    Expect(sound.Start == 3 && sound.SourceStart == 102 && sound.Duration == 8,
        "J/L audio edit lost independent source or record range");
    Expect(picture[2].SuppressEmbeddedAudio == true && plan.Warnings.Any(w => w.Contains("muted")),
        "Disabled channel selection restored excluded audio");
    var project = new EditorProject();
    var resolved = new Dictionary<string, MediaAsset>(StringComparer.OrdinalIgnoreCase);
    foreach (var need in TimelineInterchangeService.MediaNeeds(plan))
    {
        var media = new MediaAsset { FilePath = need.Path, DurationSeconds = need.RequiredSeconds,
            HasVideo = need.OnVideo, HasAudio = need.OnAudio, AudioStreamCount = need.OnAudio ? 1 : 0,
            AudioChannelCount = need.OnAudio ? 2 : 0 };
        project.Media.Add(media);
        resolved.Add(need.Path, media);
    }
    var sequence = TimelineInterchangeService.BuildSequences(project, plan, resolved,
        SequenceSettings.Default, new List<string>());
    Expect(sequence.Clips.Single(c => c.IsAudio).Start == 3 &&
        sequence.Clips.Single(c => c.IsAudio).SourceIn == 2, "Native split edit build");
});

Check("FCPXML multi-stream sources never restore unsupported audio", () =>
{
    var xml = """
        <fcpxml version="1.10"><resources><format id="f" frameDuration="1/25s"/>
        <asset id="a" start="0s" duration="10s" hasVideo="1" hasAudio="1" audioSources="2" audioChannels="2">
          <media-rep kind="original-media" src="multi.mov"/>
        </asset></resources><event><project><sequence format="f"><spine>
          <asset-clip ref="a" duration="3s"><audio-channel-source srcCh="1,2"/></asset-clip>
        </spine></sequence></project></event></fcpxml>
        """;
    var plan = TimelineInterchangeService.ParseFcpxml(xml, Path.GetTempPath(), SequenceSettings.Default);
    Expect(plan.Root.Video.Single().Items.Single().SuppressEmbeddedAudio == true &&
        plan.Root.Audio.Count == 0 && plan.Warnings.Any(w => w.Contains("multi-source")),
        "Declared multiple sources restored first-stream audio");
    var single = TimelineInterchangeService.ParseFcpxml(xml.Replace("audioSources=\"2\"", "audioSources=\"1\""),
        Path.GetTempPath(), SequenceSettings.Default);
    var need = TimelineInterchangeService.MediaNeeds(single).Single();
    Expect(single.Root.Audio.Single().Items.Single().SingleAudioStreamRequired &&
        need.Requirements!.Any(r => r.SingleAudioStreamRequired),
        "Single-stream constraint did not survive planning");
    var project = new EditorProject();
    var actual = new MediaAsset { FilePath = need.Path, HasVideo = true, HasAudio = true,
        AudioStreamCount = 2, DurationSeconds = 10 };
    project.Media.Add(actual);
    var warnings = new List<string>();
    var sequence = TimelineInterchangeService.BuildSequences(project, single,
        new Dictionary<string, MediaAsset> { [need.Path] = actual }, SequenceSettings.Default, warnings);
    Expect(sequence.Clips.Count == 1 && sequence.Clips[0].SuppressEmbeddedAudio &&
        warnings.Any(w => w.Contains("verified single audio stream")), "Probe disagreed with XML but audio was restored");
    var offline = new MediaAsset { FilePath = need.Path, HasVideo = true, HasAudio = true,
        AudioStreamCount = 1, DurationSeconds = 10, InterchangeOffline = true };
    project.Media.Add(offline);
    var replacement = MediaLibraryService.WithRelinkedFile(offline, actual);
    Expect(!MediaLibraryService.IsSuitableReplacement(offline, actual, 3) &&
        MediaSourceTransaction.Problem(project, offline, replacement) is not null,
        "Offline single-source constraint allowed a multiple-stream relink");
});

Check("FCPXML validates declared channels against the physical single audio stream", () =>
{
    var xml = """
        <fcpxml version="1.10"><resources><format id="f" frameDuration="1/25s"/>
          <asset id="a" duration="10s" hasVideo="1" hasAudio="1" audioSources="1" audioChannels="2" src="camera.mov"/>
        </resources><event><project><sequence format="f"><spine>
          <asset-clip ref="a" duration="3s"><audio-channel-source srcCh="1,2"/></asset-clip>
        </spine></sequence></project></event></fcpxml>
        """;
    var plan = TimelineInterchangeService.ParseFcpxml(xml, Path.GetTempPath(), SequenceSettings.Default);
    var need = TimelineInterchangeService.MediaNeeds(plan).Single();
    Expect(need.Requirements!.Any(r => r.RequiredAudioChannels == 2), "Channel constraint lost during planning");
    var reordered = TimelineInterchangeService.ParseFcpxml(xml.Replace("srcCh=\"1,2\"", "srcCh=\"2,1\""),
        Path.GetTempPath(), SequenceSettings.Default);
    Expect(reordered.Root.Audio.Count == 0 && reordered.Warnings.Any(w => w.Contains("muted")),
        "Reordered stereo channels were treated as native order");
    var components = TimelineInterchangeService.ParseFcpxml(xml.Replace("<audio-channel-source srcCh=\"1,2\"/>",
        "<audio-channel-source srcCh=\"1\"/><audio-channel-source srcCh=\"2\"/>"),
        Path.GetTempPath(), SequenceSettings.Default);
    Expect(components.Root.Audio.Count == 0, "Independent channel components were treated as one source");
    foreach (int? channels in new int?[] { 2, 6, null })
    {
        var project = new EditorProject();
        var source = new MediaAsset { FilePath = need.Path, DurationSeconds = 10, HasAudio = true, HasVideo = true,
            AudioStreamCount = 1, AudioChannelCount = channels };
        project.Media.Add(source);
        var warnings = new List<string>();
        var sequence = TimelineInterchangeService.BuildSequences(project, plan,
            new Dictionary<string, MediaAsset> { [need.Path] = source }, SequenceSettings.Default, warnings);
        Expect(sequence.Clips.Count(c => c.IsAudio) == (channels == 2 ? 1 : 0) &&
            sequence.Clips.Single(c => !c.IsAudio).SuppressEmbeddedAudio,
            "Physical channel mismatch restored wrong audio");
        if (channels != 2) Expect(warnings.Any(w => w.Contains("channel counts")), "Mismatch not reported");
    }
    var offline = new MediaAsset { FilePath = need.Path, DurationSeconds = 10, HasAudio = true, HasVideo = true,
        InterchangeOffline = true, AudioStreamCount = 1, AudioChannelCount = 2 };
    var wrong = new MediaAsset { FilePath = need.Path, DurationSeconds = 10, HasAudio = true, HasVideo = true,
        AudioStreamCount = 1, AudioChannelCount = 6 };
    var owner = new EditorProject();
    owner.Media.Add(offline);
    Expect(!MediaLibraryService.IsSuitableReplacement(offline, wrong, 3) &&
        MediaSourceTransaction.Problem(owner, offline, MediaLibraryService.WithRelinkedFile(offline, wrong)) is not null,
        "Channel requirement was lost on relink");
    var path = Path.Combine(Path.GetTempPath(), "channel-count.cvproj");
    var roundTrip = ProjectFileService.ToModel(ProjectFileService.Capture(owner, path, false, 310, 290), path);
    Expect(roundTrip.Media.Single().AudioChannelCount == 2 &&
        MediaLibraryService.Snapshot(offline).AudioChannelCount == 2, "Channel metadata was lost");
    bool conflict = false;
    try { offline.ExpandOfflineInterchange(10, true, true, true, 6); }
    catch (InvalidDataException) { conflict = true; }
    Expect(conflict, "Conflicting offline channel counts silently replaced prior requirements");
});

Check("Nested split audio ownership survives capture, preview and OTIO round trip", () =>
{
    var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
        var path = Path.Combine(directory, "nested.mov");
        File.WriteAllText(path, "capture fixture");
        var asset = new MediaAsset { FilePath = path, HasVideo = true, HasAudio = true,
            AudioStreamCount = 1, DurationSeconds = 10 };
        var child = new TimelineInterchangeService.StackPlan { Key = "child-audio" };
        var childVideo = new TimelineInterchangeService.TrackPlan { Duration = 6 };
        childVideo.Items.Add(new("Source", 0, 6, 0, path, null, 1, false, 0, null));
        child.Video.Add(childVideo);
        var root = new TimelineInterchangeService.StackPlan();
        var video = new TimelineInterchangeService.TrackPlan { Duration = 5 };
        var audio = new TimelineInterchangeService.TrackPlan { Duration = 6 };
        video.Items.Add(new("Picture", 1, 4, 1, null, child, 1, false, null, null));
        audio.Items.Add(new("Split sound", 0, 6, 0, null, child, 1, false, null, null));
        root.Video.Add(video); root.Audio.Add(audio);
        var project = new EditorProject();
        project.Media.Add(asset);
        var resolved = new Dictionary<string, MediaAsset> { [path] = asset };
        var output = TimelineInterchangeService.BuildSequences(project,
            new TimelineInterchangeService.ImportPlan { Root = root }, resolved,
            SequenceSettings.Default, new List<string>());
        Expect(output.Clips.Single(c => !c.IsAudio).SuppressEmbeddedAudio &&
            string.IsNullOrEmpty(output.Clips.Single(c => !c.IsAudio).LinkGroupId),
            "Unpaired nested picture retained duplicate audio");
        project.SelectSequence(output.Id);
        var render = TimelineRenderService.Capture(project);
        Expect(!render.Clips.Single(c => !c.IsAudio).HasAudio &&
            TimelinePreviewGraph.ForAudio(render).Clips.Count == 1,
            "Preview or render captured duplicate nested audio");
        var exported = TimelineInterchangeService.ExportOtio(project, output);
        var parsed = TimelineInterchangeService.ParseOtio(exported.Text, directory);
        var reopened = new EditorProject();
        reopened.Media.Add(asset);
        var imported = TimelineInterchangeService.BuildSequences(reopened, parsed, resolved,
            SequenceSettings.Default, new List<string>());
        Expect(imported.Clips.Count == 2 && imported.Clips.Single(c => !c.IsAudio).SuppressEmbeddedAudio,
            "Nested split audio ownership was lost on round trip");
        output.Clips.Remove(output.Clips.Single(c => c.IsAudio));
        output.Clips.Single().SuppressEmbeddedAudio = false;
        var embedded = TimelineInterchangeService.ParseOtio(
            TimelineInterchangeService.ExportOtio(project, output).Text, directory);
        Expect(embedded.Root.Audio.SelectMany(t => t.Items).Count() == 1,
            "Unlinked nested embedded soundtrack was not exported");
        video.Items.Add(new("Unrelated later picture", 10, 3, 0, null, child, 1, false, null, null));
        video.Duration = 13;
        var separate = new EditorProject();
        separate.Media.Add(asset);
        var separateResult = TimelineInterchangeService.BuildSequences(separate,
            new TimelineInterchangeService.ImportPlan { Root = root }, resolved,
            SequenceSettings.Default, new List<string>());
        Expect(separateResult.Clips.Single(c => c.Name == "Picture").SuppressEmbeddedAudio &&
            !separateResult.Clips.Single(c => c.Name == "Unrelated later picture").SuppressEmbeddedAudio,
            "Separate audio silenced a nonoverlapping instance of the same child");
    }
    finally { Directory.Delete(directory, recursive: true); }
});

Check("FCPXML implicit transition keeps the following edit at the overlap", () =>
{
    var xml = """
        <fcpxml version="1.10"><resources><format id="f" frameDuration="1/25s"/>
        <asset id="a" start="0s" duration="20s" hasVideo="1" src="a.mov"/></resources>
        <event><project name="Overlap"><sequence format="f"><spine>
        <asset-clip ref="a" duration="5s"/><transition duration="2s"/>
        <asset-clip ref="a" start="5s" duration="5s"/>
        <asset-clip ref="a" start="10s" duration="2s"/>
        </spine></sequence></project></event></fcpxml>
        """;
    var plan = TimelineInterchangeService.ParseFcpxml(xml, Path.GetTempPath(), SequenceSettings.Default);
    var items = plan.Root.Video.Single().Items;
    Expect(items.Count == 3 && items[1].Start == 3 && items[2].Start == 8 &&
        plan.Warnings.Any(w => w.Contains("transition")), "Implicit overlap changed record timing");
});

Check("EDL source timecode requirements are relative to resolved media", () =>
{
    var path = Path.Combine(Path.GetTempPath(), "tc.mov");
    var edl = "TITLE: Source TC\nFCM: NON-DROP FRAME\n" +
        "001 AX V C 01:00:01:00 01:00:03:00 00:00:00:00 00:00:02:00\n" +
        "* SOURCE FILE: " + path + "\n";
    var settings = SequenceSettings.Default with { FrameRate = SequenceFrameRate.Fps25 };
    var plan = TimelineInterchangeService.ParseEdl(edl, Path.GetTempPath(), settings);
    var need = TimelineInterchangeService.MediaNeeds(plan).Single();
    var asset = new MediaAsset { FilePath = path, DurationSeconds = 10, HasVideo = true,
        SourceTimecode = "01:00:00:00", NominalFramesPerSecond = 25 };
    Expect(TimelineInterchangeService.CoversMediaNeed(asset, need, settings.FrameRate),
        "Absolute EDL timecode incorrectly treated as required file duration");
    var project = new EditorProject();
    project.Media.Add(asset);
    var seq = TimelineInterchangeService.BuildSequences(project, plan,
        new Dictionary<string, MediaAsset> { [need.Path] = asset }, settings, new List<string>());
    Expect(seq.Clips.Single().SourceIn == 1 && seq.Clips.Single().Duration == 2,
        "EDL conform coverage disagrees with sequence builder");
});

Check("AAF collections preserve every composition and distinct offline sources", () =>
{
    var timeline = """
        {"OTIO_SCHEMA":"Timeline.1","name":"Composition","tracks":{"OTIO_SCHEMA":"Stack.1","children":[
          {"OTIO_SCHEMA":"Track.1","kind":"Video","children":[
            {"OTIO_SCHEMA":"Clip.1","name":"Camera","source_range":{"start_time":{"value":25,"rate":25},"duration":{"value":50,"rate":25}},
             "media_reference":{"OTIO_SCHEMA":"MissingReference.1","name":"Camera","metadata":{"AAF":{"MobID":"SOURCE-ID"}}}}
          ]}
        ]}}
        """;
    var json = "{\"OTIO_SCHEMA\":\"SerializableCollection.1\",\"children\":[" +
        timeline.Replace("Composition", "First") + "," +
        timeline.Replace("Composition", "Second").Replace("SOURCE-ID", "SOURCE-ID-2") + "]}";
    var plans = TimelineInterchangeService.ParseOtioCompositions(json, Path.GetTempPath(),
        preserveAafOffline: true, sourceDocument: "fixture.aaf");
    Expect(plans.Count == 2 && plans[0].Name == "First" && plans[1].Name == "Second",
        "AAF collection discarded a composition");
    var needs = plans.SelectMany(TimelineInterchangeService.MediaNeeds).ToArray();
    Expect(needs.Length == 2 && needs[0].Path != needs[1].Path &&
        needs.All(n => n.RequiredSeconds == 3 && n.OfflineIdentity!.Contains("MobID")),
        "AAF missing locator lost source identity or required range");
    Expect(TimelineInterchangeService.ParseOtio(json, Path.GetTempPath()).Warnings.Any(w => w.Contains("compositions")),
        "Legacy single-plan entry silently omitted compositions");
});

Check("Interchange placeholder persists after the source file reappears and resolves EDL origin on relink", () =>
{
    var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
        var path = Path.Combine(directory, "camera.mov");
        var projectPath = Path.Combine(directory, "project.cvproj");
        var project = new EditorProject();
        project.ActiveSequence.Settings = SequenceSettings.Default with { FrameRate = SequenceFrameRate.Fps25 };
        var source = new MediaAsset
        {
            FilePath = path, HasVideo = true, DurationSeconds = 3603,
            NominalFramesPerSecond = 25, InterchangeOffline = true,
            InterchangeUnresolvedTimecode = true, InterchangeIdentity = "EDL camera"
        };
        project.Media.Add(source);
        project.ActiveSequence.Clips.Add(new TimelineClip
        {
            Name = "Edit", MediaId = source.Id, TrackIndex = 2, Start = 4, Duration = 2,
            SourceIn = 3601, SuppressEmbeddedAudio = true
        });
        File.WriteAllText(path, "source fixture");
        Expect(source.IsMissing, "File existence promoted provisional metadata");
        var snapshot = MediaLibraryService.Snapshot(source);
        Expect(snapshot.IsMissing && snapshot.InterchangeUnresolvedTimecode &&
            snapshot.InterchangeIdentity == source.InterchangeIdentity,
            "Background snapshot promoted provisional media");
        var reopened = ProjectFileService.ToModel(ProjectFileService.Capture(project, projectPath, false, 300, 300), projectPath);
        var offline = reopened.Media.Single();
        Expect(offline.IsMissing && offline.InterchangeUnresolvedTimecode &&
            offline.InterchangeIdentity == "EDL camera", "Project round-trip lost placeholder state");
        var probe = new MediaAsset
        {
            FilePath = path, HasVideo = true, HasAudio = true, DurationSeconds = 10,
            NominalFramesPerSecond = 50, SourceTimecode = "01:00:00:00"
        };
        var target = MediaLibraryService.WithRelinkedFile(offline, probe);
        Expect(!target.IsMissing && !target.InterchangeUnresolvedTimecode &&
            target.Id == offline.Id && target.InterchangeIdentity == offline.InterchangeIdentity,
            "Verified relink did not clear provisional state or preserve identity");
        Expect(MediaLibraryService.IsSuitableReplacement(offline, probe, 3603, strictDuration: true) &&
            TimelineInterchangeService.TryRelinkOrigin(offline, target, out var offset) && offset == 3600 &&
            MediaSourceTransaction.Problem(reopened, offline, target) is null,
            "Deferred source timecode rejected a valid short recording");
        var clip = reopened.ActiveSequence.Clips.Single();
        clip.SourceIn = 3599;
        Expect(MediaSourceTransaction.Problem(reopened, offline, target) is not null,
            "Relink accepted a source range before the actual timecode origin");
        clip.SourceIn = 3601;
        Expect(TimelineInterchangeService.UniquePathMatch(new[] { source }) == source,
            "Unique direct path match rejected");
        bool ambiguous = false;
        try { TimelineInterchangeService.UniquePathMatch(new[] { source, target }); }
        catch (InvalidDataException) { ambiguous = true; }
        Expect(ambiguous, "Direct path ambiguity was silently resolved");
    }
    finally { Directory.Delete(directory, recursive: true); }
});

Check("Interchange source identity validation checks all declared origins", () =>
{
    var rate = SequenceFrameRate.Fps25;
    var path = Path.Combine(Path.GetTempPath(), "tc.mov");
    var need = new TimelineInterchangeService.MediaNeed(path, true, false, 10, 3600,
        Requirements: new[] { new TimelineInterchangeService.SourceRequirement(3601, 2, 1, false, 3600, rate) });
    var good = new MediaAsset { FilePath = path, HasVideo = true, DurationSeconds = 10,
        NominalFramesPerSecond = 50, SourceTimecode = "01:00:00:00" };
    var wrong = new MediaAsset { FilePath = path, HasVideo = true, DurationSeconds = 10,
        NominalFramesPerSecond = 50, SourceTimecode = "02:00:00:00" };
    var missingTag = new MediaAsset { FilePath = path, HasVideo = true, DurationSeconds = 10 };
    Expect(TimelineInterchangeService.CoversMediaNeed(good, need, rate) &&
        !TimelineInterchangeService.CoversMediaNeed(wrong, need, rate) &&
        !TimelineInterchangeService.CoversMediaNeed(missingTag, need, rate),
        "Same path and length bypassed source identity");
    var conflicting = need with { SourceTimecodeSeconds = null, Requirements = new[] {
        new TimelineInterchangeService.SourceRequirement(3601, 2, 1, false, 3600, rate),
        new TimelineInterchangeService.SourceRequirement(7201, 2, 1, false, 7200, rate) } };
    Expect(TimelineInterchangeService.HasConflictingDeclaredOrigins(conflicting, rate) &&
        !TimelineInterchangeService.CoversMediaNeed(good, conflicting, rate),
        "Aggregation hid conflicting source origins");
    var fileRelative = need with { SourceTimecodeSeconds = 0, Requirements = new[] {
        new TimelineInterchangeService.SourceRequirement(1, 2, 1, false, 0, rate) } };
    Expect(TimelineInterchangeService.CoversMediaNeed(good, fileRelative, rate),
        "File-relative source was mistaken for a physical zero timecode");
});

Check("Picture-only interchange intent survives discovery of embedded audio", () =>
{
    var settings = SequenceSettings.Default with { FrameRate = SequenceFrameRate.Fps25 };
    var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "take.mov");
    var edl = "TITLE: Picture\nFCM: NON-DROP FRAME\n" +
        "001 AX V C 00:00:01:00 00:00:03:00 00:00:00:00 00:00:02:00\n" +
        "* SOURCE FILE: " + path + "\n";
    var plan = TimelineInterchangeService.ParseEdl(edl, Path.GetTempPath(), settings);
    var need = TimelineInterchangeService.MediaNeeds(plan).Single();
    var offline = new MediaAsset { FilePath = need.Path, HasVideo = true, DurationSeconds = 10,
        InterchangeOffline = true, InterchangeUnresolvedTimecode = true };
    var online = new MediaAsset { Id = offline.Id, FilePath = need.Path, HasVideo = true,
        HasAudio = true, DurationSeconds = 10 };
    var project = new EditorProject();
    project.Media.Add(offline);
    var seq = TimelineInterchangeService.BuildSequences(project, plan,
        new Dictionary<string, MediaAsset> { [need.Path] = offline }, settings, new List<string>());
    var picture = seq.Clips.Single();
    Expect(picture.SuppressEmbeddedAudio, "Picture-only EDL forgot its silence");
    Expect(MediaSourceTransaction.RequiresEmbeddedAudioProtection(offline, online),
        "Relink failed to identify new embedded audio");
    Expect(!MediaSourceTransaction.NeedsEmbeddedAudioSuppression(picture, offline, online),
        "Already protected clip must not need a mutation");
    picture.SuppressEmbeddedAudio = false;
    Expect(MediaSourceTransaction.NeedsEmbeddedAudioSuppression(picture, offline, online),
        "Legacy unsuppressed picture clip not protected on relink");
    seq.LockedTracks[picture.TrackIndex] = true;
    Expect(MediaSourceTransaction.Problem(project, offline, online) is not null,
        "Relink allowed a silent change to locked picture audio intent");
});

Check("Native source timecode and expanded offline media preserve identity", () =>
{
    var media = new MediaAsset
    {
        FilePath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "take.mov"),
        SourceTimecode = "01:00:00:40", NominalFramesPerSecond = 50, DurationSeconds = 10,
        HasVideo = true, Notes = "Keep annotation"
    };
    var rate = SequenceFrameRate.Fps25;
    Expect(TimelineInterchangeService.SourceTimecodeFrames(media,
        SequenceSettings.Default with { FrameRate = rate }) == 90020,
        "Source timecode interpreted in record rate");
    var need = new TimelineInterchangeService.MediaNeed(media.FilePath, true, true, 30);
    Expect(!TimelineInterchangeService.CoversMediaNeed(media, need, rate),
        "Short offline asset accepted");
    var copy = media.ExpandOfflineInterchange(30, true, true);
    Expect(copy.Id == media.Id && copy.Notes == media.Notes && copy.SourceTimecode == media.SourceTimecode &&
        copy.HasAudio && copy.DurationSeconds == 30 && media.DurationSeconds == 10 &&
        TimelineInterchangeService.CoversMediaNeed(copy, need, rate),
        "Offline expansion mutated original or lost identity");
});

Check("FCP7 mixed source and sequence frame rates", () =>
{
    var xml = """
        <xmeml version="5"><sequence><rate><timebase>25</timebase><ntsc>FALSE</ntsc></rate>
        <media><video><track><clipitem><name>50 fps source</name>
        <start>25</start><end>75</end><in>100</in><out>200</out>
        <rate><timebase>50</timebase><ntsc>FALSE</ntsc></rate>
        <file><pathurl>camera.mov</pathurl></file>
        </clipitem></track></video></media></sequence></xmeml>
        """;
    var plan = TimelineInterchangeService.ParseFcp7Xml(xml, Path.GetTempPath(), SequenceSettings.Default);
    var item = plan.Root.Video.Single().Items.Single();
    Expect(item.Start == 1 && item.Duration == 2 && item.SourceStart == 2 && item.Speed == 1,
        "FCP7 mixed rate source range interpreted in record frames");
});

Check("Offline conform refuses ambiguous or insufficient media", () =>
{
    var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
        var path = Path.Combine(root, "cam.mov");
        File.WriteAllText(path, "placeholder");
        var asset = new MediaAsset { FilePath = path, HasVideo = true, HasAudio = true,
            DurationSeconds = 30, SourceTimecode = "01:00:00:00" };
        var need = new TimelineInterchangeService.MediaNeed("missing/cam.mov", true, true, 20, 3600);
        var found = TimelineInterchangeService.FindConformCandidate(need, new[] { asset },
            SequenceFrameRate.Fps25, out var ambiguous);
        Expect(found == asset && !ambiguous, "Unique conform not found");
        Expect(TimelineInterchangeService.FindConformCandidate(need, new[] { asset, asset },
            SequenceFrameRate.Fps25, out ambiguous) is null && ambiguous, "Ambiguous conform accepted");
        Expect(TimelineInterchangeService.FindConformCandidate(need with { RequiredSeconds = 40 },
            new[] { asset }, SequenceFrameRate.Fps25, out _) is null, "Short media accepted");
        Expect(!AafInterchangeBridge.IsAaf(path), "Text incorrectly recognized as binary AAF");
    }
    finally { Directory.Delete(root, recursive: true); }
});

Check("Portable cuts round-trip at every standard frame rate", () =>
{
    foreach (var rate in SequenceFrameRate.Standard)
    {
        var project = new EditorProject();
        var sequence = project.ActiveSequence;
        sequence.Settings = SequenceSettings.Default with { FrameRate = rate, DropFrame = rate.SupportsDropFrame };
        var asset = new MediaAsset
        {
            FilePath = Path.Combine(Path.GetTempPath(), "portable camera #1.mov"),
            DurationSeconds = 1000, HasVideo = true
        };
        project.Media.Add(asset);
        sequence.Clips.Add(new TimelineClip
        {
            Name = "Cut", TrackIndex = sequence.VideoTrackCount - 1, MediaId = asset.Id,
            Start = SequenceTimecode.SecondsAt(10003, rate),
            Duration = SequenceTimecode.SecondsAt(101, rate),
            SourceIn = SequenceTimecode.SecondsAt(7001, rate)
        });
        var xml = TimelineInterchangeService.ExportFcp7Xml(project, sequence);
        var fcp = TimelineInterchangeService.ExportFcpxml(project, sequence);
        var otio = TimelineInterchangeService.ExportOtio(project, sequence);
        var edl = TimelineInterchangeService.ExportEdl(project, sequence);
        var plans = new[] {
            TimelineInterchangeService.ParseFcp7Xml(xml.Text, Path.GetTempPath(), SequenceSettings.Default),
            TimelineInterchangeService.ParseFcpxml(fcp.Text, Path.GetTempPath(), SequenceSettings.Default),
            TimelineInterchangeService.ParseOtio(otio.Text, Path.GetTempPath()),
            TimelineInterchangeService.ParseEdl(edl.Text, Path.GetTempPath(), SequenceSettings.Default)
        };
        for (int i = 0; i < plans.Length; i++)
        {
            var plan = plans[i];
            var clip = plan.Root.Video.SelectMany(t => t.Items).Single();
            Expect(plan.FrameRate == rate, $"Format {i} lost frame rate {rate}");
            // EDL deliberately rebases the first record event to zero.
            Expect(SequenceTimecode.FrameAt(clip.Start, rate) == (i == 3 ? 0 : 10003) &&
                SequenceTimecode.FrameAt(clip.Duration, rate) == 101 &&
                SequenceTimecode.FrameAt(clip.SourceStart, rate) == 7001,
                $"Format {i} drifted at {rate}");
        }
    }
});

Check("FCP7 XML round-trip retains rational fps, tracks and dissolves", () =>
{
    var project = new EditorProject();
    var sequence = project.ActiveSequence;
    sequence.Name = "XML edit test";
    sequence.Settings = SequenceSettings.Default with
    {
        FrameRate = SequenceFrameRate.Fps29_97, DropFrame = true
    };
    var media = new MediaAsset
    {
        FilePath = Path.Combine(Path.GetTempPath(), "FCP7 #camera.mov"),
        DurationSeconds = 40, HasVideo = true, HasAudio = true
    };
    project.Media.Add(media);
    sequence.Clips.Add(new TimelineClip
    {
        Name = "First", MediaId = media.Id, TrackIndex = 2,
        Start = 0, Duration = SequenceTimecode.SecondsAt(120, sequence.Settings.FrameRate),
        SourceIn = 0
    });
    sequence.Clips.Add(new TimelineClip
    {
        Name = "Second", MediaId = media.Id, TrackIndex = 2,
        Start = SequenceTimecode.SecondsAt(105, sequence.Settings.FrameRate),
        Duration = SequenceTimecode.SecondsAt(120, sequence.Settings.FrameRate),
        SourceIn = 7, VideoTransition = VideoTransitionKind.Dissolve,
        VideoFadeIn = SequenceTimecode.SecondsAt(15, sequence.Settings.FrameRate)
    });
    sequence.Markers.Add(new TimelineMarker("m-1", 1, "Producer note"));
    var exported = TimelineInterchangeService.ExportFcp7Xml(project, sequence);
    Expect(exported.Text.Contains("<xmeml version=\"5\">") &&
           exported.Text.Contains("<transitionitem>"),
        "FCP7 XML export missing expected constructs");
    var plan = TimelineInterchangeService.ParseFcp7Xml(
        exported.Text, Path.GetTempPath(), SequenceSettings.Default);
    Expect(plan.FrameRate == SequenceFrameRate.Fps29_97 && plan.DropFrame,
        "FCP7 XML did not preserve 29.97 DF settings");
    Expect(plan.Root.Video.Sum(t => t.Items.Count) == 2,
        "FCP7 XML dropped a video clip");
    Expect(plan.Root.Video.SelectMany(t => t.Items).Any(c =>
        c.VideoTransition == VideoTransitionKind.Dissolve &&
        c.VideoFadeIn > .4), "FCP7 XML did not restore dissolve");
    Expect(plan.Root.Markers.Any(m => m.Name == "Producer note"),
        "FCP7 XML dropped a sequence marker");
    Expect(TimelineInterchangeService.MediaNeeds(plan).Count == 1,
        "FCP7 XML failed to deduplicate media references");
});

Check("external FCP7 xmeml DOCTYPE and file ID references are supported", () =>
{
    var path = Path.Combine(Path.GetTempPath(), "FCP7 cut.mov");
    var url = TimelineInterchangeService.FileUrl(path);
    var xml = "<?xml version=\"1.0\"?><!DOCTYPE xmeml><xmeml version=\"5\">" +
        "<sequence><name>External editor</name>" +
        "<rate><timebase>25</timebase><ntsc>FALSE</ntsc></rate>" +
        "<media><video><track><clipitem><name>Shot A</name>" +
        "<start>0</start><end>25</end><in>0</in><out>25</out>" +
        "<file id=\"m1\"><pathurl>" + url + "</pathurl></file>" +
        "<filter><effect><effectid>unknown-grade</effectid></effect></filter>" +
        "</clipitem><clipitem><name>Shot B</name>" +
        "<start>25</start><end>50</end><in>25</in><out>50</out>" +
        "<file id=\"m1\"/></clipitem></track></video></media>" +
        "</sequence></xmeml>";
    var plan = TimelineInterchangeService.ParseFcp7Xml(
        xml, Path.GetTempPath(), SequenceSettings.Default);
    Expect(plan.Root.Video.Single().Items.Count == 2,
        "external XML media ID reference was not resolved");
    Expect(plan.Warnings.Any(w => w.Contains("filter", StringComparison.OrdinalIgnoreCase)),
        "external XML unsupported filter was not reported");
    Expect(plan.Root.Video.Single().Items.All(item => item.MediaPath == path),
        "external XML used the wrong media path");
});

Check("EDL paired dissolve validates outgoing source identity and handle range", () =>
{
    var settings = SequenceSettings.Default with { FrameRate = SequenceFrameRate.Fps25 };
    var edl = """
        TITLE: Explicit outgoing
        FCM: NON-DROP FRAME
        001 AX V C 00:00:00:00 00:00:04:00 00:00:00:00 00:00:04:00
        * SOURCE FILE: prior.mov
        002 BX V C 00:00:04:00 00:00:04:00 00:00:04:00 00:00:04:00
        002 CX V D 025 00:00:01:00 00:00:05:00 00:00:04:00 00:00:08:00
        * FROM FILE: outgoing.mov
        * TO FILE: incoming.mov
        """;
    var plan = TimelineInterchangeService.ParseEdl(edl, Path.GetTempPath(), settings);
    var items = plan.Root.Video.Single().Items;
    Expect(items.Count == 3 && items[0].Duration == 4 &&
        Path.GetFileName(items[1].MediaPath) == "outgoing.mov" && items[1].SourceStart == 4 &&
        items[1].Start == 4 && items[1].Duration == 1 &&
        Path.GetFileName(items[2].MediaPath) == "incoming.mov",
        "Dissolve extended unrelated footage or confused FROM and TO paths");
    var matching = TimelineInterchangeService.ParseEdl(edl.Replace("prior.mov", "outgoing.mov"),
        Path.GetTempPath(), settings);
    Expect(matching.Root.Video.Single().Items.Count == 2 &&
        matching.Root.Video.Single().Items[0].Duration == 5, "Matching outgoing handle was not extended");
    var discontinuous = TimelineInterchangeService.ParseEdl(edl.Replace("prior.mov", "outgoing.mov")
        .Replace("002 BX V C 00:00:04:00 00:00:04:00", "002 BX V C 00:00:06:00 00:00:06:00"),
        Path.GetTempPath(), settings);
    Expect(discontinuous.Root.Video.Single().Items.Count == 3 &&
        discontinuous.Root.Video.Single().Items[0].Duration == 4,
        "Matching path but different source endpoint was extended");
    var missing = TimelineInterchangeService.ParseEdl(edl.Replace("* FROM FILE: outgoing.mov", ""),
        Path.GetTempPath(), settings);
    Expect(missing.Root.Video.Single().Items.Count == 2 &&
        missing.Root.Video.Single().Items[1].VideoTransition == VideoTransitionKind.None &&
        missing.Warnings.Any(w => w.Contains("outgoing handle")), "Unknown outgoing source was guessed");
    var need = TimelineInterchangeService.MediaNeeds(matching).Single(n => Path.GetFileName(n.Path) == "outgoing.mov");
    var shortFile = new MediaAsset { FilePath = need.Path, DurationSeconds = 4, HasVideo = true };
    Expect(!TimelineInterchangeService.CoversMediaNeed(shortFile, need, settings.FrameRate),
        "Source coverage ignored the outgoing handle");
    var project = new EditorProject();
    var sources = TimelineInterchangeService.MediaNeeds(matching).ToDictionary(n => n.Path, n =>
        new MediaAsset { FilePath = n.Path, DurationSeconds = Path.GetFileName(n.Path) == "outgoing.mov" ? 4 : 10, HasVideo = true });
    bool rejected = false;
    try { TimelineInterchangeService.BuildSequences(project, matching, sources, settings, new List<string>()); }
    catch (InvalidDataException) { rejected = true; }
    Expect(rejected && project.Sequences.Count == 1, "Builder shortened a required dissolve handle or leaked a partial sequence");
});

Check("CMX3600 dissolve EDL round-trip preserves media and record timing", () =>
{
    var project = new EditorProject();
    var sequence = project.ActiveSequence;
    sequence.Name = "CMX cut";
    sequence.Settings = SequenceSettings.Default with
    {
        FrameRate = SequenceFrameRate.Fps25
    };
    var media = new MediaAsset
    {
        FilePath = Path.Combine(Path.GetTempPath(), "EDL source.mov"),
        HasVideo = true, HasAudio = true, DurationSeconds = 30
    };
    project.Media.Add(media);
    sequence.Clips.Add(new TimelineClip
    {
        Name = "Take 1", MediaId = media.Id, TrackIndex = 2,
        Start = 0, Duration = 4, SourceIn = 2
    });
    sequence.Clips.Add(new TimelineClip
    {
        Name = "Take 2", MediaId = media.Id, TrackIndex = 2,
        Start = 3, Duration = 4, SourceIn = 7,
        VideoTransition = VideoTransitionKind.Dissolve, VideoFadeIn = 1
    });
    var exported = TimelineInterchangeService.ExportEdl(project, sequence);
    Expect(exported.EventCount == 2 && exported.Text.Contains("D 025"),
        "CMX3600 did not emit the dissolve event");
    var plan = TimelineInterchangeService.ParseEdl(exported.Text,
        Path.GetTempPath(), sequence.Settings);
    Expect(plan.Root.Video.Single().Items.Count == 2,
        "EDL import lost one of the video events");
    Expect(plan.Root.Video.Single().Items.Any(c =>
        c.VideoTransition == VideoTransitionKind.Dissolve &&
        Math.Abs(c.VideoFadeIn - 1) < 1e-6),
        "EDL import lost dissolve duration");
    Expect(plan.Root.Audio.Single().Items.Count == 2,
        "B-channel events did not retain their embedded audio");
    Near(plan.Root.Video.Single().Items[1].Start, 3,
        "EDL rebase changed record time");
});

Check("interchange rejects missing paths and reports unsupported effects", () =>
{
    var badEdl = "TITLE: Missing reel\\nFCM: NON-DROP FRAME\\n" +
        "001  AX       V     C        " +
        "00:00:00:00 00:00:01:00 01:00:00:00 01:00:01:00\\n";
    var rejected = false;
    try
    {
        TimelineInterchangeService.ParseEdl(badEdl,
            Path.GetTempPath(), SequenceSettings.Default);
    }
    catch (InvalidDataException) { rejected = true; }
    Expect(rejected, "EDL silently invented a source path from AX reel");
    var project = new EditorProject();
    var clip = new TimelineClip
    {
        Name = "Graded", TrackIndex = 2, Duration = 2,
        RotationDegrees = 45, Grade = new ColorGrade(Exposure: 1)
    };
    clip.SetKeyframe(ClipKeyframeProperty.Zoom, 1, 2);
    project.ActiveSequence.Clips.Add(clip);
    var exported = TimelineInterchangeService.ExportOtio(
        project, project.ActiveSequence);
    Expect(exported.Warnings.Any(w => w.Contains("keyframes")),
        "interchange failed to warn about keyframe loss");
    Expect(exported.Warnings.Any(w => w.Contains("colour")),
        "interchange failed to warn about grade loss");
    var rejectedXml = false;
    try
    {
        TimelineInterchangeService.ParseFcp7Xml(
            "<fcpxml version=\"1.10\"></fcpxml>", null,
            SequenceSettings.Default);
    }
    catch (InvalidDataException) { rejectedXml = true; }
    Expect(rejectedXml,
        "FCPXML silently misread as legacy FCP7 xmeml");
});

Check("punch overwrite preserves audio either side and unrelated lanes", () =>
{
    var project = new EditorProject();
    var track = project.FirstAudioTrack;
    var otherTrack = track + 1;
    var original = new TimelineClip
    {
        Name = "Existing dialogue", TrackIndex = track, IsAudio = true,
        Start = 0, SourceIn = 5, Duration = 10, VolumeDb = -4
    };
    var other = new TimelineClip
    {
        Name = "Music", TrackIndex = otherTrack, IsAudio = true,
        Start = 0, SourceIn = 3, Duration = 10
    };
    project.Clips.Add(original);
    project.Clips.Add(other);
    project.LockedTracks[otherTrack] = true;
    var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".wav");
    File.WriteAllBytes(file, new byte[] { 0 });
    try
    {
        var take = new MediaAsset { FilePath = file, HasAudio = true,
            DurationSeconds = 5 };
        var inserted = VoiceoverPunchEditing.PlaceTake(project, take,
            project.Tracks[track].Id, 3, 1, 2, true);
        Expect(inserted.Count == 1, "punch insert returned wrong clip count");
        var punched = inserted.Single();
        Near(punched.Start, 3, "punch start");
        Near(punched.SourceIn, 1, "capture preroll source trim");
        Near(punched.Duration, 2, "punch duration");
        var remaining = project.Clips.Where(x =>
            x.TrackIndex == track && x.Id != punched.Id)
            .OrderBy(x => x.Start).ToArray();
        Expect(remaining.Length == 2, "outer dialogue clips were not retained");
        Near(remaining[0].Start, 0, "left clip start");
        Near(remaining[0].Duration, 3, "left clip trim");
        Near(remaining[0].SourceIn, 5, "left source mapping");
        Near(remaining[1].Start, 5, "right clip start");
        Near(remaining[1].SourceIn, 10, "right source mapping");
        Expect(remaining.All(c => c.VolumeDb == -4),
            "clip-level gain was lost during punch split");
        Expect(project.Clips.Contains(other) && other.Start == 0,
            "unrelated locked track was changed");
    }
    finally { File.Delete(file); }
});

Check("layered voiceover leaves existing audio untouched", () =>
{
    var project = new EditorProject();
    var track = project.FirstAudioTrack;
    var original = new TimelineClip
    {
        TrackIndex = track, IsAudio = true, Duration = 8, SourceIn = 2
    };
    project.Clips.Add(original);
    var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".wav");
    File.WriteAllBytes(file, new byte[] { 0 });
    try
    {
        var take = new MediaAsset { FilePath = file, HasAudio = true,
            DurationSeconds = 8 };
        var layer = VoiceoverPunchEditing.PlaceTake(project, take,
            project.Tracks[track].Id, 2, 0.5, 3, false);
        Expect(layer.Count == 1 && project.Clips.Contains(original),
            "layering removed source clips");
        Near(layer.Single().Start, 2, "layered start");
        Near(layer.Single().SourceIn, 0.5, "layered preroll");
    }
    finally { File.Delete(file); }
});

Check("voiceover rejects locked tracks and truncated take ranges", () =>
{
    var project = new EditorProject();
    var track = project.FirstAudioTrack;
    var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".wav");
    File.WriteAllBytes(file, new byte[] { 0 });
    try
    {
        var take = new MediaAsset { FilePath = file, HasAudio = true,
            DurationSeconds = 1 };
        project.LockedTracks[track] = true;
        var blocked = false;
        try
        {
            VoiceoverPunchEditing.PlaceTake(project, take,
                project.Tracks[track].Id, 0, 0, .5, true);
        }
        catch (InvalidOperationException) { blocked = true; }
        Expect(blocked, "locked destination accepted recording");
        project.LockedTracks[track] = false;
        blocked = false;
        try
        {
            VoiceoverPunchEditing.PlaceTake(project, take,
                project.Tracks[track].Id, 0, .75, .5, false);
        }
        catch (InvalidOperationException) { blocked = true; }
        Expect(blocked, "range extended beyond recorded samples");
    }
    finally { File.Delete(file); }
});

Console.WriteLine($"Playback/GPU-first/inspector/interchange/voiceover checks: {passed}/{total} passed.");
if (passed != total) Environment.ExitCode = 1;

// Optional full streaming graph test: FFmpeg + simulated latent VST chains,
 // no vendor plug-in or sound device required.
if (args.Length > 0 && args[0] == "--vst3-stream-smoke")
{
    try
    {
        await CrypticVideo.Tests.Vst3StreamingSmoke.RunAsync();
        Console.WriteLine("PASS streaming VST3 clip/track/master impulse alignment.");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("FAIL VST3 streaming graph: " + ex);
        Environment.ExitCode = 1;
    }
}

if (args.Length > 0 && args[0] is "--audio-stream-integration" or "--audio-device-smoke")
{
    try
    {
        if (args[0] == "--audio-device-smoke")
            await CrypticVideo.Tests.AudioStreamingIntegration.RunDeviceAsync();
        else
            await CrypticVideo.Tests.AudioStreamingIntegration.RunAsync();
        Console.WriteLine("PASS persistent audio integration: " + args[0]);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("FAIL persistent audio integration: " + ex);
        Environment.ExitCode = 1;
    }
}

// Optional generated-source rendering, audio, colour and nested-sequence parity smoke.
if (args.Length > 0 && args[0] == "--source-workflow-smoke")
{
    try
    {
        await CrypticVideo.Tests.SourceWorkflowSmoke.RunAsync();
        Console.WriteLine("PASS real source workflow video/audio, analysis, nesting and delivery parity.");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("FAIL source workflow smoke: " + ex);
        Environment.ExitCode = 1;
    }
}

// Optional Windows integration matrix: uses the SAME fidelity service as
// Rendering Diagnostics and generated Phase 0 sources. Never runs during
// ordinary tests, editor startup, or CI. Usage:
//   dotnet run --project tests/PlaybackEffectsChecks --
//       --fidelity-matrix path-to-a.mp4 path-to-b.mp4 report-directory
if (args.Length > 0 && args[0] == "--fidelity-matrix")
{
    if (args.Length != 4 || !File.Exists(args[1]) ||
        !File.Exists(args[2]))
    {
        Console.Error.WriteLine(
            "Usage: --fidelity-matrix <1080p30-A.mp4> " +
            "<1080p30-B.mp4> <report-directory>");
        Environment.ExitCode = 2;
        return;
    }
    var fileA = Path.GetFullPath(args[1]);
    var fileB = Path.GetFullPath(args[2]);
    Directory.CreateDirectory(args[3]);
    var assets = new[]
    {
        new MediaAsset
        {
            FilePath = fileA, HasVideo = true, Width = 1920, Height = 1080,
            DurationSeconds = 10, FramesPerSecond = 30
        },
        new MediaAsset
        {
            FilePath = fileB, HasVideo = true, Width = 1920, Height = 1080,
            DurationSeconds = 10, FramesPerSecond = 30
        }
    };
    var normal = new ClipEffects();
    RenderClip Source(string name, string file, int track,
        ClipEffects? effects = null) =>
        new(name, file, track, 0, 4, 0, effects ?? normal,
            false, false, "", Array.Empty<ClipKeyframe>(),
            VideoTransitionKind.None, 0, 0,
            AudioTransitionKind.None, 0, 0);
    var bottom = Source("base", fileA, 2);
    var top = Source("top", fileB, 1);
    RenderSequence Sequence(params RenderClip[] clips) =>
        new(clips, 4, SequenceSettings.Default,
            Tracks: TimelineTrack.Defaults());

    var suite = new (string Name, RenderSequence Sequence)[]
    {
        ("baseline", Sequence(bottom)),
        ("transform-keyframes", Sequence(bottom with
        {
            Effects = new ClipEffects(RotationDegrees: 12,
                Zoom: 1.1, PositionX: 22, PositionY: -12),
            Keyframes = new[]
            {
                new ClipKeyframe(ClipKeyframeProperty.Rotation, 0, 0),
                new ClipKeyframe(ClipKeyframeProperty.Rotation, 2, 45)
            }
        })),
        ("basic-colour", Sequence(bottom with
        {
            Effects = new ClipEffects(Grade: new ColorGrade(
                Exposure: .2, Contrast: 1.12, Saturation: .83))
        })),
        ("hsl-secondary-colour", Sequence(bottom with
        {
            Effects = new ClipEffects(Grade: SecondaryColourSlots.With(
                new ColorGrade(Secondary: new SecondaryColourCorrection(Hue: 350, HueWidth: 45,
                    HueFeather: 30, HueShift: 30)),
                1, new SecondaryColourCorrection(Hue: 210, HueWidth: 40, HueFeather: 30,
                    SaturationScale: .65)))
        })),
        ("stacked-colour", Sequence(bottom with
        {
            Effects = new ClipEffects(EffectStack: new[]
            {
                new StackEffect("parity-exposure", StackEffectKind.Exposure, .25),
                new StackEffect("parity-saturation", StackEffectKind.Saturation, 1.2)
            })
        })),
        ("opacity-overlay", Sequence(bottom, top with
        {
            Effects = new ClipEffects(Opacity: .65)
        })),
        ("wipe-fade", Sequence(bottom, top with
        {
            VideoTransition = VideoTransitionKind.WipeLeft,
            VideoFadeIn = 1.1, VideoFadeOut = .7
        })),
        ("tracked-mask", Sequence(bottom, top with
        {
            Effects = new ClipEffects(Masks: new[]
            {
                new ClipMask("parity-ellipse", ClipMaskShape.Ellipse,
                    Width: .6, Height: .7, Feather: .02,
                    Track: new[]
                    {
                        new MaskTrackPoint(0, .5, .5),
                        new MaskTrackPoint(2, .65, .5)
                    })
            })
        })),
        ("spatial-blur", Sequence(bottom with
        {
            Effects = new ClipEffects(EffectPreset: ClipEffectPreset.Blur)
        }))
    };
    var errors = 0;
    foreach (var (name, sequence) in suite)
    {
        try
        {
            Console.WriteLine("CHECK parity " + name);
            var report = await RenderingFidelityService.RunAsync(
                sequence, assets, .5, 5, null, CancellationToken.None);
            await File.WriteAllTextAsync(
                Path.Combine(args[3], "parity-" + name + ".json"),
                RenderingFidelityService.ToJson(report));
            Console.WriteLine(name + ": " + report.Status);
            if (report.Status != "Passed") errors++;
        }
        catch (Exception ex)
        {
            errors++;
            Console.Error.WriteLine(name + " parity failed: " + ex.Message);
        }
    }
    Console.WriteLine("GPU parity matrix: " +
        (suite.Length - errors) + "/" + suite.Length + " scenarios passed.");
    if (errors > 0) Environment.ExitCode = 1;
}


// Optional actual source decoder integration. Supply a moving conformed CFR
// fixture at least four seconds long; see the workflow documentation.
if (args.Length > 0 && args[0] == "--trim-smoke")
{
    if (args.Length != 2 || !File.Exists(args[1]))
    {
        Console.Error.WriteLine("Usage: --trim-smoke <conformed-cfr.mkv>");
        Environment.ExitCode = 2;
        return;
    }
    try
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var path = Path.GetFullPath(args[1]);
        var probed = await FfmpegMediaService.ProbeAsync(path, deadline.Token);
        var media = new MediaAsset { FilePath = path, ConformedFilePath = path,
            HasVideo = probed.HasVideo, FramesPerSecond = probed.FramesPerSecond,
            DurationSeconds = probed.DurationSeconds };
        Expect(media.HasVideo && media.FramesPerSecond >= 15 && media.DurationSeconds >= 4,
            "use a moving CFR source at least four seconds long");
        using var decoder = new TrimSourceFrameCache();
        var fps = media.FramesPerSecond;
        var distant = (long)Math.Round(2 * fps);
        foreach (var index in new long[] { 5, distant, 6, distant + 1, 7, distant + 2 })
        {
            var frame = await decoder.ReadFrameAsync(media, index / fps, deadline.Token);
            Expect(frame is not null && TrimSourceFrameCache.MatchesGrid(frame.Time, index, fps),
                "stream returned incorrect PTS");
            var reference = await FfmpegMediaService.DecodeStillAsync(path, Math.Max(0, frame!.Time - .000002),
                deadline.Token, mode: PreviewDecodeMode.Software, exactSource: true);
            Expect(reference is not null && reference.SequenceEqual(frame.Pixels),
                "verified stream differs from independent still");
        }
        Expect(decoder.ReusedWindows >= 4 && decoder.VerifiedStreamFrames >= 6 &&
            decoder.OpenWindowCount >= 2 && decoder.OpenWindowCount <= TrimSourceFrameCache.MaximumPipes,
            "distant boundaries did not reuse independent decoder windows");
        var last = await decoder.ReadFrameAsync(media, media.DurationSeconds, deadline.Token);
        Expect(last is not null && last.Time <= media.DurationSeconds, "last video timestamp unavailable");
        Console.WriteLine("PASS verified source PTS, independent reference pixels, distant windows and last video frame.");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("FAIL real trim decoder: " + ex);
        Environment.ExitCode = 1;
    }
}

// Optional real FFmpeg process smoke: verify that one still decoder can
// deliver two distinct seek targets after a pause/wake, and that it exits
// without waiting for every frame in the bounded output window.
// Usage: --scrub-smoke <ten-second-h264-or-compatible-source.mp4>
if (args.Length > 0 && args[0] == "--scrub-smoke")
{
    if (args.Length != 2 || !File.Exists(args[1]))
    {
        Console.Error.WriteLine("Usage: --scrub-smoke <source-video.mp4>");
        Environment.ExitCode = 2;
        return;
    }
    var file = Path.GetFullPath(args[1]);
    var clip = new RenderClip("scrub-test", file, 0, 0, 4, 0,
        new ClipEffects(), false, false, "",
        Array.Empty<ClipKeyframe>(), VideoTransitionKind.None,
        0, 0, AudioTransitionKind.None, 0, 0);
    var sequence = new RenderSequence(new[] { clip }, 4,
        SequenceSettings.Default);
    var window = ScrubDecoderSession.Plan(5, 4, 119, 28, false);
    var session = new ScrubDecoderSession(window, 5);
    var initial = new TaskCompletionSource<bool>(
        TaskCreationOptions.RunContinuationsAsynchronously);
    var advanced = new TaskCompletionSource<bool>(
        TaskCreationOptions.RunContinuationsAsynchronously);
    byte[]? frameFive = null;
    byte[]? frameTwentyFive = null;
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    var read = FfmpegTimelinePreviewPlayer.DecodeStillBurstAsync(sequence,
        SequenceTimecode.SecondsAt(window.FirstFrame, sequence.FrameRate),
        window.FrameCount, PreviewDecodeMode.Software,
        (index, pixels) =>
        {
            var frame = window.FirstFrame + index;
            if (pixels.Length != FfmpegMediaService.FrameByteCount)
                throw new InvalidOperationException(
                    "Scrub FFmpeg output is not one complete BGRA still.");
            if (frame == 5)
            {
                frameFive = pixels;
                initial.TrySetResult(true);
            }
            if (frame == 25)
            {
                frameTwentyFive = pixels;
                advanced.TrySetResult(true);
            }
            return Task.CompletedTask;
        }, deadline.Token, cache: null,
        resolution: PreviewResolutionMode.Performance,
        beforeRead: session.BeforeReadAsync,
        shouldRetain: session.ShouldRetain);
    try
    {
        await initial.Task.WaitAsync(TimeSpan.FromSeconds(20),
            deadline.Token);
        if (!session.TryRetarget(25))
            throw new InvalidOperationException(
                "Decoder could not retarget another seek within its open output window.");
        await advanced.Task.WaitAsync(TimeSpan.FromSeconds(20),
            deadline.Token);
        session.Complete();
        await read.WaitAsync(TimeSpan.FromSeconds(10), deadline.Token);
        if (frameFive is null || frameTwentyFive is null ||
            SHA256.HashData(frameFive).SequenceEqual(
                SHA256.HashData(frameTwentyFive)))
            throw new InvalidOperationException(
                "The scrub stream returned identical pixels at distinct moving-source times.");

        // Independently seek frame 25 using the established one-frame
        // production preview. Verify actual image identity rather than
        // only callback indices and raw byte counts.
        var independent = await FfmpegTimelinePreviewPlayer.DecodeStillAsync(
            sequence, SequenceTimecode.SecondsAt(25, sequence.FrameRate),
            PreviewDecodeMode.Software, deadline.Token);
        if (independent is null ||
            independent.Length != frameTwentyFive.Length)
            throw new InvalidOperationException(
                "Independent direct-seek frame was incomplete.");
        long rgbDifference = 0;
        for (var i = 0; i < independent.Length; i += 4)
            rgbDifference += Math.Abs(independent[i] - frameTwentyFive[i]) +
                Math.Abs(independent[i + 1] - frameTwentyFive[i + 1]) +
                Math.Abs(independent[i + 2] - frameTwentyFive[i + 2]);
        var mae = rgbDifference / (double)(independent.Length / 4 * 3);
        if (mae > 10)
            throw new InvalidOperationException(
                $"Retargeted frame differs from independent seek (RGB MAE={mae:0.##}).");
        Console.WriteLine("PASS real FFmpeg scrub: distinct moving pixels, " +
            "independent frame-25 comparison MAE=" + mae.ToString("0.##") +
            "; one decoder invocation paused, resumed and exited cleanly.");
    }
    catch (Exception ex)
    {
        session.Complete();
        deadline.Cancel();
        try { await read; } catch (Exception) { /* Original failure is reported below. */ }
        Console.Error.WriteLine("FAIL real FFmpeg decoder reuse: " + ex);
        Environment.ExitCode = 1;
    }
}

// Opt-in *modeled* PR116/PR117 paired navigation trace comparison.
// This is explicitly a deterministic scheduler replay, NOT a measured
// FFmpeg/D3D11 throughput result. The real -CacheWorker test and hardware
// playback checks are separate.
// Usage: --cache-prediction-bench <report.json>
if (args.Length > 0 && args[0] == "--cache-prediction-bench")
{
    if (args.Length != 2)
    {
        Console.Error.WriteLine(
            "Usage: --cache-prediction-bench <report.json>");
        Environment.ExitCode = 2;
        return;
    }
    var report = CrypticVideo.Tests.PreviewPredictionBenchmark.Run();
    var output = Path.GetFullPath(args[1]);
    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
    await File.WriteAllTextAsync(output, JsonSerializer.Serialize(report,
        new JsonSerializerOptions { WriteIndented = true }));
    foreach (var line in report.CacheComparisons)
        Console.WriteLine(
            $"{line.Scenario}: {line.Scheduler} hits={line.CacheHits}/{line.Requests}" +
            $" cancelled={line.RenderCancels} modeled-cold-wait={line.EstimatedColdWaitSeconds:0.0}s");
    Console.WriteLine("Deterministic trace comparison (modeled, not hardware): " + output);
}

// Optional real FFV1 cache-worker integration (never executed in CI).
// Existing deterministic Phase 0 media recommended.
// Usage: --cache-worker-smoke <source.mp4>
if (args.Length > 0 && args[0] == "--cache-worker-smoke")
{
    if (args.Length != 2 || !File.Exists(args[1]))
    {
        Console.Error.WriteLine("Usage: --cache-worker-smoke <source.mp4>");
        Environment.ExitCode = 2;
        return;
    }
    try
    {
        await CrypticVideo.Tests.PreviewCacheWorkerIntegration.RunAsync(
            Path.GetFullPath(args[1]));
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine(
            "FAIL real FFV1 background cache worker: " + ex);
        Environment.ExitCode = 1;
    }
}

// Opt-in measurable before/after scrub benchmark, rather than a synthetic
// timer or an invented FPS gain. Each baseline seek opens FFmpeg once;
// the reuse path requests three frames from a single decoder session.
// Include 24/29.97/30/59.94/60 fps, multi-layer compositing and a window
// crossing the 180-frame lossless render-cache tile geometry.
// Usage: --scrub-bench <source.mp4> <report.json>
if (args.Length > 0 && args[0] == "--scrub-bench")
{
    if (args.Length != 3 || !File.Exists(args[1]))
    {
        Console.Error.WriteLine("Usage: --scrub-bench <source.mp4> <report.json>");
        Environment.ExitCode = 2;
        return;
    }

    var file = Path.GetFullPath(args[1]);
    var rates = new[] { SequenceFrameRate.Fps24,
        SequenceFrameRate.Fps29_97, SequenceFrameRate.Fps30,
        SequenceFrameRate.Fps59_94, SequenceFrameRate.Fps60 };
    var observations = new List<object>();
    var failures = 0;
    using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(10));
    foreach (var rate in rates)
    {
        foreach (var multiLayer in new[] { false, true })
        {
            var name = rate.Ffmpeg + (multiLayer ? " 2-layer" : " 1-layer");
            try
            {
                // 171,183,195 deliberately straddle the original 180-frame
                // FFV1 segment boundary even at fractional frame rates.
                const int start = 171;
                var targets = new[] { start, start + 12, start + 24 };
                var clipA = new RenderClip("benchmark-A", file, 2, 0, 9, 0,
                    new ClipEffects(), false, false, "",
                    Array.Empty<ClipKeyframe>(), VideoTransitionKind.None,
                    0, 0, AudioTransitionKind.None, 0, 0);
                var clips = multiLayer
                    ? new[]
                    {
                        clipA,
                        clipA with
                        {
                            Name = "benchmark-B", TrackIndex = 1,
                            Effects = new ClipEffects(
                                Opacity: .55, RotationDegrees: 8,
                                Zoom: 1.08)
                        }
                    }
                    : new[] { clipA };
                var sequence = new RenderSequence(clips, 9,
                    SequenceSettings.Default with { FrameRate = rate },
                    Tracks: TimelineTrack.Defaults());

                // Three independent baseline launches, no reused decoder.
                var baseline = new Dictionary<int, byte[]>();
                var baselineAllocated = GC.GetTotalAllocatedBytes();
                var baselineTimer = Stopwatch.StartNew();
                foreach (var target in targets)
                {
                    var image = await FfmpegTimelinePreviewPlayer.DecodeStillAsync(
                        sequence, SequenceTimecode.SecondsAt(target, rate),
                        PreviewDecodeMode.Software, budget.Token);
                    if (image is null) throw new InvalidOperationException(
                        "Baseline FFmpeg still returned no pixels.");
                    baseline.Add(target, image);
                }
                baselineTimer.Stop();
                baselineAllocated = GC.GetTotalAllocatedBytes() - baselineAllocated;

                var session = new ScrubDecoderSession(
                    new ScrubDecoderSession.Window(start, 40), start);
                var reused = new Dictionary<int, byte[]>();
                var allocated = GC.GetTotalAllocatedBytes();
                var timer = Stopwatch.StartNew();
                try
                {
                    await FfmpegTimelinePreviewPlayer.DecodeStillBurstAsync(
                        sequence, SequenceTimecode.SecondsAt(start, rate),
                        40, PreviewDecodeMode.Software,
                        (index, pixels) =>
                        {
                            var frame = start + index;
                            var ordinal = Array.IndexOf(targets, frame);
                            if (ordinal >= 0)
                            {
                                reused[frame] = pixels;
                                if (ordinal + 1 < targets.Length &&
                                    !session.TryRetarget(targets[ordinal + 1]))
                                    throw new InvalidOperationException(
                                        "Session unexpectedly reopened inside a 24-frame jump.");
                            }
                            return Task.CompletedTask;
                        }, budget.Token, cache: null,
                        resolution: PreviewResolutionMode.Balanced,
                        beforeRead: session.BeforeReadAsync,
                        shouldRetain: session.ShouldRetain);
                }
                finally { session.Complete(); timer.Stop(); }
                allocated = GC.GetTotalAllocatedBytes() - allocated;
                double highestMae = 0;
                foreach (var target in targets)
                {
                    if (!reused.TryGetValue(target, out var pixels))
                        throw new InvalidOperationException(
                            "Reused decoder missed frame " + target);
                    var truth = baseline[target];
                    long absolute = 0;
                    for (var i = 0; i < truth.Length; i += 4)
                        absolute += Math.Abs(truth[i] - pixels[i]) +
                            Math.Abs(truth[i + 1] - pixels[i + 1]) +
                            Math.Abs(truth[i + 2] - pixels[i + 2]);
                    highestMae = Math.Max(highestMae,
                        absolute / (double)(truth.Length / 4 * 3));
                }

                // A rate-specific result includes actual wall-time, managed
                // allocations and observed pixel delta. These are *measurements*
                // on the reviewer's hardware, not presumed improvement.
                observations.Add(new
                {
                    Rate = rate.Ffmpeg,
                    Scenario = multiLayer ? "stacked-two-layer" : "single-layer",
                    StartFrame = start,
                    CrossesFfv1TileFrame = 180,
                    RequestedFrames = targets,
                    BaselineProcessStarts = targets.Length,
                    ReuseProcessStarts = 1,
                    BaselineMilliseconds = baselineTimer.Elapsed.TotalMilliseconds,
                    ReuseMilliseconds = timer.Elapsed.TotalMilliseconds,
                    BaselineManagedAllocatedBytes = baselineAllocated,
                    ReuseManagedAllocatedBytes = allocated,
                    HighestRgbMae = highestMae,
                    Passed = highestMae <= 10
                });
                if (highestMae > 10)
                    throw new InvalidOperationException(
                        "Reused decoder produced different pixels (MAE " +
                        highestMae.ToString("0.##") + ").");
                Console.WriteLine("BENCH " + name +
                    ": separate=" + baselineTimer.Elapsed.TotalMilliseconds.ToString("0") +
                    "ms, reused=" + timer.Elapsed.TotalMilliseconds.ToString("0") +
                    "ms, RGB MAE=" + highestMae.ToString("0.##"));
            }
            catch (Exception ex)
            {
                failures++;
                observations.Add(new { Rate = rate.Ffmpeg,
                    Scenario = multiLayer ? "stacked-two-layer" : "single-layer",
                    Error = ex.Message });
                Console.Error.WriteLine("BENCH FAILED " + name + ": " + ex);
            }
        }
    }

    var report = new
    {
        Version = "preview-pr4-after-review",
        RunAtUtc = DateTimeOffset.UtcNow,
        Source = Path.GetFileName(file),
        Notes = "Actual FFmpeg wall-time/managed-allocation comparison; " +
            "software-only and no prebuilt FFV1 cache. Frame 180 is the " +
            "disk-cache boundary coordinate, not proof of a ready disk tile.",
        Measurements = observations
    };
    var reportPath = Path.GetFullPath(args[2]);
    Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
    await File.WriteAllTextAsync(reportPath,
        JsonSerializer.Serialize(report, new JsonSerializerOptions
        {
            WriteIndented = true
        }));
    Console.WriteLine("Scrub comparison JSON: " + reportPath);
    if (failures > 0) Environment.ExitCode = 1;
}
