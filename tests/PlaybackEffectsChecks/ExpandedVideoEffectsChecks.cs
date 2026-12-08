using CrypticVideo.Models;
using CrypticVideo.Services;

internal static class ExpandedVideoEffectsChecks
{
    public static void Run()
    {
        var kinds = new[] { StackEffectKind.DirectionalMotionBlur,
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
            StackEffectKind.AdaptiveSharpen };
        void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
        Require((int)StackEffectKind.AudioLowPass == 14, "legacy enum changed");
        foreach (var kind in kinds)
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
            var chain = StackEffectFilterBuilder.Video(new[] { effect });
            Require(chain.Length > 0 && chain.StartsWith(","), "missing filter " + kind);
            Require(StackEffectFilterBuilder.Video(new[] { effect with { Enabled = false } }) == "",
                "bypass not neutral " + kind);
            Require(StackEffectFilterBuilder.Video(new[] { effect with { Amount = 0 } }) == "",
                "zero amount not neutral " + kind);
            var animated = effect with { AmountKeys = new[] {
                new StackAmountKeyframe(0, min), new StackAmountKeyframe(2, max) } };
            var animatedGraph = StackEffectFilterBuilder.Video(new[] { animated, animated }, 5, 1);
            Require(animatedGraph.Contains("fxLow5_0") && animatedGraph.Contains("fxLow5_1") &&
                animatedGraph.Contains("T+1"), "duplicate animation lost order or time " + kind);
            var sourceGraph = SourceProcessingService.Video(null, new[] { animated }, 5);
            Require(sourceGraph.Contains("fxLowsource5_0") &&
                !sourceGraph.Contains("fxLow5_0"), "source and clip labels collide " + kind);
            var roundTrip = System.Text.Json.JsonSerializer.Deserialize<StackEffect>(
                System.Text.Json.JsonSerializer.Serialize(animated));
            Require(roundTrip is not null && roundTrip.Kind == kind &&
                StackEffectRules.IsValid(roundTrip, false) && roundTrip.AmountKeys?.Count == 2,
                "effect serialization failed " + kind);
        }
        var glow = StackEffectRules.Create(StackEffectKind.Glow);
        var repeated = StackEffectFilterBuilder.Video(new[] { glow, glow }, 9);
        Require(repeated.Contains("expanded9_0original") &&
            repeated.Contains("expanded9_1original"), "multi-pass labels collide");
        var keyed = glow with { AmountKeys = new[] {
            new StackAmountKeyframe(0, .2), new StackAmountKeyframe(2, .8) } };
        var branches = StackEffectFilterBuilder.Video(new[] { keyed }, 9);
        Require(branches.Contains("expanded9_0looriginal") &&
            branches.Contains("expanded9_0hioriginal"), "animated endpoint labels collide");
    }
}
