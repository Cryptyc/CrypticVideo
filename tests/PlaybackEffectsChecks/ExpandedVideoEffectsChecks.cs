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
            StackEffectKind.AdaptiveSharpen };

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

    // Opt-in integration test against the executable supplied by the caller.
    // Unlike the ordinary headless checks, this actually executes the
    // production-generated filter graphs on synthetic frames.
    public static async Task RunFfmpegAsync(string ffmpeg)
    {
        foreach (var format in new[] { "rgba", "yuva444p10le", "yuv420p10le" })
        {
            var baseline = await HashFrames(ffmpeg, format, "");
            foreach (var kind in Kinds)
            {
                var effect = StackEffectRules.Create(kind);
                var chain = StackEffectFilterBuilder.Video(new[] { effect }, 3);
                var actual = await HashFrames(ffmpeg, format, chain);
                if (actual.SequenceEqual(baseline))
                    throw new InvalidOperationException(kind + " produced no pixel changes in " + format);
                if (actual.Length != baseline.Length)
                    throw new InvalidOperationException(kind + " changed frame count in " + format);
                Console.WriteLine("PASS " + format + " " + kind);
            }

            var glow = StackEffectRules.Create(StackEffectKind.Glow);
            var animated = glow with { AmountKeys = new[] {
                new StackAmountKeyframe(0, .2), new StackAmountKeyframe(1, .8) } };
            var source = SourceProcessingService.Video(null, new[] { glow }, 3);
            var stack = StackEffectFilterBuilder.Video(new[] { animated, animated }, 3);
            var full = await HashFrames(ffmpeg, format, source + stack);
            var repeated = await HashFrames(ffmpeg, format, source + stack);
            if (full.Length != baseline.Length || !full.SequenceEqual(repeated))
                throw new InvalidOperationException("Animated/source duplicate graph not deterministic: " + format);
            Console.WriteLine("PASS source + animated duplicate glow " + format);
        }
    }

    private static async Task<string[]> HashFrames(string ffmpeg, string format, string chain)
    {
        var info = new System.Diagnostics.ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { "-v", "error", "-nostdin",
            "-filter_complex_threads", "1", "-f", "lavfi", "-i",
            "testsrc2=s=96x64:r=2:d=1.5", "-filter_complex",
            "[0:v]format=" + format + chain + ",format=" + format + "[v]",
            "-map", "[v]", "-frames:v", "3", "-f", "framehash", "-" })
            info.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(info) ??
            throw new InvalidOperationException("Could not start FFmpeg");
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
        if (hashes.Length != 3)
            throw new InvalidOperationException("Expected three output frame hashes");
        return hashes;
    }
}
