using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Composites a video layer with a blend mode instead of laying it over the
/// layers below.
/// <para>
/// FFmpeg's <c>blend</c> filter mixes two same-sized frames and ignores the
/// top frame's alpha, so the layer is first placed on a transparent canvas
/// the size of the sequence (keeping its position, zoom and rotation).
/// The colours of that canvas are blended with the composite below, then
/// the result is laid over the composite using the layer's own alpha as the
/// mask. Opacity, masks, keys, fades and transitions therefore still decide
/// where the blend applies and how strongly, as they do for Normal.
/// </para>
/// <para>
/// Blending runs on planar RGB, converted losslessly from the compositor's
/// 8-bit RGBA. HDR timelines composite in 10-bit YUV, where these formulas
/// do not mean the same thing, so there a blended clip is laid over as
/// Normal; the inspector says so.
/// </para>
/// </summary>
internal static class BlendFilterBuilder
{
    /// <summary>Whether <paramref name="mode"/> changes how this graph composites the layer.</summary>
    public static bool Applies(ClipBlendMode mode, VideoColourSpace working, bool cuda) =>
        mode != ClipBlendMode.Normal && !cuda && !VideoColourManagement.Hdr(working);

    /// <summary>FFmpeg's name for each mode.</summary>
    public static string FfmpegMode(ClipBlendMode mode) => mode switch
    {
        ClipBlendMode.Multiply => "multiply",
        ClipBlendMode.Screen => "screen",
        ClipBlendMode.Overlay => "overlay",
        ClipBlendMode.SoftLight => "softlight",
        ClipBlendMode.HardLight => "hardlight",
        ClipBlendMode.Add => "addition",
        ClipBlendMode.Subtract => "subtract",
        ClipBlendMode.Difference => "difference",
        ClipBlendMode.Lighten => "lighten",
        ClipBlendMode.Darken => "darken",
        ClipBlendMode.ColorDodge => "dodge",
        ClipBlendMode.ColorBurn => "burn",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Normal is an ordinary overlay.")
    };

    /// <summary>
    /// FFmpeg's blend formulas take the base (the layers below) as the first
    /// input, except dodge and burn, which take the blend layer first. Feeding
    /// those two the other way round gives the usual definitions: dodge
    /// brightens the base by the layer, burn darkens it.
    /// </summary>
    private static bool LayerFirst(ClipBlendMode mode) =>
        mode is ClipBlendMode.ColorDodge or ClipBlendMode.ColorBurn;

    /// <summary>Display names, in <see cref="ClipBlendMode"/> order.</summary>
    public static string[] Names { get; } =
    {
        "Normal", "Multiply", "Screen", "Overlay", "Soft light", "Hard light",
        "Add", "Subtract", "Difference", "Lighten", "Darken", "Colour dodge", "Colour burn"
    };

    /// <summary>
    /// Filters that read <c>[base{layer}]</c> and <c>[video{layer}]</c> and
    /// write <c>[base{layer + 1}]</c>, like the ordinary overlay they replace.
    /// <paramref name="placement"/> is the overlay's <c>x=…:y=…:</c> for the
    /// layer; <paramref name="overlayOptions"/> its timing options.
    /// </summary>
    public static string Composite(ClipBlendMode mode, int layer, string placement,
        int canvasWidth, int canvasHeight, string frameRate, string seconds,
        string overlayOptions, bool transparentBase = false)
    {
        var l = layer;
        if (transparentBase)
        {
            // W3C source-over blend: C's = (1-ab)*Cs + ab*B(Cb,Cs).
            // Interpolate straight RGB by the backdrop alpha, then apply
            // the original top coverage using ordinary straight-alpha overlay.
            return
                $"color=c=black@0:s={canvasWidth}x{canvasHeight}:r={frameRate}:d={seconds},format=rgba[blendcanvas{l}];" +
                $"[blendcanvas{l}][video{l}]overlay={placement}{overlayOptions},split=2[blendtop{l}][blendalpha{l}];" +
                $"[blendalpha{l}]alphaextract[blendmask{l}];" +
                $"[base{l}]split=3[blendunder{l}][blendbelow{l}][blendbackalpha{l}];" +
                $"[blendbackalpha{l}]alphaextract,format=gbrp[blendbackmask{l}];" +
                $"[blendbelow{l}]format=gbrp[blendbelowrgb{l}];" +
                $"[blendtop{l}]format=gbrp,split=2[blendtoprgb{l}][blendoriginal{l}];" +
                (LayerFirst(mode) ? $"[blendtoprgb{l}][blendbelowrgb{l}]" : $"[blendbelowrgb{l}][blendtoprgb{l}]") +
                $"blend=all_mode={FfmpegMode(mode)}:shortest=1[blendmixed{l}];" +
                $"[blendoriginal{l}][blendmixed{l}][blendbackmask{l}]maskedmerge,format=rgba[blendcorrected{l}];" +
                $"[blendcorrected{l}][blendmask{l}]alphamerge[blendlayer{l}];" +
                $"[blendunder{l}][blendlayer{l}]overlay=x=0:y=0:{overlayOptions}[base{l+1}];";
        }
        return
            // The layer, positioned on a transparent canvas the size of the sequence.
            $"color=c=black@0:s={canvasWidth}x{canvasHeight}:r={frameRate}:d={seconds},format=rgba[blendcanvas{l}];" +
            $"[blendcanvas{l}][video{l}]overlay={placement}{overlayOptions}," +
            $"split=2[blendtop{l}][blendalpha{l}];" +
            $"[blendalpha{l}]alphaextract[blendmask{l}];" +
            // Its colours mixed with the composite below.
            $"[base{l}]split=2[blendunder{l}][blendbelow{l}];" +
            $"[blendbelow{l}]format=gbrp[blendbelowrgb{l}];" +
            $"[blendtop{l}]format=gbrp[blendtoprgb{l}];" +
            (LayerFirst(mode)
                ? $"[blendtoprgb{l}][blendbelowrgb{l}]"
                : $"[blendbelowrgb{l}][blendtoprgb{l}]") +
            $"blend=all_mode={FfmpegMode(mode)}:shortest=1," +
            $"format=rgba[blendmixed{l}];" +
            // Applied only where, and as strongly as, the layer is visible.
            $"[blendmixed{l}][blendmask{l}]alphamerge[blendlayer{l}];" +
            $"[blendunder{l}][blendlayer{l}]overlay=x=0:y=0:{overlayOptions}[base{l + 1}];";
    }
}
