using System.Text;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Processes the composite underneath an adjustment clip (not its individual
/// sources), then alpha-overlays the result onto the untouched original.
/// This is a VIDEO POST-COMPOSITE filter; it does not allocate an FFmpeg media
/// input and never changes the audio mix. Nested sub-sequences use the same
/// local graph builder, and preview windows retain the adjustment's original
/// keyframe/shape clock via MaskLocalStart and SliceFrames.
/// </summary>
internal static class AdjustmentLayerFilterBuilder
{
    private static string N(double n) => ClipEffectFilterBuilder.Number(n);

    public static string Build(RenderClip clip, int layer, double trackOpacity)
    {
        if (!clip.IsAdjustmentLayer || clip.IsAudio || clip.NestedSequence is not null ||
            clip.SourcePath.Length != 0 || clip.HasAudio)
            throw new ArgumentException("Adjustment layers cannot contain media or audio inputs.");
        if (!double.IsFinite(clip.Effects.AdjustmentStrength) ||
            clip.Effects.AdjustmentStrength is < 0 or > 1)
            throw new ArgumentException("Adjustment intensity must be between zero and one.");

        // A neutral layer is a no-op, avoiding unnecessary image conversion.
        var chain = ClipEffectFilterBuilder.Preset(clip.Effects.EffectPreset) +
            ClipEffectFilterBuilder.ColourGrade(clip.Effects.Grade) +
            StackEffectFilterBuilder.Video(clip.Effects.EffectStack, layer);
        if (chain.Length == 0)
            return $"[base{layer}]null[base{layer + 1}];";

        var b = new StringBuilder();
        b.Append($"[base{layer}]split=2[adjOriginal{layer}][adjWork{layer}];");
        b.Append($"[adjWork{layer}]setpts=PTS-{N(clip.Start)}/TB");
        b.Append(chain);
        b.Append(ClipMaskFilterBuilder.Video(clip.Effects.Masks, clip.MaskLocalStart));

        // Strength is evaluated in local clip time; skipped preview portions
        // have their keyframes rebased by TimelinePreviewGraph.SliceFrames.
        var strength = ClipEffectFilterBuilder.Curve(
            clip.Effects, clip.Keyframes,
            ClipKeyframeProperty.AdjustmentStrength, "T");
        var gain = $"({N(Math.Clamp(trackOpacity, 0, 1) * clip.Effects.Opacity)})*({strength})";

        // A transition alters the layer's weight, not the underlying image.
        // Crop/slice keeps original fade phase with VideoFadeLead/OutAt.
        if (clip.VideoTransition != VideoTransitionKind.None)
        {
            if (clip.VideoFadeIn > 0)
                gain += $"*min(1\\,max(0\\,(T+{N(clip.VideoFadeLead)})/{N(clip.VideoFadeIn)}))";
            if (clip.VideoFadeOut > 0)
            {
                var outAt = (clip.VideoFadeOutAt ??
                    (clip.Duration - clip.VideoFadeOut)) - clip.VideoFadeLead;
                gain += $"*min(1\\,max(0\\,({N(outAt + clip.VideoFadeOut)}-T)/{N(clip.VideoFadeOut)}))";
            }
        }

        // The existing alpha-mask implementation is reused so polygon,
        // tracked, feathered and inverted masks keep the same coordinates
        // and appearance as on a regular clip. Between() gates the effect
        // to this clip's visible interval; frames outside remain unmodified.
        b.Append(",format=gbrap,geq=r='r(X,Y)':g='g(X,Y)':b='b(X,Y)':a='alpha(X,Y)*");
        b.Append($"between(T\\,0\\,{N(clip.Duration)})*({gain})'");
        b.Append($",format=rgba,setpts=PTS+{N(clip.Start)}/TB[video{layer}];");
        b.Append($"[adjOriginal{layer}][video{layer}]overlay=x=0:y=0:");
        b.Append($"format=auto:shortest=1[base{layer + 1}];");
        return b.ToString();
    }
}
