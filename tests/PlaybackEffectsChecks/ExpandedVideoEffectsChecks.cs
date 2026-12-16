using CrypticVideo.Models;
using CrypticVideo.Services;

internal static class ExpandedVideoEffectsChecks
{
    private static readonly StackEffectKind[] Kinds = new[] { StackEffectKind.DirectionalMotionBlur,
            StackEffectKind.Glow,
            StackEffectKind.FilmGrain,
            StackEffectKind.ChromaticAberration,
            StackEffectKind.RadialBlur,
            StackEffectKind.Vignette,
            StackEffectKind.LensDistortion,
            StackEffectKind.NoiseReduction,
            StackEffectKind.Pixelation,
            StackEffectKind.EdgeDetection,
            StackEffectKind.Displacement,
            StackEffectKind.TiltShift,
            StackEffectKind.Halation,
            StackEffectKind.AdaptiveSharpen, StackEffectKind.LensFlare,
            StackEffectKind.DropShadow, StackEffectKind.AnimatedFilmGrain,
            StackEffectKind.MotionTrails, StackEffectKind.TemporalShutterBlur, StackEffectKind.OpticalFlowMotionBlur };

    public static void Run()
    {
        void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
        Require((int)StackEffectKind.AudioLowPass == 14, "legacy enum changed");
        foreach (var kind in Kinds)
        {
            var (min, max, initial, _) = StackEffectRules.Range(kind);
            var effect = StackEffectRules.Create(kind);
            var catalogue = TimelineEffectsCatalog.All.Single(item =>
                item.Kind == TimelineEffectKind.VideoAdjustment && item.Value == (int)kind);
            Require(catalogue.CreatesStackInstance && initial == effect.Amount &&
                StackEffectRules.IsValid(effect, false) &&
                !StackEffectRules.IsValid(effect, true), "invalid catalogue/default " + kind);
            Require(!StackEffectRules.IsValid(effect with { Amount = max + 1 }, false) &&
                !StackEffectRules.IsValid(effect with { Amount = min - 1 }, false) &&
                !StackEffectRules.IsValid(effect with { Amount = double.NaN }, false),
                "invalid bounds accepted " + kind);
            for (var slot = 1; slot <= 2; slot++)
            {
                if (StackEffectRules.Parameter(kind, slot) is { } range)
                {
                    var edited = slot == 1 ? effect with { Parameter1 = range.Max } :
                        effect with { Parameter2 = range.Max };
                    var bad = slot == 1 ? effect with { Parameter1 = range.Max + 1 } :
                        effect with { Parameter2 = double.NaN };
                    Require(StackEffectRules.IsValid(edited, false) &&
                        !StackEffectRules.IsValid(bad, false), "parameter bounds " + kind);
                    var serialized = System.Text.Json.JsonSerializer.Serialize(edited);
                    Require(System.Text.Json.JsonSerializer.Deserialize<StackEffect>(serialized) == edited,
                        "parameter serialization " + kind);
                }
                else
                {
                    var bad = slot == 1 ? effect with { Parameter1 = 0 } :
                        effect with { Parameter2 = 0 };
                    Require(!StackEffectRules.IsValid(bad, false), "unused parameter accepted " + kind);
                }
            }
            var chain = StackEffectFilterBuilder.Video(new[] { effect },motionFlowRate:SequenceFrameRate.Fps30);
            Require(chain.Length > 0 && chain.StartsWith(","), "missing filter " + kind);
            Require(StackEffectFilterBuilder.Video(new[] { effect with { Enabled = false } }) == "",
                "bypass not neutral " + kind);
            Require(StackEffectFilterBuilder.Video(new[] { effect with { Amount = 0 } }) == "",
                "zero amount not neutral " + kind);
            var animated = effect with { AmountKeys = new[] {
                new StackAmountKeyframe(0, min), new StackAmountKeyframe(2, max) } };
            var animatedGraph = StackEffectFilterBuilder.Video(new[] { animated, animated }, 5, 1,motionFlowRate:SequenceFrameRate.Fps30);
            Require(animatedGraph.Contains("fxLow5_0") && animatedGraph.Contains("fxLow5_1") &&
                animatedGraph.Contains("T+1"), "duplicate animation lost order or time " + kind);
            if (StackEffectRules.CanApplyToSource(kind))
            {
                var sourceGraph = SourceProcessingService.Video(null, new[] { animated }, 5);
                Require(sourceGraph.Contains("fxLowsource5_0") &&
                    !sourceGraph.Contains("fxLow5_0"), "source and clip labels collide " + kind);
            }
            var roundTrip = System.Text.Json.JsonSerializer.Deserialize<StackEffect>(
                System.Text.Json.JsonSerializer.Serialize(animated));
            Require(roundTrip is not null && roundTrip.Kind == kind &&
                StackEffectRules.IsValid(roundTrip, false) && roundTrip.AmountKeys?.Count == 2,
                "effect serialization failed " + kind);
        }
        var shadow = TimelineEffectsCatalog.All.Single(x => x.Value == (int)StackEffectKind.DropShadow &&
            x.Kind == TimelineEffectKind.VideoAdjustment);
        var title = new TimelineClip { Title = new TitleGraphic(), Duration = 2 };
        Require(shadow.CanApply(title) && shadow.Apply(title) &&
            ClipAttributeEditing.CanBatch(title, StackEffectKind.DropShadow), "title shadow workflow blocked");
        var spatial = StackEffectRules.Create(StackEffectKind.DirectionalMotionBlur);
        Require(StackEffectFilterBuilder.Video(new[] { spatial }, pixelScale: 2) !=
            StackEffectFilterBuilder.Video(new[] { spatial }, pixelScale: 1), "preview/export radius not scaled");
        var hdr = StackEffectFilterBuilder.Video(new[] { StackEffectRules.Create(StackEffectKind.LensFlare) }, bitDepth: 10);
        Require(hdr.Contains("in_color_matrix=bt2020") && hdr.Contains("out_color_matrix=bt2020") &&
            hdr.Contains("format=yuva444p10le"), "HDR matrix not explicit");
        var glow = StackEffectRules.Create(StackEffectKind.Glow);
        var repeated = StackEffectFilterBuilder.Video(new[] { glow, glow }, 9);
        Require(repeated.Contains("expanded9_0original") &&
            repeated.Contains("expanded9_1original"), "multi-pass labels collide");
        var keyed = glow with { AmountKeys = new[] {
            new StackAmountKeyframe(0, .2), new StackAmountKeyframe(2, .8) } };
        var branches = StackEffectFilterBuilder.Video(new[] { keyed }, 9);
        Require(branches.Contains("expanded9_0looriginal") &&
            branches.Contains("expanded9_0hioriginal"), "animated endpoint labels collide");

        var temporal = new[] { StackEffectRules.Create(StackEffectKind.MotionTrails),
            StackEffectRules.Create(StackEffectKind.TemporalShutterBlur),
            StackEffectRules.Create(StackEffectKind.MotionTrails) with { Enabled = false } };
        var media = new RenderClip("fixture", "fixture.mkv", 0, 0, 8, 0,
            new ClipEffects(EffectStack: temporal), false, true, "",
            Array.Empty<ClipKeyframe>(), VideoTransitionKind.None, 0, 0,
            AudioTransitionKind.None, 0, 0);
        var scene = new RenderSequence(new[] { media }, 8, SequenceSettings.Default);
        var fps = scene.FramesPerSecond;
        var position = 90 / fps;
        var first = TimelinePreviewGraph.Slice(scene, position - 10 / fps, 2);
        var sliced = TimelinePreviewGraph.Slice(first, 10 / fps, 1 / fps);
        var window = TimelinePreviewGraph.ForVideo(sliced);
        Require(window.VideoPrerollFrames == 6 &&
            Math.Abs(window.DurationSeconds - 1 / fps) < 1e-7 &&
            Math.Abs(window.Clips[0].SourceIn - (position - 6 / fps)) < 1e-6 &&
            Math.Abs(window.Clips[0].Duration - 7 / fps) < 1e-6,
            "repeated slice did not retain finite frame history");
        Require(TimelinePreviewGraph.VideoFilter(window).Contains("trim=start_frame=6,setpts=PTS-STARTPTS"),
            "preroll leaked into visible output");
        var audio = TimelinePreviewGraph.ForAudio(sliced);
        Require(window.Clips[0].StableVideoClock && !audio.Clips[0].StableVideoClock &&
            TimeRemapFilterBuilder.Video(window.Clips[0], scene.FrameRate).Contains("settb=AVTB") &&
            audio.VideoPrerollFrames == 0 && audio.VideoHistoryOrigin is null &&
            Math.Abs(audio.Clips[0].SourceIn - position) < 1e-6,
            "video history changed audio seek");
        var initialWindow = TimelinePreviewGraph.ForVideo(
            TimelinePreviewGraph.Slice(scene, 2 / fps, 1 / fps));
        Require(initialWindow.VideoPrerollFrames == 2, "pre-roll crossed timeline start");
        var withoutHistory = scene with
        {
            Clips = new[] { media with { Duration = 1 },
                media with { Name = "plain", Start = 3, Duration = 4,
                    Effects = new ClipEffects() } }
        };
        Require(TimelinePreviewGraph.ForVideo(TimelinePreviewGraph.Slice(
            withoutHistory, 4, 1 / fps)).VideoPrerollFrames == 0,
            "unrelated historical effects warmed an unrelated window");

        Require(TemporalVideoHistory.EstimateBufferBytes(scene, 1920, 1080) ==
            1920L * 1080 * 4 * (7 + 5), "temporal buffer estimate lost stacked frames");
        var child = scene with { Clips = new[] {
            media with { Effects = new ClipEffects(EffectStack: new[] { keyed }),
                SourceEffects = new[] { glow } } } };
        var nested = media with { SourcePath = "", HasAudio = false,
            NestedSequence = child, Effects = new ClipEffects(EffectStack: new[] { keyed }) };
        var nestedScene = scene with { Clips = new[] { nested, nested with { TrackIndex = 1 } } };
        var nestedGraph = TimelinePreviewGraph.VideoFilter(nestedScene);
        Require(nestedGraph.Contains("[n0_expandedsource0_0original]") &&
            nestedGraph.Contains("[n1_expandedsource0_0original]") &&
            nestedGraph.Contains("[n0_fxLow0_0]") && nestedGraph.Contains("[n1_fxLow0_0]"),
            "nested source or animated graph labels collide");
        var temporalChild = child with
        {
            Settings = child.Settings with { FrameRate = SequenceFrameRate.Fps24 }
        };
        var nestedTemporal = scene with { Clips = new[] {
            nested with { NestedSequence = temporalChild, SourceIn = 1d / 30,
                Duration = 6, Effects = new ClipEffects(EffectStack: temporal) } } };
        var nestedWindow = TimelinePreviewGraph.ForVideo(TimelinePreviewGraph.Slice(
            nestedTemporal, 31d / 30, 1d / 30));
        var parent = nestedWindow.Clips[0];
        Require(parent.StableVideoClock && parent.SourceIn > 0 &&
            parent.NestedSequence!.Clips[0].StableVideoClock &&
            TimeRemapFilterBuilder.Video(parent, nestedTemporal.FrameRate).Contains("fps=30:start_time="),
            "mixed-rate nested window lost parent sampling phase");
        var audibleNested = nestedTemporal with { Clips = new[] {
            nestedTemporal.Clips[0] with { HasAudio = true,
                NestedSequence = temporalChild } } };
        var audioWindow = TimelinePreviewGraph.ForAudio(TimelinePreviewGraph.Slice(
            audibleNested, 31d / 30, 1d / 30));
        Require(audioWindow.Clips[0].SourceIn == 0 && !audioWindow.Clips[0].StableVideoClock &&
            audioWindow.Clips[0].NestedSequence!.VideoHistoryOrigin is null,
            "nested video padding escaped into audio");
        Require(!StackEffectRules.CanApplyToSource(StackEffectKind.MotionTrails) &&
            !StackEffectRules.CanApplyToSource(StackEffectKind.TemporalShutterBlur) &&
            !StackEffectRules.CanApplyToSource(StackEffectKind.AnimatedFilmGrain),
            "time-dependent effects exposed to static source processing");
    }

