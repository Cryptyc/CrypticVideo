using System.Runtime.InteropServices;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// No GPU or native DLL required: contract checks for Phase 5 graph
/// lowering, shader ABI, animated masks/transitions and unsupported-feature
/// fallback. Actual HLSL compilation/device import must still be run on
/// Windows by the native smoke test.
/// </summary>
internal static class GpuAdvancedContractTests
{
    private static int _cases;

    private static void Require(bool condition, string reason)
    {
        if (!condition)
            throw new InvalidOperationException(
                "Phase 5 GPU advanced graph contract failed: " + reason);
        _cases++;
    }

    private static RenderSequence Sequence(params RenderClip[] clips) =>
        new(clips, clips.Max(c => c.Start + c.Duration),
            SequenceSettings.Default);

    private static RenderClip Adjustment() =>
        new("Shader adjustment", "", 0, 0, 4, 0,
            new ClipEffects(
                Grade: new ColorGrade(Exposure: .4,
                    Contrast: 1.12, Saturation: .8),
                EffectStack: new StackEffect[]
                {
                    new("gray", StackEffectKind.Grayscale, .7),
                    new("sepia", StackEffectKind.Sepia, .25,
                        AmountKeys: new[]
                        {
                            new StackAmountKeyframe(0,0),
                            new StackAmountKeyframe(4,.8)
                        })
                },
                Masks: new[]
                {
                    new ClipMask("polygon", ClipMaskShape.Polygon,
                        Feather: .015,
                        PolygonVertices: new[]
                        {
                            new MaskVertex(.2,.2),new MaskVertex(.8,.2),
                            new MaskVertex(.8,.8),new MaskVertex(.2,.8)
                        })
                }),
            false, false, "", Array.Empty<ClipKeyframe>(),
            VideoTransitionKind.Dissolve, .5, .5,
            AudioTransitionKind.None, 0, 0,
            IsAdjustmentLayer: true);

