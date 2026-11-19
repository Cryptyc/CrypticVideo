using System.Numerics;
using System.Runtime.InteropServices;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Phase 4 typed GPU plan. The existing immutable RenderSequence and its
/// RenderExecutionGraph are authoritative for layer order and dependencies.
/// Fail closed for effects the HLSL backend does not yet implement.
/// Unsupported projects keep the production FFmpeg backend, not an
/// incomplete or visually incorrect GPU approximation.
/// </summary>
internal sealed record GpuCompositeLayer(RenderClip Clip,
    double TrackOpacity, ClipMask? VisibilityMask,
    ColorGrade BasicGrade, bool Grayscale);

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct GpuLayerConstants
{
    public Vector4 Transform;
    public Vector4 Colour;
    public Vector4 Colour2;
    public Vector4 Mask;
    public Vector4 Transition;
    public Vector4 MaskControl;
}

internal sealed class GpuCompositePlan
{
    public const int MaximumVideoSources = 4;
    public IReadOnlyList<GpuCompositeLayer> Layers { get; }
    public IReadOnlyList<string> SourcePaths { get; }
    public string VideoOutputNode { get; }

    private GpuCompositePlan(IReadOnlyList<GpuCompositeLayer> layers,
        string videoOutputNode)
    {
        Layers = Array.AsReadOnly(layers.ToArray());
        SourcePaths = Array.AsReadOnly(
            layers.Select(l => l.Clip.SourcePath).ToArray());
        VideoOutputNode = videoOutputNode;
    }