    // Opt-in integration test against the executable supplied by the caller.
    // Unlike the ordinary headless checks, this actually executes the
    // production-generated filter graphs on synthetic frames.
    public static async Task RunFfmpegAsync(string ffmpeg)
    {
        foreach (var format in new[] { "rgba", "yuva444p10le", "yuv420p10le" })
        {
            var depth = format.Contains("10") ? 10 : 8;
            var alpha = format != "yuv420p10le";
            var baseline = await HashFrames(ffmpeg, format, "", alpha: alpha);
            foreach (var kind in Kinds)
            {
                var effect = StackEffectRules.Create(kind);
                var chain = StackEffectFilterBuilder.Video(new[] { effect }, 3, bitDepth: depth,motionFlowRate:SequenceFrameRate.Fps30);
                if(kind==StackEffectKind.OpticalFlowMotionBlur)continue; // separate exact-clock proof below
                var actual = await HashFrames(ffmpeg, format, chain, alpha: alpha);
                if ((kind != StackEffectKind.DropShadow || alpha) && actual.SequenceEqual(baseline))
                    throw new InvalidOperationException(kind + " produced no pixel changes in " + format);
                if (actual.Length != baseline.Length)
                    throw new InvalidOperationException(kind + " changed frame count in " + format);
                Console.WriteLine("PASS " + format + " " + kind);
            }

            var glow = StackEffectRules.Create(StackEffectKind.Glow);
            var animated = glow with { AmountKeys = new[] {
                new StackAmountKeyframe(0, .2), new StackAmountKeyframe(1, .8) } };
            var source = SourceProcessingService.Video(null, new[] { glow }, 3, depth);
            var stack = StackEffectFilterBuilder.Video(new[] { animated, animated }, 3, bitDepth: depth);
            var full = await HashFrames(ffmpeg, format, source + stack);
            var repeated = await HashFrames(ffmpeg, format, source + stack);
            if (full.Length != baseline.Length || !full.SequenceEqual(repeated))
                throw new InvalidOperationException("Animated/source duplicate graph not deterministic: " + format);
            Console.WriteLine("PASS source + animated duplicate glow " + format);

            var temporal = new[] { StackEffectRules.Create(StackEffectKind.MotionTrails),
                StackEffectRules.Create(StackEffectKind.TemporalShutterBlur) };
            var temporalChain = StackEffectFilterBuilder.Video(temporal, bitDepth: depth);
            var uninterrupted = await HashFrames(ffmpeg, format, temporalChain, count: 20);
            var fromSeek = await HashFrames(ffmpeg, format, temporalChain,
                startFrame: 4, preroll: 6, count: 10);
            if (!uninterrupted.Skip(10).SequenceEqual(fromSeek))
                throw new InvalidOperationException("Temporal seek parity failed: " + format);
            var grain = StackEffectRules.Create(StackEffectKind.AnimatedFilmGrain);
            var grainFull = await HashFrames(ffmpeg, format,
                StackEffectFilterBuilder.Video(new[] { grain }, bitDepth: depth), count: 20);
            var grainSeek = await HashFrames(ffmpeg, format,
                StackEffectFilterBuilder.Video(new[] { grain }, timeOffset: 1, bitDepth: depth),
                startFrame: 10, count: 10);
            if (!grainFull.Skip(10).SequenceEqual(grainSeek))
                throw new InvalidOperationException("Animated grain seek parity failed: " + format);
            Console.WriteLine("PASS temporal and grain seek parity " + format);
        }
        await OpticalShutterProofAsync(ffmpeg);
        await OpticalReverseProofAsync(ffmpeg);
        if(OperatingSystem.IsWindows())await PreparedOpticalFlowProofAsync(ffmpeg);
        // Production-generated shutter and projective expressions, not
        // handwritten stand-ins. Repeated graphs must produce identical frames.
        var moving=new ClipMask("shutter", Width:.2,Height:.4,Feather:0,
            Track:new[]{new MaskTrackPoint(0,.25,.5),new MaskTrackPoint(1,.75,.5)},
            MotionBlurSeconds:.08);
        var blur=ClipMaskFilterBuilder.Video(new[]{moving},.2);
        var sharp=ClipMaskFilterBuilder.Video(new[]{moving with {MotionBlurSeconds=0}},.2);
        var blurred=await HashFrames(ffmpeg,"rgba",blur,alpha:true);
        if(blurred.SequenceEqual(await HashFrames(ffmpeg,"rgba",sharp,alpha:true)) ||
            !blurred.SequenceEqual(await HashFrames(ffmpeg,"rgba",blur,alpha:true)))
            throw new InvalidOperationException("Mask shutter graph has no effect or is nondeterministic.");
        var corners=new[]{new MaskVertex(.2,.2),new MaskVertex(.8,.25),
            new MaskVertex(.75,.8),new MaskVertex(.25,.7)};
        var pin=new ClipMask("pin",ClipMaskShape.Polygon,Application:MaskApplication.CornerPin,
            PolygonVertices:corners);
        var warp=CornerPinFilter.Video(new[]{pin});
        var identity=CornerPinFilter.Video(new[]{CornerPinFilter.Create()});
        if(! (await HashFrames(ffmpeg,"rgba",identity,alpha:true)).SequenceEqual(
            await HashFrames(ffmpeg,"rgba","",alpha:true)))
            throw new InvalidOperationException("Identity pin changed patterned pixels.");
        var warped=await HashFrames(ffmpeg,"rgba",warp,alpha:true);
        if(warped.SequenceEqual(await HashFrames(ffmpeg,"rgba","",alpha:true)) ||
            !warped.SequenceEqual(await HashFrames(ffmpeg,"rgba",warp,alpha:true)))
            throw new InvalidOperationException("Corner-pin graph has no effect or is nondeterministic.");
        await MaskPixelsAsync(ffmpeg);
        await RenderGraphParityAsync(ffmpeg);
    }