    public static string Run()
    {
        _cases = 0;
        Require(Marshal.SizeOf<GpuLayerConstants>() == GpuLayerConstants.AbiBytes,
            "Managed native/HLSL shader uniform ABI must be 65376 bytes.");

        // Same compact ABI layout as the native compute shader. Validate
        // each plane, reject incomplete or invalid samples, and check RGB
        // parade orientation against the CPU reference for a red pixel.
        var redPixel = ColorScopeAnalyzer.Analyze(new byte[] { 0, 0, 255, 255 }, 1, 1);
        Require(redPixel.Red[255] == 1 && redPixel.Green[0] == 1 &&
            redPixel.Blue[0] == 1 && redPixel.ParadeRed![0] == 1 &&
            redPixel.ParadeGreen![95 * 96] == 1 &&
            redPixel.ParadeBlue![95 * 96] == 1, "RGB parade orientation");
        var packed = redPixel.Red.Concat(redPixel.Green).Concat(redPixel.Blue)
            .Concat(redPixel.Luma).Concat(redPixel.Waveform).Concat(redPixel.Vectorscope)
            .Concat(redPixel.ParadeRed!).Concat(redPixel.ParadeGreen!)
            .Concat(redPixel.ParadeBlue!).Append(redPixel.SampleCount).ToArray();
        var decodedScopes = ColorScopeAnalyzer.FromNativeBins(packed);
        Require(decodedScopes is not null && decodedScopes.SampleCount == 1 &&
            decodedScopes.ParadeRed!.SequenceEqual(redPixel.ParadeRed!),
            "native scope buffer layout");
        Require(ColorScopeAnalyzer.FromNativeBins(packed[..^1]) is null,
            "reject truncated native scope buffer");
        packed[255] = 0;
        Require(ColorScopeAnalyzer.FromNativeBins(packed) is null,
            "reject partial native scope plane");
        packed[255] = 1;
        packed[0] = -1;
        Require(ColorScopeAnalyzer.FromNativeBins(packed) is null,
            "reject negative native scope count");

        foreach (var nits in new[] { 0d, 1, 100, 203, 1000, 4000, 10000 })
            Require(Math.Abs(HdrScopeMath.PqToNits(HdrScopeMath.NitsToPq(nits))-nits)<.001,
                "ST2084 luminance round trip");
        Require(Math.Abs(HdrScopeMath.NitsToPq(100)-.5080784)<.000001 &&
            Math.Abs(HdrScopeMath.NitsToPq(1000)-.7518271)<.000001,"ST2084 known reference values");
        Require(HdrScopeMath.HlgNeutralToNits(0,1000)==0 &&
            Math.Abs(HdrScopeMath.HlgNeutralToNits(.5,1000)-50.697)<.01 &&
            Math.Abs(HdrScopeMath.HlgNeutralToNits(.75,1000)-203.15)<.5 &&
            Math.Abs(HdrScopeMath.HlgNeutralToNits(1,1000)-1000)<.01,
            "BT.2100 HLG reference neutral patches");
        Require(HdrScopeMath.PassesTenBitParity(new byte[]{0,2,255,3},new byte[]{1,2,255,3}),
            "10-bit delivery comparison");
        Require(!HdrScopeMath.PassesTenBitParity(new byte[]{0,2},new byte[]{0,3}),
            "10-bit delivery cannot silently pass clipped data");
        var yuv=new byte[12]; var wrongChroma=new byte[12]; wrongChroma[8]=30;
        Require(HdrScopeMath.PassesTenBitYuv420Parity(yuv,yuv,2,2) &&
            !HdrScopeMath.PassesTenBitYuv420Parity(yuv,wrongChroma,2,2) &&
            !HdrScopeMath.PassesTenBitYuv420Parity(yuv,yuv,3,2),
            "each HDR delivery plane must independently pass ten-bit fidelity");

        var adjustment = Adjustment();
        using(var writer=new DenseSubjectCodec.Writer())
        {
            writer.Add(0,Enumerable.Repeat((byte)0,DenseSubjectCodec.Pixels).ToArray());
            writer.Add(2,Enumerable.Repeat((byte)255,DenseSubjectCodec.Pixels).ToArray());
            var dense=adjustment with { Effects=adjustment.Effects with { Masks=new[]{
                new ClipMask("dense",ClipMaskShape.DenseSubject,Feather:0,DenseMatte:writer.Finish()) } } };
            var evaluated=GpuCompositePlan.Build(Sequence(dense),Array.Empty<MediaAsset>()).Evaluate(1);
            var payload=GpuDenseMaskFrame.Get(evaluated.Layers,evaluated.Times);
            Require(payload?.Count==1 && evaluated.Layers[0].MaskBank[0].X==4 &&
                payload.Pack().All(v=>v==32768),"Dense alpha plan packing and 16-bit interpolation.");
            bool denseCopyRejected=false;
            try { GpuDenseMaskFrame.Get(evaluated.Layers.ToArray(),evaluated.Times); }
            catch(InvalidOperationException){denseCopyRejected=true;}
            Require(denseCopyRejected,"Copied native constants cannot silently lose dense alpha.");
        }
        var graph = GpuCompositePlan.Build(Sequence(adjustment),
            Array.Empty<MediaAsset>());
        Require(graph.Layers.Count == 1 &&
            graph.Layers[0].IsAdjustment &&
            graph.SourcePaths[0] == "",
            "Adjustments must have no decoder source.");
        var frame = graph.Evaluate(2);
        Require(frame.Times.Length == 1 && frame.Times[0] == 0 &&
            frame.Layers[0].Operation.X == 1,
            "Adjustment stage must execute over the accumulated video frame.");
        Require(frame.Layers[0].Operation.Y == 4 &&
            frame.Layers[0].Colour.Y > .39f &&
            frame.Layers[0].Polygon0.X > 0 &&
            frame.Layers[0].Polygon1.Z > 0,
            "HLSL shader must receive polygon coordinates and exposure.");
        Require(frame.Layers[0].Effect0.X == 1 &&
            frame.Layers[0].Effect1.X == 2 &&
            frame.Layers[0].Effect1.Y > 0,
            "Up to four ordered effect-stack entries must retain automation.");
        // A sliced preview keeps full mask curves and uses MaskLocalStart
        // to evaluate the original clock. Future keys must not force CPU fallback.
        var animatedMask=adjustment with {
            VideoTransition=VideoTransitionKind.None,VideoFadeIn=0,VideoFadeOut=0,
            Effects=adjustment.Effects with { Masks=new[]{
                new ClipMask("window",Track:new[]{
                    new MaskTrackPoint(0,.2,.5),new MaskTrackPoint(4,.8,.5) })
            }}
        };
        var window=TimelinePreviewGraph.Slice(Sequence(animatedMask),1,1);
        var windowBank=GpuCompositePlan.Build(window,Array.Empty<MediaAsset>()).Evaluate(.5).Layers[0];
        Require(window.Clips[0].FullMaskDuration==4 &&
            Math.Abs(windowBank.MaskBank[4].X-.425f)<1e-5,
            "sliced native preview rejected future mask keys or evaluated the wrong clock");
        var analytic = adjustment with
        {
            Effects = adjustment.Effects with { Grade = new ColorGrade(), EffectStack = new[] {
                StackEffectRules.Create(StackEffectKind.Vignette) with
                    { Parameter1 = .3, Parameter2 = .6 },
                StackEffectRules.Create(StackEffectKind.LensFlare) with
                    { AmountKeys = new[] { new StackAmountKeyframe(0, 0),
                        new StackAmountKeyframe(4, 1) } }
            } }
        };
        var analyticFrame = GpuCompositePlan.Build(Sequence(analytic),
            Array.Empty<MediaAsset>()).Evaluate(2).Layers[0];
        Require(analyticFrame.Effect0.X == 10 &&
            Math.Abs(analyticFrame.Effect0.Z - .3f) < 1e-5 &&
            Math.Abs(analyticFrame.Effect0.W - .6f) < 1e-5 &&
            analyticFrame.Effect1.X == 11 &&
            Math.Abs(analyticFrame.Effect1.Y - .5f) < 1e-5,
            "Native analytic effects must retain their controls and automation.");
        foreach (var kind in new[] { StackEffectKind.DirectionalMotionBlur,
            StackEffectKind.ChromaticAberration, StackEffectKind.RadialBlur,
            StackEffectKind.Displacement })
        {
            var spatial = analytic with { Effects = analytic.Effects with
            {
                Grade = new ColorGrade(), EffectStack = new[] { StackEffectRules.Create(kind) }
            } };
            var constants = GpuCompositePlan.Build(Sequence(spatial),
                Array.Empty<MediaAsset>()).Evaluate(2).Layers[0].Effect0;
            Require(constants.X is >= 12 and <= 15 && constants.Y > 0,
                "Expanded native spatial opcode or amount missing: " + kind);
            bool spatialRejected = false;
            try
            {
                GpuCompositePlan.Build(Sequence(spatial with { Effects = spatial.Effects with
                {
                    EffectStack = new[] { StackEffectRules.Create(kind) with
                    { AmountKeys = new[] { new StackAmountKeyframe(0, 0),
                        new StackAmountKeyframe(4, StackEffectRules.Range(kind).Default) } } }
                } }), Array.Empty<MediaAsset>());
            }
            catch (NotSupportedException) { spatialRejected = true; }
            Require(!spatialRejected, "Ordered animated spatial endpoints can coexist with mask geometry.");
        }
        var ordered = analytic with { Effects = analytic.Effects with {
            Masks = Array.Empty<ClipMask>(),
            EffectStack = new[] {
                StackEffectRules.Create(StackEffectKind.Vignette),
                StackEffectRules.Create(StackEffectKind.Glow),
                StackEffectRules.Create(StackEffectKind.Displacement),
                StackEffectRules.Create(StackEffectKind.Halation)
            }
        }};
        var orderedPlan = GpuCompositePlan.Build(Sequence(ordered), Array.Empty<MediaAsset>());
        var orderedFrame = orderedPlan.Evaluate(2).Layers[0];
        Require(orderedPlan.Layers[0].OrderedEffects && orderedFrame.AdvancedColour.W == 1 &&
            orderedFrame.Effect0.X == 10 && orderedFrame.Effect1.X == 17 &&
            orderedFrame.Effect1.Z == 8 && orderedFrame.Effect2.X == 15 &&
            orderedFrame.Effect3.X == 18, "Ordered native effect passes preserve stack order and radius.");
        var qualifierGrade = SecondaryColourSlots.With(new ColorGrade(Secondary:
            new SecondaryColourCorrection(Hue: 350, HueShift: 120)), 2,
            new SecondaryColourCorrection(Hue: 120, HueShift: 120));
        var qualified = ordered with { Effects = ordered.Effects with { Grade = qualifierGrade } };
        var qualifiedPlan = GpuCompositePlan.Build(Sequence(qualified), Array.Empty<MediaAsset>());
        var qualifierFrame = qualifiedPlan.Evaluate(2).Layers[0];
        Require(qualifierFrame.AdvancedColour.W == 1 &&
            qualifierFrame.OrderedStack[0].Value.X == 32 &&
            qualifierFrame.OrderedStack[1].Value.Z == 120 &&
            qualifierFrame.OrderedStack[2].Value.X == 10,
            "Native HSL qualifiers must precede the ordinary stack in slot order.");
        var mixed = GpuCompositePlan.Build(Sequence(qualified with { Effects = qualified.Effects with {
            Grade = qualifierGrade with { Exposure = .3 } }}), Array.Empty<MediaAsset>()).Evaluate(2).Layers[0];
        Require(Math.Abs(mixed.Colour.Y-.3f)<1e-5 && mixed.OrderedStack[0].Value.X==32,
            "Supported primary correction must precede native secondaries.");
        var secondaryLook = StackEffectRules.Create(StackEffectKind.ColourLook, qualifierGrade) with { Amount = .5 };
        var lookSecondaryFrame = GpuCompositePlan.Build(Sequence(qualified with { Effects = qualified.Effects with {
            EffectStack = new[] { secondaryLook, StackEffectRules.Create(StackEffectKind.Vignette) } }}),
            Array.Empty<MediaAsset>()).Evaluate(2).Layers[0];
        Require(lookSecondaryFrame.OrderedStack[2].Value.X == 27 &&
            lookSecondaryFrame.OrderedStack[3].Value.X == 32 &&
            lookSecondaryFrame.OrderedStack[3].Second.Z == 60 &&
            lookSecondaryFrame.OrderedStack[4].Value.X == 32 &&
            lookSecondaryFrame.OrderedStack[5].Value.X == 10,
            "Static Colour Look secondary slots must follow its own primary pass and scale with look strength.");
        var curveDescriptor=NativeAdvancedGrade.Curves(new RgbCurves(MasterMid:.07,RedHigh:-.03,BlueLow:.02));
        Require(curveDescriptor.Value.X==34 && Math.Abs(curveDescriptor.Value.Z-.07f)<1e-6 &&
            Math.Abs(curveDescriptor.First.Z+.03f)<1e-6 && Math.Abs(curveDescriptor.Flags.Y-.02f)<1e-6,
            "Native curve descriptor preserves master and all channels.");
        var wheelDescriptor=NativeAdvancedGrade.Wheels(new ThreeWayWheels(Gain:new ColorWheelValue(X:.5)));
        Require(wheelDescriptor.Value.X==33 && wheelDescriptor.Flags.Y>0 && wheelDescriptor.Flags.Z<0 &&
            wheelDescriptor.Flags.W<0, "Native gain wheel preserves all channels.");
        var advancedGrade=qualifierGrade with { Curves=new RgbCurves(MasterMid:.06),
            Wheels=new ThreeWayWheels(Lift:new ColorWheelValue(Level:.1)) };
        bool advancedPreviewRefused=false;
        try { GpuCompositePlan.Build(Sequence(qualified with { Effects=qualified.Effects with { Grade=advancedGrade } }),
            Array.Empty<MediaAsset>()); }
        catch(NotSupportedException){advancedPreviewRefused=true;}
        Require(advancedPreviewRefused,"Unqualified native advanced grading must not silently enter live preview.");
        string lutFixture=Path.Combine(Path.GetTempPath(),"cv-lut-"+Guid.NewGuid().ToString("N")+".cube");
        try
        {
            File.WriteAllText(lutFixture,"LUT_3D_SIZE 2\n0 0 0\n1 0 0\n0 1 0\n1 1 0\n0 0 1\n1 0 1\n0 1 1\n1 1 1\n");
            var lut=NativeAdvancedGrade.StageLut(lutFixture);
            var same=NativeAdvancedGrade.StageLut(lutFixture);
            Require(lut.Value.X==35 && lut.Value.Y==2 && lut.First==same.First && lut.Second==same.Second,
                "Native LUT content identity is stable.");
            var stages=NativeAdvancedGrade.Stages(advancedGrade with { CubeLutPath=lutFixture },1,
                new Dictionary<string,GpuOrderedEffect>{{lutFixture,lut}}).ToArray();
            Require(stages.Select(s=>s.Value.X).SequenceEqual(new float[]{33,34,32,32,35}),
                "Native advanced stages must preserve wheels, curves, secondary and LUT order.");
            File.AppendAllText(lutFixture,"0 0 0\n");
            bool badLut=false;
            try{NativeAdvancedGrade.StageLut(lutFixture);}catch(NotSupportedException){badLut=true;}
            Require(badLut,"Malformed native LUT must fail closed.");
        }
        finally {File.Delete(lutFixture);}
        var effectMasked=ordered with { Effects=ordered.Effects with {
            Masks=new[]{new ClipMask("fx", Application:MaskApplication.Effects)} }};
        Require(GpuCompositePlan.Build(Sequence(effectMasked),Array.Empty<MediaAsset>()).Layers[0].OrderedEffects,
            "Ordered effects mask uses original unfiltered source and filtered raster.");
        var graded=ordered with { Effects=ordered.Effects with {
            Grade=new ColorGrade(Enabled:true,Exposure:.25), EffectPreset=ClipEffectPreset.Grayscale }};
        var gradedFrame=GpuCompositePlan.Build(Sequence(graded),Array.Empty<MediaAsset>()).Evaluate(2).Layers[0];
        Require(gradedFrame.SpatialEffects.Z==1 && gradedFrame.Colour.W==1 &&
            Math.Abs(gradedFrame.Colour.Y-.25f)<1e-5,"Ordered preset and grade prepass constants.");
        var visibility = ordered with { Effects = ordered.Effects with { Masks = analytic.Effects.Masks }};
        Require(GpuCompositePlan.Build(Sequence(visibility), Array.Empty<MediaAsset>()).Layers[0].OrderedEffects,
            "Visibility masks must remain available after ordered raster processing.");
        var extraKinds = new[] { StackEffectKind.FilmGrain, StackEffectKind.AnimatedFilmGrain,
            StackEffectKind.LensDistortion, StackEffectKind.NoiseReduction, StackEffectKind.Pixelation,
            StackEffectKind.EdgeDetection, StackEffectKind.TiltShift, StackEffectKind.AdaptiveSharpen,
            StackEffectKind.ColourLook };
        for (int i=0; i<extraKinds.Length; i++)
        {
            var effect = StackEffectRules.Create(extraKinds[i]);
            if (extraKinds[i] == StackEffectKind.ColourLook)
                effect = effect with { Grade = new ColorGrade(Enabled:true, Exposure:.25) };
            var candidate = ordered with { Effects = ordered.Effects with { EffectStack = new[] { effect } } };
            var candidatePlan = GpuCompositePlan.Build(Sequence(candidate), Array.Empty<MediaAsset>());
            var candidateFrame = candidatePlan.Evaluate(2).Layers[0];
            Require(candidatePlan.Layers[0].OrderedEffects && candidateFrame.Effect0.X == 19+i,
                "New GPU effect opcode: " + extraKinds[i]);
            if (extraKinds[i] == StackEffectKind.AnimatedFilmGrain)
                Require(candidateFrame.Effect0.W == 48, "Animated grain clock must use clip-local time.");
            if (extraKinds[i] == StackEffectKind.ColourLook)
                Require(Math.Abs(candidateFrame.OrderedStack[0].First.X-.25f)<1e-5, "Colour Look grade packing.");
        }
        var legacyGrain=StackEffectRules.Create(StackEffectKind.FilmGrain) with { GrainHashVersion=0 };
        Require(StackEffectFilterBuilder.Video(new[]{legacyGrain}).Contains("sin("),"Legacy grain appearance retained.");
        var newGrain=StackEffectRules.Create(StackEffectKind.FilmGrain);
        Require(newGrain.GrainHashVersion==1 && StackEffectFilterBuilder.Video(new[]{newGrain}).Contains("65521"),
            "New grain uses shared integer hash.");
        bool legacyRejected=false;
        try { GpuCompositePlan.Build(Sequence(ordered with { Effects=ordered.Effects with { EffectStack=new[]{legacyGrain} }}),Array.Empty<MediaAsset>()); }
        catch(NotSupportedException){legacyRejected=true;}
        Require(legacyRejected,"Legacy grain must not silently change appearance on GPU.");
        var secondary=StackEffectRules.Create(StackEffectKind.Vignette) with {
            Parameter1Keys=new[]{new StackAmountKeyframe(0,.2),new StackAmountKeyframe(4,.8)},
            Parameter2Keys=new[]{new StackAmountKeyframe(0,.3),new StackAmountKeyframe(4,.7)} };
        Require(StackEffectRules.IsValid(secondary,false) &&
            Math.Abs(StackEffectAutomation.Evaluate(secondary,2,1)-.5)<1e-6 &&
            Math.Abs(StackEffectAutomation.Evaluate(StackEffectAutomation.Rebase(secondary,1,2),1,2)-.5)<1e-6,
            "Secondary keyframe range, evaluation and trim.");
        var secondaryPlan=GpuCompositePlan.Build(Sequence(ordered with { Effects=ordered.Effects with {
            EffectStack=new[]{secondary} }}),Array.Empty<MediaAsset>());
        var secondaryFrame=secondaryPlan.Evaluate(2).Layers[0];
        Require(secondaryFrame.AdvancedColour.W==1 && secondaryFrame.OrderedStack[0].Flags.X==1 && Math.Abs(secondaryFrame.Effect0.Z-.5f)<1e-6 &&
            Math.Abs(secondaryFrame.OrderedStack[0].First.Z-.2f)<1e-6 && Math.Abs(secondaryFrame.OrderedStack[0].Second.Y-.7f)<1e-6,
            "GPU secondary endpoint ranges and animation flags.");
        var cropped=StackEffectAutomation.Rebase(secondary,1,2);
        Require(cropped.Parameter1Endpoints is { Low:.2,High:.8 } && cropped.Parameter2Endpoints is { Low:.3,High:.7 } &&
            StackEffectRules.IsValid(cropped,false), "Trimming retains the original nonlinear appearance endpoints.");
        var hold=secondary with { Parameter1Keys=new[]{new StackAmountKeyframe(0,.2,KeyframeEasing.Hold),new StackAmountKeyframe(4,.8)} };
        var held=StackEffectAutomation.Rebase(hold,1,3);
        Require(Math.Abs(StackEffectAutomation.Evaluate(held,2.9,1)-.2)<1e-6 &&
            Math.Abs(StackEffectAutomation.Evaluate(held,3,1)-.8)<1e-6,"Trimmed hold key must not become a ramp.");
        var croppedPlan=GpuCompositePlan.Build(Sequence(ordered with { Effects=ordered.Effects with { EffectStack=new[]{cropped} }}),Array.Empty<MediaAsset>());
        Require(Math.Abs(croppedPlan.Evaluate(1).Layers[0].OrderedStack[0].First.Z-.2f)<1e-6,"GPU retains cropped endpoint basis.");
        var exposure=StackEffectRules.Create(StackEffectKind.Exposure) with {
            AmountKeys=new[]{new StackAmountKeyframe(0,-2),new StackAmountKeyframe(4,2)} };
        var exposurePlan=GpuCompositePlan.Build(Sequence(ordered with { Effects=ordered.Effects with {
            EffectStack=new[]{exposure} }}),Array.Empty<MediaAsset>());
        var exposureFrame=exposurePlan.Evaluate(2).Layers[0];
        Require(exposureFrame.AdvancedColour.W==1 && exposureFrame.OrderedStack[0].Flags.X==1 && exposureFrame.Effect0.Y==0 &&
            exposureFrame.OrderedStack[0].First.X==-2 && exposureFrame.OrderedStack[0].First.Y==2,
            "Nonlinear exposure animation must blend endpoint appearances, not evaluate zero stops at its midpoint.");
        var longStack=Enumerable.Range(0,StackEffectRules.MaxPerClip).Select(i=>
            StackEffectRules.Create(StackEffectKind.Vignette) with { Id="long"+i }).ToArray();
        longStack[^1]=secondary;
        var longPlan=GpuCompositePlan.Build(Sequence(ordered with { Effects=ordered.Effects with {
            EffectStack=longStack, Masks=analytic.Effects.Masks }}),Array.Empty<MediaAsset>());
        var longFrame=longPlan.Evaluate(2).Layers[0];
        Require(longFrame.OrderedStack[31].Value.X==10 && longFrame.OrderedStack[31].Flags.X==1 &&
            longFrame.Operation.Z>0,"Full 32-entry stack and independent animated mask constants.");
        var lookAnimated=StackEffectRules.Create(StackEffectKind.ColourLook,new ColorGrade(Enabled:true,Exposure:.5)) with {
            AmountKeys=new[]{new StackAmountKeyframe(0,0),new StackAmountKeyframe(4,1)} };
        var lookPlan=GpuCompositePlan.Build(Sequence(ordered with { Effects=ordered.Effects with {
            EffectStack=new[]{lookAnimated},Masks=analytic.Effects.Masks }}),Array.Empty<MediaAsset>());
        var lookFrame=lookPlan.Evaluate(2).Layers[0];
        Require(lookFrame.Operation.Z>0 && lookFrame.OrderedStack[0].Flags.X==1 &&
            lookFrame.OrderedStack[0].Flags.Y==0 && lookFrame.OrderedStack[0].Flags.Z==1 &&
            Math.Abs(lookFrame.OrderedStack[0].First.X-.5f)<1e-6,"Masked animated look retains both grade and endpoint metadata.");
        var secondaryGraph=StackEffectFilterBuilder.Video(new[]{secondary});
        Require(secondaryGraph.Contains("blend=all_expr") && secondaryGraph.Contains("pa0_0"),
            "Secondary keyframes must build endpoint appearance branches.");
        Require(!StackEffectRules.IsValid(secondary with { Kind=StackEffectKind.Blur },false),
            "Unsupported secondary keyframe slot must be rejected.");
        var temporalRejected = false;
        try
        {
            GpuCompositePlan.Build(Sequence(analytic with
            {
                Effects = analytic.Effects with { EffectStack = new[] {
                    StackEffectRules.Create(StackEffectKind.MotionTrails) } }
            }), Array.Empty<MediaAsset>());
        }
        catch (NotSupportedException) { temporalRejected = true; }
        Require(temporalRejected, "Temporal adjustment effects must not disappear in native GPU rendering.");
        var temporalPath=Path.Combine(Path.GetTempPath(),"cv-temporal-"+Guid.NewGuid().ToString("N")+".mp4");
        try
        {
            File.WriteAllBytes(temporalPath,new byte[]{0});
            var clip=ordered with { IsAdjustmentLayer=false, IsStillImage=false, SourcePath=temporalPath,
                SourceIn=1, StableVideoClock=true, Fit=CanvasFit.Fit,
                Effects=ordered.Effects with { EffectStack=new[] {
                    StackEffectRules.Create(StackEffectKind.MotionTrails),
                    StackEffectRules.Create(StackEffectKind.Vignette) } }};
            // Use aligned edit points at the default sequence cadence.
            var rate=Sequence(clip).FrameRate;
            clip=clip with { SourceIn=SequenceTimecode.SecondsAt(30,rate), Duration=SequenceTimecode.SecondsAt(120,rate) };
            var asset=new MediaAsset { FilePath=temporalPath, HasVideo=true, Width=1920, Height=1080,
                FramesPerSecond=rate.Value, NominalFramesPerSecond=rate.Value };
            var temporalPlan=GpuCompositePlan.Build(Sequence(clip),new[]{asset});
            var initial=temporalPlan.Evaluate(0).Layers[0];
            var later=temporalPlan.Evaluate(SequenceTimecode.SecondsAt(6,rate)).Layers[0];
            var noTemporal=clip with { StableVideoClock=false, Effects=clip.Effects with { EffectStack=Array.Empty<StackEffect>() } };
            Require(!GpuLivePlanCompatibility.CanSwap(GpuCompositePlan.Build(Sequence(noTemporal),new[]{asset}),temporalPlan),
                "Strict clock change must reopen decoder state.");
            Require(temporalPlan.Evaluate(SequenceTimecode.SecondsAt(6,rate)-.1/rate.Value).Layers[0].Effect0.W==4 &&
                temporalPlan.Evaluate(SequenceTimecode.SecondsAt(1,rate)-.1/rate.Value).Layers[0].Effect0.W==1,
                "Native clock uses same rounded frame as transport.");
            Require(initial.Effect0.X==28 && initial.Effect0.W==0 && later.Effect0.W==4 &&
                later.Additional.W==1 && later.Effect1.X==10, "Exact temporal preroll clock and start clamp.");
            var parameters=new[]{later};
            ProfessionalViewerPolicy.ApplyGpuMonitor(parameters,new[]{1d},(ViewerSignalMode)1,.9);
            Require(parameters[0].Additional.W==1,"Monitoring must preserve exact decoder clock.");
        }
        finally { File.Delete(temporalPath); }
        Require(graph.Evaluate(-1).Times[0] == -1 &&
            graph.Evaluate(6).Times[0] == -1,
            "Adjustment stage must obey clip visibility intervals.");

        var tooMany = adjustment with
        {
            Effects = adjustment.Effects with
            {
                Masks = new[]
                {
                    ClipMask.CreatePolygon("curve").EditVertexAt(0,0,v=>v with { OutY=-.2, EdgeFeather=.04 }),
                    new ClipMask("cut", CombineMode:MaskCombineMode.Subtract, MotionBlurSeconds:.08, MotionBlurSamples:7,
                        Track:new[]{new MaskTrackPoint(0,.2,.5),new MaskTrackPoint(4,.8,.5)}),
                    new ClipMask("effect", Application:MaskApplication.Effects),
                    new ClipMask("intersect", CombineMode:MaskCombineMode.Intersect, Inverted:true)
                }
            }
        };
        var bank = GpuCompositePlan.Build(Sequence(tooMany),
            Array.Empty<MediaAsset>()).Evaluate(2).Layers[0];
        Require(bank.Operation.Z==4 && bank.MaskBank[0].W==
            tooMany.Effects.Masks![0].TessellationPlan(1920).Sum() &&
            bank.MaskBank[1].Y==1 && bank.MaskBank[2].Z==1 &&
            bank.MaskBank[3].Y==2 && bank.MaskBank[3].W==-1 &&
            Math.Abs(bank.MaskBank[8].Z-.025f)<1e-6 &&
            bank.MaskBank[4].X<.22f && bank.MaskBank[4].Z>.78f &&
            bank.MaskBank[521].X==1 && bank.MaskBank[1041].X==1 &&
            bank.MaskBank[525].X<bank.MaskBank[5].X &&
            bank.MaskBank[1045].X>bank.MaskBank[5].X &&
            bank.MaskBank[520].X==0 && bank.MaskBank[3121].X==1 &&
            bank.MaskBank[3125].X>bank.MaskBank[5].X,
            "Native ordered mask bank, curved contour and variable feather.");
        var pinPath=Path.Combine(Path.GetTempPath(),"cv-pin-"+Guid.NewGuid().ToString("N")+".png");
        try
        {
            // Planning only; native capture exercises the actual PNG decode.
            File.WriteAllBytes(pinPath,new byte[]{0});
            var pin=CornerPinFilter.EditCorner(CornerPinFilter.Create(),2,0,.2,.15,4);
            var pinned=adjustment with {IsAdjustmentLayer=false,IsStillImage=true,
                SourcePath=pinPath,Fit=CanvasFit.Stretch,VideoTransition=VideoTransitionKind.None,
                VideoFadeIn=0,VideoFadeOut=0,Effects=new ClipEffects(Masks:new[]{pin})};
            var plan=GpuCompositePlan.Build(Sequence(pinned),Array.Empty<MediaAsset>());
            var slice=TimelinePreviewGraph.Slice(Sequence(pinned),1,1);
            var slicedPlan=GpuCompositePlan.Build(slice,Array.Empty<MediaAsset>());
            var constants=plan.Evaluate(1.5).Layers[0];
            var sliceConstants=slicedPlan.Evaluate(.5).Layers[0];
            var h=CornerPinFilter.MapAt(pin,1.5);
            Require(constants.Operation.Y==-1 && constants.Operation.Z==0 &&
                constants.Polygon0==sliceConstants.Polygon0 && constants.Polygon1==sliceConstants.Polygon1 &&
                Math.Abs(constants.Polygon0.X-h.A)<1e-5 &&
                Math.Abs(constants.Polygon1.Z-h.G)<1e-5,"native pin packing or sliced clock mismatch");
            var softwareOnly=pinned with {Effects=pinned.Effects with {Masks=new[]{pin,new ClipMask("visibility")}}};
            bool refused=false;
            try{GpuCompositePlan.Build(Sequence(softwareOnly),Array.Empty<MediaAsset>());}
            catch(NotSupportedException){refused=true;}
            Require(refused,"unsupported pre-warp mask order silently admitted");
            var disabled=pinned with {Fit=CanvasFit.Fit,Effects=new ClipEffects(Masks:new[]{pin with {Enabled=false}})};
            Require(GpuCompositePlan.Build(Sequence(disabled),Array.Empty<MediaAsset>()).Evaluate(1).Layers[0].Operation.Y==0,
                "disabled pin still warped the source");
        }
        finally{File.Delete(pinPath);}
        var compound=ClipMask.CreatePolygon("compound") with {Feather=0,
            PolygonVertices=new[]{new MaskVertex(.1,.1),new MaskVertex(.5,.1),new MaskVertex(.5,.9),new MaskVertex(.1,.9),
                new MaskVertex(.2,.2),new MaskVertex(.4,.2),new MaskVertex(.4,.8),new MaskVertex(.2,.8)},
            PolygonRingCounts=new[]{4,4}};
        var compoundBank=GpuCompositePlan.Build(Sequence(adjustment with {Effects=adjustment.Effects with {
            Masks=new[]{compound}}}),Array.Empty<MediaAsset>()).Evaluate(2).Layers[0];
        Require(compoundBank.MaskBank[0].W==8 && compoundBank.MaskBank[11].W==1 &&
            compoundBank.MaskBank[15].W==5 && compoundBank.MaskBank[12].W==6,
            "GPU compound ring successor indices were not packed correctly.");
        var rejected = false;
        try {
            GpuCompositePlan.Build(Sequence(tooMany with { Effects=tooMany.Effects with {
                Masks=tooMany.Effects.Masks!.Append(new ClipMask("overflow")).ToArray()
            } }),Array.Empty<MediaAsset>());
        } catch(NotSupportedException) { rejected=true; }
        Require(rejected,"Mask bank must reject more than four masks.");

        rejected = false;
        try
        {
            var hdr = Sequence(adjustment) with
            {
                ColourSettings = new ColourManagementSettings(
                    WorkingSpace: VideoColourSpace.Rec2020Pq)
            };
            GpuCompositePlan.Build(hdr, Array.Empty<MediaAsset>());
        }
        catch (NotSupportedException) { rejected = true; }
        Require(rejected,
            "Unconverted HDR scene must never be interpreted as native SDR.");

        // Planning-only fixture: this does not claim to decode fake media.
        var hdrPath=Path.Combine(Path.GetTempPath(),"cv-hdr-"+Guid.NewGuid().ToString("N")+".mp4");
        try
        {
            File.WriteAllBytes(hdrPath,new byte[]{0});
            foreach(var profile in new[]{VideoColourSpace.Rec2020Pq,VideoColourSpace.Rec2020Hlg})
            {
                var info=new MediaColourInfo(Detected:profile==VideoColourSpace.Rec2020Pq?
                    SourceColourOverride.Rec2020Pq:SourceColourOverride.Rec2020Hlg,BitDepth:10);
                var clip=adjustment with {IsAdjustmentLayer=false,IsStillImage=false,
                    SourcePath=hdrPath,Effects=new ClipEffects(),Fit=CanvasFit.Fit,
                    VideoTransition=VideoTransitionKind.None,VideoFadeIn=0,VideoFadeOut=0,ColourInfo=info};
                var asset=new MediaAsset {FilePath=hdrPath,HasVideo=true,Width=1920,Height=1080,
                    ColourInfo=info,DurationSeconds=4,
                    FramesPerSecond=Sequence(clip).FrameRate.Value,
                    NominalFramesPerSecond=Sequence(clip).FrameRate.Value,
                    VariableFrameCadence=false};
                var sequence=Sequence(clip) with {ColourSettings=new ColourManagementSettings(WorkingSpace:profile)};
                var native=GpuCompositePlan.Build(sequence,new[]{asset},nativeHdr:true);
                Require(native.NativeHdrProfile==profile && native.Layers.Count==1,
                    "explicit matching HDR plan admitted");
                var monitor = GpuCompositePlan.BuildHdrMonitor(sequence, new[]{asset}, 1920, 1080);
                var delivery = GpuCompositePlan.Build(sequence, new[]{asset}, nativeHdr:true,
                    deliveryCanvas:true, deliveryWidth:1920, deliveryHeight:1080);
                Require(monitor.NativeHdrProfile==profile && monitor.ExactFramePlayback &&
                    monitor.Layers[0].DeliveryGeometry is not null &&
                    Equals(monitor.Layers[0].DeliveryGeometry, delivery.Layers[0].DeliveryGeometry),
                    "HDR monitor uses the delivery source raster");
                var monitorFrame = monitor.Evaluate(0);
                var deliveryFrame = delivery.EvaluateExport(0, sequence.FrameRate);
                Require(monitorFrame.Times.SequenceEqual(deliveryFrame.Times) &&
                    monitorFrame.Layers[0].Operation.Y == deliveryFrame.Layers[0].Operation.Y &&
                    monitorFrame.Layers[0].Operation.Y == -2,
                    "HDR monitor evaluates the same frame and raster operation as delivery");
                var hdrGraded=clip with {Effects=new ClipEffects(
                    Grade:new ColorGrade(Enabled:true,Exposure:.25,Saturation:.8),
                    EffectStack:new[]{StackEffectRules.Create(StackEffectKind.Grayscale)})};
                var gradedSequence=Sequence(hdrGraded) with {ColourSettings=sequence.ColourSettings};
                Require(NativeGpuPrerender.CanCacheHdr(gradedSequence) &&
                    NativeGpuPrerender.HdrCandidate(gradedSequence) is null,
                    "Complex HDR graph is software-cache eligible independently of native admission");
                Require(NativeGpuExportService.HasExactVideoEdits(sequence) &&
                    !NativeGpuExportService.HasExactVideoEdits(sequence with
                    {Clips=new[]{clip with {SourceIn=.5/sequence.FramesPerSecond}}}),
                    "Fractional HDR native source in-point must be rejected");
                Require(NativeGpuExportService.HasExactVideoCadence(asset,sequence.FrameRate) &&
                    !NativeGpuExportService.HasExactVideoCadence(new MediaAsset
                    {HasVideo=true,FramesPerSecond=asset.FramesPerSecond,
                        NominalFramesPerSecond=asset.NominalFramesPerSecond,VariableFrameCadence=null},sequence.FrameRate),
                    "Unknown source cadence cannot authorise exact HDR native delivery");
                var gradedPlan=GpuCompositePlan.Build(gradedSequence,new[]{asset},nativeHdr:true,deliveryCanvas:true,
                    deliveryWidth:1920,deliveryHeight:1080);
                bool gradeRefused=false;
                try {GpuCompositePlan.BuildHdrMonitor(gradedSequence,new[]{asset},1920,1080);}
                catch(NotSupportedException){gradeRefused=true;}
                Require(gradeRefused,"Live HDR rejects unqualified grading");
                Require(gradedPlan.Layers[0].OrderedEffects,"HDR delivery retains ordered grade and effect stages");
                var secondaryHdr = new ColorGrade(Secondary: new SecondaryColourCorrection(HueShift: 120));
                foreach (var effects in new[] { new ClipEffects(Grade: secondaryHdr),
                    new ClipEffects(EffectStack: new[] { StackEffectRules.Create(StackEffectKind.ColourLook, secondaryHdr) }) })
                {
                    var secondaryCandidate=Sequence(clip with {Effects=effects}) with {ColourSettings=sequence.ColourSettings};
                    bool refused=false;
                    try { GpuCompositePlan.Build(secondaryCandidate,new[]{asset},nativeHdr:true,
                        deliveryCanvas:true,deliveryWidth:1920,deliveryHeight:1080); }
                    catch(NotSupportedException){refused=true;}
                    Require(refused,"Unqualified base and stacked HDR secondaries must fail closed.");
                }
                var hdrAdjustment=adjustment with {Effects=new ClipEffects(
                    Grade:new ColorGrade(Enabled:true,Saturation:.75)),
                    Keyframes=Array.Empty<ClipKeyframe>(),VideoTransition=VideoTransitionKind.None,
                    VideoFadeIn=0,VideoFadeOut=0,TrackIndex=0};
                var adjustedSequence=Sequence(clip with {TrackIndex=2},hdrAdjustment) with
                    {ColourSettings=sequence.ColourSettings};
                var adjustedPlan=GpuCompositePlan.Build(adjustedSequence,new[]{asset},nativeHdr:true,deliveryCanvas:true,
                    deliveryWidth:1920,deliveryHeight:1080);
                Require(adjustedPlan.Layers.Any(l=>l.IsAdjustment && l.OrderedEffects) &&
                    adjustedPlan.SourcePaths.Any(p=>p==""),"HDR adjustment is source-free and ordered");
                var wrapper=clip with {SourcePath="",NestedSequence=sequence,Effects=new ClipEffects(),
                    Keyframes=Array.Empty<ClipKeyframe>(),SourceIn=0,Start=0,Duration=sequence.DurationSeconds};
                var wrapped=Sequence(wrapper) with {ColourSettings=sequence.ColourSettings};
                Require(ReferenceEquals(NativeHdrNestedPlan.Flatten(wrapped),sequence),
                    "Neutral nested wrapper preserves the original video snapshot");
                bool nestedRejected=false;
                try { NativeHdrNestedPlan.Flatten(Sequence(wrapper,clip) with {ColourSettings=sequence.ColourSettings}); }
                catch(NotSupportedException) { nestedRejected=true; }
                Require(nestedRejected,"Nested sibling compositing cannot be flattened");
                Require(NativeHdrQualityPolicy.Select(sequence,PreviewResolutionMode.Performance)==(960,540),
                    "HDR performance mode uses the bounded preview raster");
                var alphaGraph=ClipIntermediateRender.Graph(new ClipIntermediateRender.Window(sequence,0,
                    (int)Math.Round(sequence.DurationSeconds*sequence.FramesPerSecond),0),1920);
                Require(alphaGraph.Contains("mergeplanes",StringComparison.Ordinal) &&
                    alphaGraph.Contains("yuva444p10le",StringComparison.Ordinal),
                    "Independent HDR alpha graph preserves working transfer and coverage");
                byte[] alphaExpected={0,2,0,2,0,2,0,2};
                byte[] alphaActual={0,2,0,2,0,2,0,2};
                Require(HdrScopeMath.PassesTenBitAlphaParity(alphaExpected,alphaActual,1,1),
                    "Identical HDR colour and alpha pass parity");
                alphaActual[6]=8;
                Require(!HdrScopeMath.PassesTenBitAlphaParity(alphaExpected,alphaActual,1,1),
                    "HDR alpha mismatch must fail parity");
                // One fixed decoder table: live stages disappear completely
                // in the cached interval, including source-free adjustments.
                var cachedClip=clip with {Start=1,Duration=1,SourceIn=0};
                var cachedPlan=GpuCompositePlan.BuildHdrMonitor(sequence with {Clips=new[]{cachedClip}},
                    new[]{asset},1920,1080);
                var persistent=GpuCompositePlan.CombineHdrCache(monitor,new[]{cachedPlan});
                Require(persistent.Evaluate(.5).Times[0]>=0 && persistent.Evaluate(.5).Times[1]<0 &&
                    persistent.Evaluate(1).Times[0]<0 && persistent.Evaluate(1).Times[1]>=0 &&
                    persistent.Evaluate(2).Times[0]>=0 && persistent.Evaluate(2).Times[1]<0,
                    "Persistent HDR cached/live frame selection uses exact half-open intervals");
                var cachedOnly=GpuCompositePlan.CombineHdrCache(null,new[]{cachedPlan});
                var schedule=NativeHdrCachePlayback.BuildSchedule(120,new[]{(30,60),(90,120)},cachedOnly,false);
                Require(schedule.Length==4 && schedule[0].First==0 && schedule[0].End==30 &&
                    schedule[0].Plan is null && ReferenceEquals(schedule[1].Plan,cachedOnly) &&
                    schedule[1].First==30 && schedule[1].End==60 &&
                    schedule[2].First==60 && schedule[2].End==90 && schedule[2].Plan is null &&
                    schedule[3].First==90 && schedule[3].End==120 &&
                    ReferenceEquals(schedule[3].Plan,cachedOnly),
                    "Partial complex HDR cache spans cover only exact intervals; software owns every gap");
                var liveSchedule=NativeHdrCachePlayback.BuildSchedule(120,new[]{(30,60)},persistent,true);
                Require(liveSchedule.All(s=>ReferenceEquals(s.Plan,persistent)) &&
                    !liveSchedule[0].Cached && liveSchedule[1].Cached && !liveSchedule[2].Cached,
                    "Eligible live HDR and cached spans share one persistent renderer");
                var budget=NativeGpuPrerender.HdrTileBudget(2L*1024*1024*1024,3840,2160,180);
                Require(budget.Scratch==3840L*2160*3*NativeGpuExportService.MaximumParitySamples &&
                    budget.Payload*2+budget.Scratch<=2L*1024*1024*1024,
                    "HDR tile staging allowance includes both encoded payloads and parity spool");
                bool diskRefused=false;
                try {NativeGpuPrerender.HdrTileBudget(budget.Scratch,3840,2160,180);}
                catch(IOException){diskRefused=true;}
                Require(diskRefused,"HDR tile cannot start without parity and payload allowance");
                Require(NativeGpuExportService.ParityScratchBytes(960,540,3,true)==0,
                    "Small parity proofs retain their memory-only path");
                var resized=persistent.ResizeHdrMonitor(960,540);
                Require(resized.Evaluate(1).Times.SequenceEqual(persistent.Evaluate(1).Times) &&
                    resized.Layers.All(l=>l.DeliveryGeometry?.RasterWidth==960),
                    "HDR startup downshift preserves source selection and raster identity");
                var maskedGrade=gradedPlan.Layers[0] with {Masks=adjustment.Effects.Masks!,
                    DeliveryGeometry=GpuDeliveryGeometry.Create(sequence.Settings,3840,2160,1920,1080,CanvasFit.Fit)};
                bool budgetRefused=false;
                try {GpuCompositePlan.ValidateHdrScratchBudget(new[]{maskedGrade},3840,2160,profile);}
                catch(NotSupportedException){budgetRefused=true;}
                Require(budgetRefused,"UHD FP16 grade and mask scratch must be preflighted");
                // FFmpeg 7.1.5 neutral fixture (limited-range Y codes), not
                // a substitute for Windows shader/device parity.
                foreach(var patch in new (double Signal,int Pq,int Hlg)[]{(.25,305,259),(.5,428,454),(.75,511,618),(1d,573,721)})
                {
                    Require(Math.Abs(64+876*HdrScopeMath.SdrNeutralToHdr(patch.Signal,203,false)-patch.Pq)<=1 &&
                        Math.Abs(64+876*HdrScopeMath.SdrNeutralToHdr(patch.Signal,203,true)-patch.Hlg)<=1,
                        "SDR display-gamma conversion matches neutral zscale fixture");
                }
                // Saturated Rec.709 primaries after linear Rec.2020 conversion,
                // measured against the 203-nit zscale reference.
                foreach(var primary in new (double R,double G,double B,int Y,int U,int V)[]
                    {(.627404,.069097,.016391,401,405,687),
                     (.329283,.919540,.088013,646,350,446),
                     (.043313,.011362,.895595,239,765,537)})
                {
                    double r=HdrScopeMath.ReferenceSignalFromNits(primary.R*203,true);
                    double g=HdrScopeMath.ReferenceSignalFromNits(primary.G*203,true);
                    double b=HdrScopeMath.ReferenceSignalFromNits(primary.B*203,true);
                    double y=.2627*r+.678*g+.0593*b;
                    Require(Math.Abs(64+876*y-primary.Y)<=1 &&
                        Math.Abs(512+896*(b-y)/(2*(1-.0593))-primary.U)<=1 &&
                        Math.Abs(512+896*(r-y)/(2*(1-.2627))-primary.V)<=1,
                        "HLG saturated primaries require the component-wise reference transfer");
                }
                bool mismatchRejected=false;
                try { GpuCompositePlan.BuildHdrMonitor(sequence, new[]{new MediaAsset {
                    FilePath=hdrPath, HasVideo=true, Width=1920, Height=1080,
                    ColourInfo=new MediaColourInfo(), DurationSeconds=4,
                    FramesPerSecond=sequence.FrameRate.Value,
                    NominalFramesPerSecond=sequence.FrameRate.Value, VariableFrameCadence=false
                }}, 1920,1080); }
                catch(NotSupportedException){mismatchRejected=true;}
                Require(mismatchRejected,"HDR monitor rejects mismatched source metadata");
                // Source metadata is explicit, per layer, and independent of the output transfer.
                var sdr = new MediaColourInfo(Detected:SourceColourOverride.Rec709,BitDepth:8);
                var other = new MediaColourInfo(Detected:profile==VideoColourSpace.Rec2020Pq?
                    SourceColourOverride.Rec2020Hlg:SourceColourOverride.Rec2020Pq,BitDepth:10);
                foreach (var sourceInfo in new[]{sdr,other})
                {
                    var mixedClip=clip with { ColourInfo=sourceInfo };
                    var mixedSequence=Sequence(mixedClip) with { ColourSettings=sequence.ColourSettings };
                    var mixedAsset=new MediaAsset { FilePath=hdrPath,HasVideo=true,Width=1920,Height=1080,
                        ColourInfo=sourceInfo,DurationSeconds=4,FramesPerSecond=sequence.FramesPerSecond,
                        NominalFramesPerSecond=sequence.FramesPerSecond,VariableFrameCadence=false };
                    bool mixedRefused=false;
                    try {GpuCompositePlan.BuildHdrMonitor(mixedSequence,new[]{mixedAsset},1920,1080);}
                    catch(NotSupportedException){mixedRefused=true;}
                    Require(mixedRefused,"Unqualified mixed transfer must not reach live HDR presentation");
                    var mixedTransferPlan=GpuCompositePlan.Build(mixedSequence,new[]{mixedAsset},nativeHdr:true,deliveryCanvas:true,
                        deliveryWidth:1920,deliveryHeight:1080);
                    Require(mixedTransferPlan.NativeHdrProfile==profile &&
                        mixedTransferPlan.HdrSourceProfiles().SequenceEqual(new[]{(int)sourceInfo.Profile}),
                        "explicit source transfer survives parity-gated HDR delivery planning");
                    var header=NativeExportWorker.Header(mixedTransferPlan.SourcePaths,1920,1080,"fixture.mp4",
                        true,sequence.FrameRate.Numerator,sequence.FrameRate.Denominator,20000,120,
                        (int)profile,geometry:mixedTransferPlan.Layers.Select(l=>l.DeliveryGeometry).ToArray(),
                        hdrSourceProfiles:mixedTransferPlan.HdrSourceProfiles(),hdrPeakNits:1000,sdrWhiteNits:203);
                    Require(BitConverter.ToInt32(header,header.Length-12)==1000 &&
                        BitConverter.ToInt32(header,header.Length-8)==203 &&
                        BitConverter.ToInt32(header,header.Length-4)==(int)sourceInfo.Profile,
                        "HDR worker header preserves luminance and source transfer");
                }
                Require(NativeGpuPrerender.HdrCandidate(sequence) is { } candidate &&
                    candidate.Clips.All(c=>!c.HasAudio),"static HDR intermediate retains video-only input");
                Require(NativeGpuPrerender.HdrCandidate(sequence with
                {
                    Clips=new[]{clip with {StableVideoClock=true}}
                }) is null,"HDR intermediate rejects unsupported source timing");
                var wrongClock = sequence with
                {
                    Clips = new[] { clip with { StableVideoClock = true } }
                };
                bool clockRejected = false;
                try { GpuCompositePlan.Build(wrongClock,new[]{asset},nativeHdr:true); }
                catch (NotSupportedException) { clockRejected = true; }
                Require(clockRejected,"native HDR plan bypassed the stable-source clock restriction");
                foreach(var invalid in new[]{
                    clip with {ColourInfo=info with {BitDepth=8}},
                    clip with {ColourInfo=info with {Override=info.Detected}},
                    clip with {ColourInfo=new MediaColourInfo()},
                    clip with {Effects=new ClipEffects(Grade:new ColorGrade(Exposure:1))},
                    clip with {SoftwareEffectTimeOffset=.25}
                })
                {
                    bool refused=false;
                    try {GpuCompositePlan.Build(Sequence(invalid) with {ColourSettings=sequence.ColourSettings},
                        new[]{asset},nativeHdr:true);}
                    catch(NotSupportedException){refused=true;}
                    Require(refused,"HDR native plan must fail closed for unsupported media/effects");
                }
            }
        }
        finally {File.Delete(hdrPath);}

        rejected = false;
        try
        {
            var excessive = Sequence(Enumerable.Range(0, 13).Select(i =>
                adjustment with { Name = "stage" + i }).ToArray());
            GpuCompositePlan.Build(excessive, Array.Empty<MediaAsset>());
        }
        catch (NotSupportedException) { rejected = true; }
        Require(rejected,
            "GPU pipeline must enforce maximum 12 ordered effect stages.");

        var prepared = GpuAdvancedPreparationService.MaximumPreviewSeconds;
        Require(prepared == 300,
            "Hybrid-prepared preview duration must remain bounded.");

        return $"Phase 5 GPU plan checks passed ({_cases} assertions). " +
            "Native HLSL and FFmpeg prepared-preview paths still require " +
            "separate Windows runtime/device and rendered-image QA.";
    }
}
