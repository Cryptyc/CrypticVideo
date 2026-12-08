using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Stateless software video filters shared by all FFmpeg render paths. Spatial
/// sampling is intentional: a still seek must not depend on previous decoded
/// frames. No effect accepts user-supplied filter expressions.
/// </summary>
internal static class ExpandedVideoEffectFilters
{
    private static string N(double value) => ClipEffectFilterBuilder.Number(value);
    private static int Pixels(double value, int min = 1) =>
        Math.Max(min, (int)Math.Round(value, MidpointRounding.AwayFromZero));

    // geq negotiates planar RGB at the input depth (including 10-bit) rather
    // than forcing packed 8-bit RGBA. Explicit alpha and nearest sampling
    // preserve the alpha plane for colour-only effects.
    private static string Rgb(Func<string, string> expression, string alpha = "alpha(X,Y)") =>
        ",geq=r='" + expression("r") + "':g='" + expression("g") +
        "':b='" + expression("b") + "':a='" + alpha + "':interpolation=nearest";

    private static string RgbIdentity => Rgb(c => c + "(X,Y)");

    public static string Build(StackEffectKind kind, double a, string name)
    {
        if (Math.Abs(a) < 1e-6) return "";
        var amount = N(a);
        return kind switch
        {
            StackEffectKind.DirectionalMotionBlur =>
                ",gblur=sigma=" + amount + ":sigmaV=0:planes=7",
            StackEffectKind.Glow => Diffusion(a, name, redOnly: false),
            // No temporal RNG flag: identical frames have identical grain even
            // when decoded in a different window. Alpha strength stays zero.
            StackEffectKind.FilmGrain => RgbIdentity +
                ",noise=c0s=" + Pixels(a) + ":c1s=" + Pixels(a) +
                ":c2s=" + Pixels(a) + ":c0_seed=1234:c1_seed=2345:c2_seed=3456",
            StackEffectKind.ChromaticAberration =>
                ",rgbashift=rh=" + Pixels(a) + ":bh=-" + Pixels(a) + ":edge=smear",
            StackEffectKind.RadialBlur => Rgb(c => Radial(c, a)),
            StackEffectKind.Vignette => Rgb(c =>
                c + "(X,Y)*(1-" + amount +
                "*min(1,2*((X/W-0.5)*(X/W-0.5)+(Y/H-0.5)*(Y/H-0.5))))"),
            StackEffectKind.LensDistortion =>
                ",lenscorrection=k1=" + amount + ":i=bilinear:fc=black@0",
            StackEffectKind.NoiseReduction =>
                ",median=radius=" + Pixels(a) + ":planes=7",
            StackEffectKind.Pixelation =>
                ",pixelize=w=" + Pixels(a) + ":h=" + Pixels(a) + ":planes=7",
            StackEffectKind.EdgeDetection =>
                RgbIdentity + ",sobel=planes=7:scale=" + amount,
            StackEffectKind.Displacement => Displacement(a),
            StackEffectKind.TiltShift => TiltShift(a, name),
            StackEffectKind.Halation => Diffusion(a, name, redOnly: true),
            StackEffectKind.AdaptiveSharpen =>
                ",cas=strength=" + amount + ":planes=7",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }

    private static string Radial(string channel, double strength)
    {
        // Five bounded taps. Their positions depend only on the current frame
        // dimensions and amount, not playback direction or a frame counter.
        var samples = Enumerable.Range(0, 5).Select(i =>
        {
            var t = N(strength * i / 4);
            return channel + "(X+(W/2-X)*" + t + ",Y+(H/2-Y)*" + t + ")";
        });
        return "(" + string.Join("+", samples) + ")/5";
    }

    private static string Displacement(double strength)
    {
        var coordinates = "X+" + N(strength) + "*sin(2*PI*Y/H),Y";
        return Rgb(c => c + "(" + coordinates + ")",
            "alpha(" + coordinates + ")");
    }

    // Each invocation (including the low/high animation endpoints) receives
    // its own graph label. The result is a suffix with one open output.
    private static string Branch(string name, string effect, string merge)
    {
        var id = "expanded" + name;
        return ",split=2[" + id + "original][" + id + "work];[" + id +
            "work]null" + effect + "[" + id + "processed];[" + id +
            "original][" + id + "processed]" + merge + "[" + id +
            "result];[" + id + "result]null";
    }

    private static string Diffusion(double strength, string name, bool redOnly)
    {
        var opacity = N(strength);
        // Planar RGB is G,B,R,A. Screen the soft image over the original.
        // For halation only the red component participates; the original
        // alpha is never brightened or blurred.
        var blend = ",blend=" +
            (redOnly ? "c0_mode=normal:c1_mode=normal:" :
                "c0_mode=screen:c0_opacity=" + opacity +
                ":c1_mode=screen:c1_opacity=" + opacity + ":") +
            "c2_mode=screen:c2_opacity=" + opacity + ":c3_mode=normal:shortest=1";
        return RgbIdentity + Branch(name, ",gblur=sigma=8:planes=7", blend.TrimStart(','));
    }

    private static string TiltShift(double strength, string name)
    {
        // A fixed central focus band, with a smooth linear transition toward
        // the upper and lower edges. Same weights on every colour plane.
        var weight = N(strength) + "*min(1,max(0,(abs(2*Y/H-1)-0.2)/0.6))";
        var expression = "A*(1-(" + weight + "))+B*(" + weight + ")";
        return Branch(name, ",gblur=sigma=10:planes=7",
            "blend=c0_expr='" + expression + "':c1_expr='" + expression +
            "':c2_expr='" + expression + "':c3_expr='A':shortest=1");
    }
}