    private static async Task MaskPixelsAsync(string ffmpeg)
    {
        const int width=32,height=16,pixels=width*height;
        foreach(var depth in new[]{8,10})
        {
            var format=depth==10?"yuva444p10le":"gbrap";
            var bytes=depth==10?2:1;
            var timing=new MaskRasterTiming(width,height,new SequenceFrameRate(10,1),.6);
            async Task<byte[]> Render(string chain,int frames=1)
            {
                var script=Path.Combine(Path.GetTempPath(),"cv-mask-test-"+Guid.NewGuid().ToString("N")+".ffgraph");
                try
                {
                    await File.WriteAllTextAsync(script,"[0:v]format="+format+chain+",format="+format+"[v]");
                    var info=new System.Diagnostics.ProcessStartInfo(ffmpeg) {
                        UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true };
                    foreach(var arg in new[]{"-v","error","-nostdin","-filter_complex_threads","1","-f","lavfi","-i",
                        "color=red@0.5:s=32x16:r=10:d=0.6,format=rgba","-/filter_complex",script,
                        "-map","[v]","-frames:v",frames.ToString(System.Globalization.CultureInfo.InvariantCulture),"-f","rawvideo","-"})info.ArgumentList.Add(arg);
                    using var process=ChildProcess.StartTracked(info,"FFmpeg mask regression");
                    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    var errors=process.StandardError.ReadToEndAsync();
                    using var result=new MemoryStream();
                    try
                    {
                        await process.StandardOutput.BaseStream.CopyToAsync(result,timeout.Token);
                        await process.WaitForExitAsync(timeout.Token);
                    }
                    catch(OperationCanceledException)
                    {
                        try { process.Kill(entireProcessTree:true); }catch(InvalidOperationException){}
                        throw;
                    }
                    if(process.ExitCode!=0)throw new InvalidOperationException(await errors);
                    if(result.Length!=(long)frames*4*pixels*bytes)throw new InvalidOperationException("Unexpected planar frame count/size");
                    return result.ToArray();
                }
                finally { try{File.Delete(script);}catch(IOException){}catch(UnauthorizedAccessException){} }
            }
            int At(byte[] frame,int plane,int pixel,int frameIndex=0)
            {
                var i=((frameIndex*4+plane)*pixels+pixel)*bytes;
                return bytes==1?frame[i]:frame[i]+256*frame[i+1];
            }
            var effect=new ClipMask("coverage",Width:.5,Height:.5,Feather:0,Application:MaskApplication.Effects);
            var original=await Render("");
            var mixed=await Render(",split=3[o][f][m];[f]negate[fx];[m]null"+
                ClipMaskFilterBuilder.CoverageRaster(new[]{effect},0,depth,"testcov_",timing:timing)+
                "[cov];[o][fx][cov]maskedmerge=planes=7");
            if(!Enumerable.Range(0,pixels).All(i=>At(original,3,i)==At(mixed,3,i)))
                throw new InvalidOperationException("Effects mask changed source alpha at "+depth+" bits");
            if(!Enumerable.Range(0,3).All(i=>At(original,i,0)==At(mixed,i,0)) ||
                !Enumerable.Range(0,3).Any(i=>At(original,i,8*width+16)!=At(mixed,i,8*width+16)))
                throw new InvalidOperationException("Effects mask colour coverage failed at "+depth+" bits");
            var left=new ClipMask("left",CenterX:.25,Width:.25,Height:.5,Feather:0);
            var right=effect with { CenterX=.75,Width=.25 };
            var intersection=await Render(ClipMaskFilterBuilder.VideoRaster(new[]{left,right},0,depth,"testadj_",separateApplications:true,timing:timing));
            if(Enumerable.Range(0,pixels).Any(i=>At(intersection,3,i)!=0))
                throw new InvalidOperationException("Disjoint adjustment mask groups did not intersect at "+depth+" bits");
            // Rasterize each mask once per frame, hold the static branch
            // through EOF, and compare to the analytical reference.
            var polygon=ClipMask.CreatePolygon("static") with { Feather=.08 };
            var moving=new ClipMask("moving",Width:.3,Height:.7,Feather:.05,
                CombineMode:MaskCombineMode.Subtract,MotionBlurSeconds:.08,
                MotionBlurSamples:5,Track:new[]{new MaskTrackPoint(0,.25,.5),
                    new MaskTrackPoint(.5,.75,.5)});
            var group=new[]{polygon,moving};
            const int frameCount=5;
            var reference=await Render(ClipMaskFilterBuilder.Video(group,0,depth),frameCount);
            var optimized=await Render(ClipMaskFilterBuilder.VideoRaster(group,0,depth,"testclip_",timing:timing),frameCount);
            var baseline=await Render("",frameCount);
            var alphaChanged=false;
            for(var frame=0;frame<frameCount;frame++)
            for(var i=0;i<pixels;i++)
            {
                if(Enumerable.Range(0,3).Any(p=>At(baseline,p,i,frame)!=At(optimized,p,i,frame)))
                    throw new InvalidOperationException("Raster changed source colour planes");
                if(Math.Abs(At(reference,3,i,frame)-At(optimized,3,i,frame))>2)
                    throw new InvalidOperationException("Raster/analytic alpha parity exceeded two code values at "+depth+" bits");
                if(frame>0 && At(optimized,3,i,frame)!=At(optimized,3,i,0))alphaChanged=true;
            }
            if(!alphaChanged)throw new InvalidOperationException("Animated coverage was incorrectly cached as static.");
            // Static masks must retain the full primary stream duration.
            var statics=new[]{polygon,left with {CombineMode=MaskCombineMode.Intersect}};
            var staticRaster=await Render(ClipMaskFilterBuilder.VideoRaster(statics,0,depth,"teststatic_",timing:timing),frameCount);
            if(Enumerable.Range(1,frameCount-1).Any(frame=>
                Enumerable.Range(0,pixels).Any(i=>At(staticRaster,3,i,frame)!=At(staticRaster,3,i))))
                throw new InvalidOperationException("Static mask raster changed between frames.");
            var legacy=polygon with {FeatherMode=MaskFeatherMode.LegacyBox};
            var oldLegacy=await Render(ClipMaskFilterBuilder.Video(new[]{legacy},0,depth),frameCount);
            var newLegacy=await Render(ClipMaskFilterBuilder.VideoRaster(new[]{legacy},0,depth,"testlegacy_",timing:timing),frameCount);
            for(var frame=0;frame<frameCount;frame++)
                if(Enumerable.Range(0,pixels).Any(i=>Math.Abs(At(oldLegacy,3,i,frame)-At(newLegacy,3,i,frame))>1))
                    throw new InvalidOperationException("Legacy visibility blur changed.");
            var compound=ClipMask.CreatePolygon("compound") with {Feather=0,
                PolygonVertices=new[]{
                    new MaskVertex(.05,.1),new MaskVertex(.55,.1),new MaskVertex(.55,.9),new MaskVertex(.05,.9),
                    new MaskVertex(.2,.3),new MaskVertex(.4,.3),new MaskVertex(.4,.7),new MaskVertex(.2,.7),
                    new MaskVertex(.7,.3),new MaskVertex(.95,.3),new MaskVertex(.95,.7),new MaskVertex(.7,.7)},
                PolygonRingCounts=new[]{4,4,4}};
            var compoundFrame=await Render(ClipMaskFilterBuilder.VideoRaster(new[]{compound},0,depth,"rings_",timing:timing));
            int Alpha(int x,int y)=>At(compoundFrame,3,y*width+x);
            if(Alpha(4,8)<At(original,3,8*width+4)-1 || Alpha(10,8)!=0 ||
                Alpha(26,8)<At(original,3,8*width+26)-1 || Alpha(20,8)!=0)
                throw new InvalidOperationException("Compound mask lost a region or filled a hole at "+depth+" bits.");
            // Exercise the actual production stream with the maximum
            // contour/key/shutter bank; a 128-edge static analytical
            // reference also guards the FFmpeg expression depth fix.
            var anchors=Enumerable.Range(0,64).Select(i=>{
                var a=i*2*Math.PI/64;return new MaskVertex(.45+.28*Math.Cos(a),.5+.35*Math.Sin(a),
                    EdgeFeather:.025);
            }).ToArray();
            var dense=ClipMask.CreatePolygon("dense") with {PolygonVertices=anchors,Feather=.025};
            var analyticDense=await Render(ClipMaskFilterBuilder.Video(new[]{dense},0,depth));
            var staticDense=await Render(ClipMaskFilterBuilder.VideoRaster(new[]{dense},0,depth,"dense_",timing:timing));
            if(Enumerable.Range(0,pixels).Any(i=>Math.Abs(At(analyticDense,3,i)-At(staticDense,3,i))>2))
                throw new InvalidOperationException("128-edge feathered raster differs from balanced analytical reference.");
            var animatedDense=dense with {MotionBlurSeconds=.08,MotionBlurSamples=7,
                PolygonKeys=Enumerable.Range(0,512).Select(i=>new MaskPolygonKey(i*.5/511,
                    anchors.Select(v=>v with {X=v.X+.15*i/511}).ToArray(),Generated:true)).ToArray()};
            var denseGraph=ClipMaskFilterBuilder.VideoRaster(new[]{animatedDense},0,depth,"maxdense_",timing:timing);
            if(denseGraph.Contains("geq=") || !denseGraph.Contains("cv-mask-stream-"))
                throw new InvalidOperationException("Animated dense mask fell back to unbounded expressions.");
            var denseFrames=await Render(denseGraph,frameCount);
            if(!Enumerable.Range(0,pixels).Any(i=>At(denseFrames,3,i,0)!=At(denseFrames,3,i,4)))
                throw new InvalidOperationException("Dense animated coverage did not move.");
            for(var frame=0;frame<frameCount;frame++)
            for(var i=0;i<pixels;i++)
                if(Enumerable.Range(0,3).Any(c=>At(denseFrames,c,i,frame)!=At(baseline,c,i,frame)))
                    throw new InvalidOperationException("Dense coverage modified source colour.");
            // Pixel-level projective acceptance (not just graph hashes).
            // A constant partially transparent source remains unchanged
            // inside, with transparent outside and moving keyed boundaries.
            var pin=CornerPinFilter.Create() with {PolygonVertices=new[]{
                new MaskVertex(.25,.25),new MaskVertex(.75,.25),
                new MaskVertex(.75,.75),new MaskVertex(.25,.75)}};
            var pinned=await Render(CornerPinFilter.Video(new[]{pin},0,depth),frameCount);
            for(var frame=0;frame<frameCount;frame++)
            {
                if(At(pinned,3,8*width+16,frame)!=At(original,3,8*width+16) ||
                    At(pinned,3,1*width+1,frame)!=0 ||
                    Enumerable.Range(0,3).Any(p=>Math.Abs(At(pinned,p,8*width+16,frame)-
                        At(original,p,8*width+16))>1))
                    throw new InvalidOperationException("Pin lost partial alpha, colour or transparent boundary.");
            }
            var animatedPin=CornerPinFilter.ResetPose(pin,.4,.6);
            var animatedFrames=await Render(CornerPinFilter.Video(new[]{animatedPin},0,depth),frameCount);
            if(At(animatedFrames,3,width+1,0)!=0 || At(animatedFrames,3,width+1,4)==0)
                throw new InvalidOperationException("Animated pin failed to reveal newly covered pixels.");
            Console.WriteLine("PASS mask alpha preservation, cached/static and animated raster parity "+depth);
        }
    }

