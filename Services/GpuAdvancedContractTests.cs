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
        Require(Marshal.SizeOf<GpuLayerConstants>() == 352,
            "Managed native/HLSL shader uniform ABI must be 352 bytes.");

        var adjustment = Adjustment();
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
            bool rejected = false;
            try
            {
                GpuCompositePlan.Build(Sequence(spatial with { Effects = spatial.Effects with
                {
                    EffectStack = new[] { StackEffectRules.Create(kind) with
                    { AmountKeys = new[] { new StackAmountKeyframe(0, 0),
                        new StackAmountKeyframe(4, StackEffectRules.Range(kind).Default) } } }
                } }), Array.Empty<MediaAsset>());
            }
            catch (NotSupportedException) { rejected = true; }
            Require(rejected, "Nonlinear animated spatial endpoints need software parity.");
        }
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
        Require(temporalRejected, "Temporal effects must not disappear in native GPU rendering.");
        Require(graph.Evaluate(-1).Times[0] == -1 &&
            graph.Evaluate(6).Times[0] == -1,
            "Adjustment stage must obey clip visibility intervals.");

        var tooMany = adjustment with
        {
            Effects = adjustment.Effects with
            {
                Masks = new[]
                {
                    new ClipMask("mask1"),
                    new ClipMask("mask2")
                }
            }
        };
        var rejected = false;
        try { GpuCompositePlan.Build(Sequence(tooMany),
            Array.Empty<MediaAsset>()); }
        catch (NotSupportedException) { rejected = true; }
        Require(rejected,
            "Multiple native masks must fail closed to FFmpeg.");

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