    public static GpuCompositePlan Build(RenderSequence sequence,
        IReadOnlyList<MediaAsset> media)
    {
        if ((sequence.ColourSettings?.WorkingSpace ?? VideoColourSpace.Rec709) !=
            VideoColourSpace.Rec709)
            throw new NotSupportedException(
                "HDR projects use the existing FFmpeg colour-managed renderer.");
        if (Math.Abs(sequence.Settings.AspectRatio - 16d / 9d) > .001)
            throw new NotSupportedException(
                "Phase 4 GPU compositing currently supports 16:9 SDR sequences.");

        var graph = RenderExecutionGraphBuilder.Build(sequence,
            new RenderGraphRequest(960, 540, VideoColourSpace.Rec709,
                IncludeVideo: true, IncludeAudio: false));
        if (graph.Nodes.Any(n => n.Stage == RenderStage.VideoAdjustment))
            throw new NotSupportedException(
                "Adjustment layers require the full FFmpeg effects backend.");

        var compositeNodes = graph.Nodes.Where(n =>
            n.Stage == RenderStage.VideoComposite).ToArray();
        if (compositeNodes.Length is < 1 or > MaximumVideoSources)
            throw new NotSupportedException(
                "Phase 4 GPU compositing supports 1–4 visible video clips.");

        var list = new List<GpuCompositeLayer>();
        foreach (var node in compositeNodes)
        {
            if (node.Operation is not RenderCompositeOperation composite)
                throw new InvalidOperationException(
                    "A GPU compositing node lacks typed clip/track metadata.");
            var clip = composite.Clip;
            var fx = clip.Effects;
            if (clip.IsAudio || clip.NestedSequence is not null ||
                clip.IsStillImage || clip.IsAdjustmentLayer ||
                clip.PreviewVideoPath is not null ||
                clip.TimeRemap.Enabled ||
                clip.CaptionText is not null ||
                clip.VideoFadeLead > .001 ||
                clip.VideoTransitionEasing != KeyframeEasing.Linear ||
                clip.VideoTransition is not
                    (VideoTransitionKind.None or
                     VideoTransitionKind.Dissolve or
                     VideoTransitionKind.WipeLeft or
                     VideoTransitionKind.WipeRight or
                     VideoTransitionKind.WipeUp or
                     VideoTransitionKind.WipeDown or
                     VideoTransitionKind.WipeDiagonal or
                     VideoTransitionKind.WipeDiagonalReverse) ||
                clip.BlendMode is ClipBlendMode.ColorDodge or
                    ClipBlendMode.ColorBurn ||
                fx.Key is { Mode: not VideoKeyMode.Off } ||
                fx.EffectPreset is not
                    (ClipEffectPreset.None or ClipEffectPreset.Grayscale) ||
                fx.Grade is { Enabled: true } grade &&
                    (!SimpleGrade(grade)) ||
                clip.Keyframes.Any(k => k.Property is not
                    (ClipKeyframeProperty.Rotation or
                     ClipKeyframeProperty.Zoom or
                     ClipKeyframeProperty.PositionX or
                     ClipKeyframeProperty.PositionY or
                     ClipKeyframeProperty.VolumeDb)))
                throw new NotSupportedException(
                    "GPU shader backend cannot reproduce one or more clip effects; " +
                    "use FFmpeg for titles, keying, advanced effects or time remap.");

            if (clip.ColourInfo is { Profile: not VideoColourSpace.Rec709 } ||
                clip.ColourInfo?.FullRange == true || clip.ColourInfo?.Rgb == true)
                throw new NotSupportedException(
                    "HDR and non-standard colour sources require FFmpeg.");

            var effects = fx.EffectStack?.Where(e => e.Enabled).ToArray() ??
                Array.Empty<StackEffect>();
            if (effects.Length > 1 ||
                (effects.Length > 0 &&
                 (fx.EffectPreset != ClipEffectPreset.None ||
                  fx.Grade is { IsNeutral: false })) ||
                effects.Any(e => e.AmountKeys is { Count: > 0 }))
                throw new NotSupportedException(
                    "Ordered/animated effect stacks require the FFmpeg backend.");
            var grade = fx.Grade is { Enabled: true } g ? g : new ColorGrade();
            var grayscale = fx.EffectPreset == ClipEffectPreset.Grayscale;
            if (effects.Length == 1)
            {
                var e = effects[0];
                grade = e.Kind switch
                {
                    StackEffectKind.Grayscale => grade with { Saturation = 1 - e.Amount },
                    StackEffectKind.Exposure => grade with { Exposure = e.Amount },
                    StackEffectKind.Contrast => grade with { Contrast = e.Amount },
                    StackEffectKind.Saturation => grade with { Saturation = e.Amount },
                    StackEffectKind.Gamma => grade with { Gamma = e.Amount },
                    _ => throw new NotSupportedException(
                        "This stack effect is not yet implemented in HLSL.")
                };
            }
            if (!SimpleGrade(grade))
                throw new NotSupportedException(
                    "Advanced colour curves, wheels, LUTs, temperature and tint use FFmpeg.");
            var masks = fx.Masks?.Where(m => m.Enabled).ToArray() ??
                Array.Empty<ClipMask>();
            if (masks.Length > 1 || masks.Any(m =>
                    m.Application != MaskApplication.Clip ||
                    m.Shape is not (ClipMaskShape.Rectangle or ClipMaskShape.Ellipse)))
                throw new NotSupportedException(
                    "Phase 4 implements one clip-alpha rectangle or ellipse mask; " +
                    "polygon and effects-only masks use FFmpeg.");

            // Phase 3 video processor fits the source into an opaque BGRA
            // target. A mismatched source aspect would cover underlying
            // layers with black bars; reject instead of silently misblending.
            var asset = media.FirstOrDefault(m => string.Equals(
                m.FilePath, clip.SourcePath, StringComparison.OrdinalIgnoreCase));
            if (asset is null || asset.IsMissing ||
                asset.Width <= 0 || asset.Height <= 0 ||
                Math.Abs(asset.Width / (double)asset.Height - 16d / 9d) > .005 ||
                asset.RotationDegrees != 0)
                throw new NotSupportedException(
                    "Phase 4 requires available 16:9, non-rotated source media.");
            if (clip.Fit != CanvasFit.Fit)
                throw new NotSupportedException(
                    "Fill/Stretch aspect-ratio changes require the FFmpeg renderer.");

            list.Add(new GpuCompositeLayer(clip,
                composite.Track?.Opacity ?? 1,
                masks.FirstOrDefault(), grade, grayscale));
        }
        return new GpuCompositePlan(list, graph.VideoOutput ??
            throw new InvalidOperationException("The GPU graph has no video output."));
    }