    private static async Task PreparedOpticalFlowProofAsync(string ffmpeg)
    {
        var root=Path.Combine(Path.GetTempPath(),"cv-flow-proof-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var previous=Environment.GetEnvironmentVariable("CRYPTICVIDEO_FFMPEG_DIR");
        try
        {
            if(Path.IsPathFullyQualified(ffmpeg))
                Environment.SetEnvironmentVariable("CRYPTICVIDEO_FFMPEG_DIR",Path.GetDirectoryName(ffmpeg));
            long initialReservation=OpticalReversePreparation.ReservedSpoolBytes;
            foreach(var depth in new[]{8,10})
            {
                string format=depth==8?"yuv420p":"yuv420p10le";
                string source=Path.Combine(root,"source-"+depth+".nut");
                var create=new System.Diagnostics.ProcessStartInfo(ffmpeg)
                {UseShellExecute=false,RedirectStandardError=true,RedirectStandardOutput=true,CreateNoWindow=true};
                foreach(var arg in new[]{"-v","error","-nostdin","-f","lavfi","-i","testsrc2=s=96x64:r=30:d=2",
                    "-vf","format="+format+",select=not(eq(mod(n\\,3)\\,2))","-fps_mode","passthrough",
                    "-c:v","ffv1","-g","1","-pix_fmt",format,source})create.ArgumentList.Add(arg);
                await using(var child=await ChildProcess.StartScheduledAsync(create,"Optical flow fixture",
                    CancellationToken.None,GlobalResourceManager.Priority.Normal))
                {
                    var output=child.Process.StandardOutput.ReadToEndAsync(child.ExecutionToken);
                    await child.Process.WaitForExitAsync(child.ExecutionToken);await output;
                    if(child.Process.ExitCode!=0)throw new IOException(await child.Errors);
                }
                var rate=SequenceFrameRate.Fps30;
                var clip=new RenderClip("VFR precision",source,0,0,17d/30,.611,new ClipEffects(),false,false,"",
                    Array.Empty<ClipKeyframe>(),VideoTransitionKind.None,0,0,AudioTransitionKind.None,0,0,
                    Remap:new ClipTimeRemap(Enabled:true,Reverse:true,FrameInterpolation:TimeRemapInterpolation.OpticalFlow,
                        Points:new[]{new SpeedRampPoint(0,.5)}),
                    ColourInfo:new MediaColourInfo(Detected:depth==8?SourceColourOverride.Rec709:SourceColourOverride.Rec2020Pq,BitDepth:depth));
                var sequence=new RenderSequence(new[]{clip},clip.Duration,SequenceSettings.Default);
                await using var prepared=await OpticalReversePreparation.PrepareAsync(sequence,CancellationToken.None);
                var result=prepared.Sequence.Clips.Single();
                if(!prepared.Changed || !result.PreparedOpticalReverse || result.TimeRemap.Enabled)
                    throw new InvalidOperationException("Optical preparation did not lower the source clock.");
                async Task<string[]> Hash(string path,string? filter)
                {
                    var info=new System.Diagnostics.ProcessStartInfo(ffmpeg)
                    {UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true};
                    foreach(var arg in new[]{"-v","error","-nostdin","-i",path,"-map","0:v:0"})info.ArgumentList.Add(arg);
                    if(filter is not null){info.ArgumentList.Add("-vf");info.ArgumentList.Add(filter);}
                    foreach(var arg in new[]{"-pix_fmt",format,"-fps_mode","passthrough","-f","framehash","-"})info.ArgumentList.Add(arg);
                    return await RunHashProcessAsync(info,17);
                }
                var actual=await Hash(result.SourcePath,null);
                if(depth==8)
                {
                    var expected=await Hash(source,TimeRemapFilterBuilder.Video(clip,rate).TrimEnd(','));
                    if(!expected.SequenceEqual(actual))throw new InvalidOperationException("Lossless reverse spool differs from inline lattice.");
                }
                var media=await FfmpegMediaService.ProbeAsync(result.SourcePath);
                if(media.PixelFormat!=format || media.ColourInfo.BitDepth!=depth)
                    throw new InvalidOperationException("Optical preparation changed source bit depth.");
                long firstReservation=OpticalReversePreparation.ReservedSpoolBytes;
                if(firstReservation<=initialReservation)
                    throw new InvalidOperationException("Completed optical output lost its disk reservation.");
                if(depth==8)
                {
                    // A consumer must not hold the staging writer permit.
                    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(60));
                    await using(var other=await OpticalReversePreparation.PrepareAsync(sequence,timeout.Token))
                    {
                        if(OpticalReversePreparation.ReservedSpoolBytes<=firstReservation ||
                            !File.Exists(result.SourcePath) || !File.Exists(other.Sequence.Clips.Single().SourcePath))
                            throw new InvalidOperationException("Overlapping optical leases lost their retained output.");
                    }
                    if(OpticalReversePreparation.ReservedSpoolBytes!=firstReservation)
                        throw new InvalidOperationException("Retiring second optical lease did not release its reservation.");
                }
                Console.WriteLine("PASS prepared optical flow "+depth+"-bit exact frame count and format");
            }
            if(OpticalReversePreparation.ReservedSpoolBytes!=initialReservation)
                throw new InvalidOperationException("Optical staging leaked a retained disk reservation.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CRYPTICVIDEO_FFMPEG_DIR",previous);
            Directory.Delete(root,true);
        }
    }

    private static async Task OpticalReverseProofAsync(string ffmpeg)
    {
        foreach(var rate in new[]{SequenceFrameRate.Fps30,SequenceFrameRate.Fps29_97})
        foreach(int sourceCount in new[]{1,2,3,20})
        {
            int lastIndex=3*((sourceCount-1)/2)+(sourceCount-1)%2;
            double anchor=SequenceTimecode.SecondsAt(lastIndex,rate);
            int count=Math.Max(1,Math.Min(15,lastIndex*2+1));
            var clip=new RenderClip("VFR reverse","unused",0,0,SequenceTimecode.SecondsAt(count,rate),anchor,
                new ClipEffects(),false,false,"",Array.Empty<ClipKeyframe>(),VideoTransitionKind.None,0,0,
                AudioTransitionKind.None,0,0,Remap:new ClipTimeRemap(Enabled:true,Reverse:true,
                    FrameInterpolation:TimeRemapInterpolation.OpticalFlow,Points:new[]{new SpeedRampPoint(0,.5)}));
            async Task<string[]> Render(RenderClip? request,int expected)
            {
                var info=new System.Diagnostics.ProcessStartInfo(ffmpeg)
                {UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true};
                string graph="[0:v]select=not(eq(mod(n\\,3)\\,2)),trim=end_frame="+sourceCount;
                if(request is not null)graph+=","+TimeRemapFilterBuilder.Video(request,rate).TrimEnd(',');
                foreach(var arg in new[]{"-v","error","-nostdin","-filter_complex_threads","1","-f","lavfi","-i",
                    "testsrc2=s=96x64:r="+rate.Ffmpeg+":d=2","-filter_complex",graph+"[v]","-map","[v]",
                    "-fps_mode","passthrough","-f","framehash","-"})
                    info.ArgumentList.Add(arg);
                return await RunHashProcessAsync(info,expected);
            }
            var original=await Render(null,sourceCount);
            var reversed=await Render(clip,count);
            if(original[^1]!=reversed[0])
                throw new InvalidOperationException("Optical reverse lost inclusive source anchor: "+rate.Ffmpeg);
            if(sourceCount>=20)
            {
                await Render(clip with {SourceIn=anchor-.011},count);
                await Render(clip with {Remap=clip.TimeRemap with
                    {Points=new[]{new SpeedRampPoint(0,.5),new SpeedRampPoint(1,1)}}},count);
            }
            Console.WriteLine("PASS optical reverse VFR count and inclusive anchor "+rate.Ffmpeg+" / "+sourceCount);
        }
    }