    private static bool SimpleGrade(ColorGrade grade) =>
        !grade.Enabled ||
        (Math.Abs(grade.Temperature) < 1e-6 &&
         Math.Abs(grade.Tint) < 1e-6 &&
         Math.Abs(grade.Shadows) < 1e-6 &&
         Math.Abs(grade.Highlights) < 1e-6 &&
         Math.Abs(grade.Vibrance) < 1e-6 &&
         (grade.Curves?.IsNeutral ?? true) &&
         (grade.Wheels?.IsNeutral ?? true) &&
         string.IsNullOrEmpty(grade.CubeLutPath));

    /// <summary>
    /// Layer payloads are recomputed at the CURRENT AUDIO-MASTER frame time,
    /// using the same keyframe evaluator and clip timebase as the CPU editor.
    /// No editor objects or backend strings are read by native HLSL code.
    /// </summary>
    public (double[] Times, GpuLayerConstants[] Layers) Evaluate(double time)
    {
        var times = new double[Layers.Count];
        var result = new GpuLayerConstants[Layers.Count];
        for (var i = 0; i < Layers.Count; i++)
        {
            var layer = Layers[i];
            var clip = layer.Clip;
            var local = time - clip.Start;
            var active = local >= 0 && local < clip.Duration;
            times[i] = active ? clip.SourceIn + local : -1d;
            if (!active) continue;
            var fx = clip.Effects;
            float Key(ClipKeyframeProperty property) =>
                (float)ClipKeyframeMath.Evaluate(fx, clip.Keyframes,
                    property, local);
            var mask = layer.VisibilityMask;
            var center = mask?.CenterAt(local + clip.MaskLocalStart);
            var incoming = clip.VideoFadeIn > 0 ?
                Math.Clamp(local / clip.VideoFadeIn, 0, 1) : 1d;
            var outStart = clip.VideoFadeOutAt ??
                (clip.Duration - clip.VideoFadeOut);
            var outgoing = clip.VideoFadeOut > 0 ?
                Math.Clamp((outStart + clip.VideoFadeOut - local) /
                    clip.VideoFadeOut, 0, 1) : 1d;
            var mode = clip.VideoTransition switch
            {
                VideoTransitionKind.None => 0,
                VideoTransitionKind.Dissolve => 1,
                VideoTransitionKind.WipeLeft => 2,
                VideoTransitionKind.WipeRight => 3,
                VideoTransitionKind.WipeUp => 4,
                VideoTransitionKind.WipeDown => 5,
                VideoTransitionKind.WipeDiagonal => 6,
                VideoTransitionKind.WipeDiagonalReverse => 7,
                _ => throw new InvalidOperationException(
                    "Unsupported GPU transition bypassed graph validation.")
            };
            var grade = layer.BasicGrade;
            var opacity = fx.Opacity * layer.TrackOpacity;
            result[i] = new GpuLayerConstants
            {
                Transform = new Vector4(Key(ClipKeyframeProperty.PositionX) / 960f,
                    Key(ClipKeyframeProperty.PositionY) / 540f,
                    Key(ClipKeyframeProperty.Zoom),
                    Key(ClipKeyframeProperty.Rotation) * MathF.PI / 180f),
                Colour = new Vector4((float)opacity, (float)grade.Exposure,
                    (float)grade.Contrast,
                    layer.Grayscale ? 0 : (float)grade.Saturation),
                Colour2 = new Vector4((float)grade.Gamma,
                    (float)(int)clip.BlendMode,
                    mask?.Shape switch
                    {
                        ClipMaskShape.Rectangle => 1,
                        ClipMaskShape.Ellipse => 2,
                        _ => 0
                    }, mask?.Inverted == true ? 1f : 0f),
                Mask = new Vector4((float)(center?.X ?? .5),
                    (float)(center?.Y ?? .5),
                    (float)(mask?.Width ?? 1),
                    (float)(mask?.Height ?? 1)),
                Transition = new Vector4(mode, (float)incoming,
                    (float)outgoing,
                    (float)clip.VideoTransitionSoftness),
                MaskControl = new Vector4((float)(mask?.Feather ?? 0),
                    0, 0, 0)
            };
        }
        return (times, result);
    }
}