    private static async Task OpticalShutterProofAsync(string ffmpeg)
    {
        foreach(var rate in new[]{SequenceFrameRate.Fps30,SequenceFrameRate.Fps29_97})
        foreach(int depth in new[]{8,10})
        {
            var format=depth==8?"yuv444p":"yuv444p10le";
            var effect=StackEffectRules.Create(StackEffectKind.OpticalFlowMotionBlur) with {Amount=1};
            var chain=StackEffectFilterBuilder.Video(new[]{effect},bitDepth:depth,motionFlowRate:rate);
            async Task<string[]> Render(int count,bool cut,bool filtered)
            {
                var info=new System.Diagnostics.ProcessStartInfo(ffmpeg)
                {UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true};
                var args=new List<string>{"-v","error","-nostdin","-filter_complex_threads","1","-f","lavfi","-i",
                    (cut?"color=black":"testsrc2")+"=s=64x64:r="+rate.Ffmpeg+":d=1"};
                if(cut) {
                    // color uses color=black:s=... rather than color=black=s=...
                    args[^1]="color=black:s=64x64:r="+rate.Ffmpeg+":d=1";
                    args.AddRange(new[]{"-f","lavfi","-i","color=white:s=64x64:r="+rate.Ffmpeg+":d=1"});
                }
                var setup=cut?"[0:v]trim=end_frame=4[a];[1:v]trim=end_frame=4[b];[a][b]concat=n=2:v=1:a=0,fps="+rate.Ffmpeg:
                    "[0:v]trim=end_frame="+count;
                args.AddRange(new[]{"-filter_complex",setup+",format="+format+(filtered?chain:"")+",format="+format+"[v]",
                    "-map","[v]","-fps_mode","passthrough","-f","framehash","-"});
                foreach(var arg in args)info.ArgumentList.Add(arg);
                return await RunHashProcessAsync(info,count);
            }
            foreach(int count in new[]{1,2,7,8,12})await Render(count,false,true);
            var baseline=await Render(8,true,false);
            var shutter=await Render(8,true,true);
            if(!baseline.SequenceEqual(shutter))
                throw new InvalidOperationException("Optical shutter changed hard-cut position or blended shots at "+rate.Ffmpeg+" / "+depth);
            Console.WriteLine("PASS optical shutter exact counts and cut at "+rate.Ffmpeg+" / "+depth);
        }
    }

    private static async Task<string[]> HashFrames(string ffmpeg, string format, string chain,
        int startFrame = 0, int preroll = 0, int count = 3, bool alpha = false)
    {
        var depth = format.Contains("10") ? 10 : 8;
        var setup = "[0:v]format=" + format;
        if (alpha)
            setup += ",format=" + (depth == 10 ? "gbrap10le" : "gbrap") +
                ",geq=r='r(X,Y)':g='g(X,Y)':b='b(X,Y)':a='if(between(X,18,56)*between(Y,14,46)," +
                (depth == 10 ? "1023" : "255") + ",0)':interpolation=nearest,format=" + format;
        if (startFrame > 0) setup += $",trim=start_frame={startFrame},setpts=PTS-STARTPTS";
        var tail = preroll > 0 ? $",trim=start_frame={preroll},setpts=PTS-STARTPTS" : "";
        var info = new System.Diagnostics.ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { "-v", "error", "-nostdin",
            "-filter_complex_threads", "1", "-f", "lavfi", "-i",
            "testsrc2=s=96x64:r=10:d=2", "-filter_complex",
            setup + chain + tail + ",format=" + format + "[v]",
            "-map", "[v]", "-frames:v", count.ToString(System.Globalization.CultureInfo.InvariantCulture), "-f", "framehash", "-" })
            info.ArgumentList.Add(arg);
        return await RunHashProcessAsync(info, count);
    }

    private static async Task<string[]> RunHashProcessAsync(System.Diagnostics.ProcessStartInfo info, int count)
    {
        using var process = ChildProcess.StartTracked(info,"FFmpeg graph hash regression");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            throw new TimeoutException("Expanded effect FFmpeg graph timed out");
        }
        var output = await stdout;
        var errors = await stderr;
        if (process.ExitCode != 0)
            throw new InvalidOperationException("FFmpeg graph failed: " + errors);
        var hashes = output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !line.StartsWith("#", StringComparison.Ordinal))
            .Select(line => line.Split(',').Last().Trim()).ToArray();
        if (hashes.Length != count)
            throw new InvalidOperationException($"Expected {count} output frame hashes, got {hashes.Length}");
        return hashes;
    }

    // Use the real sequence serializer and its input planning, not just
    // an isolated filter suffix. Both paths render at the same dimensions.
    private static async Task RenderGraphParityAsync(string ffmpeg)
    {
        var folder = Path.Combine(Path.GetTempPath(), "cv-expanded-fx-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var fixture = Path.Combine(folder, "fixture.mkv");
            var make = new System.Diagnostics.ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true
            };
            foreach (var arg in new[] { "-v", "error", "-nostdin", "-f", "lavfi",
                "-i", "testsrc2=s=320x180:r=24:d=3", "-an", "-c:v", "ffv1", fixture })
                make.ArgumentList.Add(arg);
            using (var process = System.Diagnostics.Process.Start(make) ??
                throw new InvalidOperationException("Could not generate temporal fixture"))
            {
                var errors = process.StandardError.ReadToEndAsync();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try { await process.WaitForExitAsync(timeout.Token); }
                catch (OperationCanceledException)
                {
                    try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                    throw;
                }
                if (process.ExitCode != 0) throw new InvalidOperationException(await errors);
            }
            var effect = new[] { StackEffectRules.Create(StackEffectKind.MotionTrails),
                StackEffectRules.Create(StackEffectKind.TemporalShutterBlur),
                StackEffectRules.Create(StackEffectKind.AnimatedFilmGrain) };
            var clip = new RenderClip("fixture", fixture, 0, 0, 2, 1d / 30,
                new ClipEffects(EffectStack: effect), false, false, "",
                Array.Empty<ClipKeyframe>(), VideoTransitionKind.None, 0, 0,
                AudioTransitionKind.None, 0, 0);
            var scene = new RenderSequence(new[] { clip }, 2,
                SequenceSettings.Default with { Width = 320, Height = 180, FrameRate = SequenceFrameRate.Fps30 });
            async Task<string[]> Render(RenderSequence input, bool preview, int count)
            {
                var settings = new ExportSettings("fixture.mp4", "mpeg4", 320, 180, 1000);
                var graph = preview ? TimelinePreviewGraph.VideoFilter(input,
                    renderWidth: 320, renderHeight: 180, outputWidth: 320, outputHeight: 180)
                    : TimelineRenderService.BuildFilterGraph(input, settings, includeAudio: false)
                        .Replace("format=yuv420p[vout]", "format=bgra[vout]", StringComparison.Ordinal);
                var script = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".txt");
                await File.WriteAllTextAsync(script, graph);
                var info = new System.Diagnostics.ProcessStartInfo(ffmpeg)
                {
                    UseShellExecute = false, RedirectStandardOutput = true,
                    RedirectStandardError = true, CreateNoWindow = true
                };
                foreach (var arg in new[] { "-v", "error", "-nostdin", "-filter_complex_threads", "1" })
                    info.ArgumentList.Add(arg);
                TimelineRenderService.AppendExportInputs(info, input);
                foreach (var arg in new[] { "-/filter_complex", script, "-map", "[vout]",
                    "-frames:v", count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "-f", "framehash", "-" }) info.ArgumentList.Add(arg);
                return await RunHashProcessAsync(info, count);
            }
            var full = await Render(scene, false, 60);
            foreach (var at in new[] { 25, 31, 32, 41 })
            {
                var window = TimelinePreviewGraph.ForVideo(TimelinePreviewGraph.Slice(scene, at / 30d, 10 / 30d));
                var preview = await Render(window, true, 10);
                if (!full.Skip(at).Take(10).SequenceEqual(preview))
                    throw new InvalidOperationException("Production mixed-rate export/preview temporal graph parity failed at " + at);
            }
            Console.WriteLine("PASS production export/preview temporal graph parity");
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
