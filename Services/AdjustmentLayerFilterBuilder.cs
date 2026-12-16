using System.Text;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Runs whitelisted effects on the VIDEO COMPOSITE UNDER an adjustment clip,
/// never on an FFmpeg input or the audio bus. Unmasked adjustments use a
/// pixel-depth-preserving blend in the current working colour space; masked
/// adjustments use CrypticVideo's existing alpha mask pipeline.
/// The same builder runs for preview slices, nested sequences and export.
/// </summary>
internal static class AdjustmentLayerFilterBuilder
{
    private static string N(double n) => ClipEffectFilterBuilder.Number(n);

    public static string Build(RenderClip clip, int layer, double trackOpacity, int bitDepth = 8, double pixelScale = 1,int referencePixels=3840,MaskRasterTiming? timing=null,SequenceFrameRate? motionFlowRate=null)
    {
        if (!clip.IsAdjustmentLayer || clip.IsAudio || clip.NestedSequence is not null ||
            clip.SourcePath.Length != 0 || clip.HasAudio)
            throw new ArgumentException("Adjustment layers cannot contain media or audio inputs.");
        if (!double.IsFinite(clip.Effects.AdjustmentStrength) ||
            clip.Effects.AdjustmentStrength is < 0 or > 1)
            throw new ArgumentException("Adjustment intensity must be between zero and one.");

        var chain = ClipEffectFilterBuilder.Preset(clip.Effects.EffectPreset) +
            ClipEffectFilterBuilder.ColourGrade(clip.Effects.Grade, bitDepth) +
            StackEffectFilterBuilder.Video(clip.SoftwareEffectStack ?? clip.Effects.EffectStack,
                layer, clip.SoftwareEffectTimeOffset, bitDepth: bitDepth, pixelScale: pixelScale,motionFlowRate:motionFlowRate,motionFlowStart:-clip.Start);
        // Avoid conversion of neutral layers; no visual effect is produced.
        if (chain.Length == 0)
            return $"[base{layer}]null[base{layer + 1}];";

        var customTiming=clip.Keyframes.Any(k=>k.Property==ClipKeyframeProperty.AdjustmentStrength &&
            k.Easing==KeyframeEasing.Bezier);
        string Weight(string localClock)
        {
            var intensity = ClipEffectFilterBuilder.Curve(
                clip.Effects, clip.Keyframes,
                ClipKeyframeProperty.AdjustmentStrength, localClock);
            var weight = $"({N(Math.Clamp(trackOpacity, 0, 1) * clip.Effects.Opacity)})*({intensity})";

            if (clip.VideoTransition != VideoTransitionKind.None)
            {
                if (clip.VideoFadeIn > 0)
                    weight += $"*min(1\\,max(0\\,({localClock}+{N(clip.VideoFadeLead)})/{N(clip.VideoFadeIn)}))";
                if (clip.VideoFadeOut > 0)
                {
                    var endAt = (clip.VideoFadeOutAt ??
                        (clip.Duration - clip.VideoFadeOut)) - clip.VideoFadeLead +
                        clip.VideoFadeOut;
                    weight += $"*min(1\\,max(0\\,({N(endAt)}-{localClock})/{N(clip.VideoFadeOut)}))";
                }
            }

            var result=$"if(between({localClock}\\,0\\,{N(clip.Duration)})\\,({weight})\\,0)";
            return customTiming?ClipEffectFilterBuilder.CachePerFrame(result,"T"):result;
        }

        var b = new StringBuilder();
        b.Append($"[base{layer}]split=2[adjOriginal{layer}][adjWork{layer}];");
        // A local time origin lets per-effect keys and mask tracking
        // preserve their timings across nested clips and preview seeks.
        b.Append($"[adjWork{layer}]setpts=PTS-{N(clip.Start)}/TB");
        b.Append(chain);

        var masked = clip.Effects.Masks?.Any(m => m.Enabled) == true;
        if (!masked)
        {
            // Blend the original and processed full frame in-place. Unlike
            // a forced RGBA/geq conversion, blend negotiates the working
            // pixel depth (including 10-bit HDR) and avoids an alpha plane.
            b.Append($",setpts=PTS+{N(clip.Start)}/TB[video{layer}];");
            var local = $"(T-{N(clip.Start)})";
            var opacity = Weight(local);
            b.Append($"[adjOriginal{layer}][video{layer}]");
            b.Append(customTiming
                ? $"blend=all_expr='A+(B-A)*({opacity})':shortest=1"
                : $"blend=all_expr='A*(1-({opacity}))+B*({opacity})':shortest=1");
            b.Append($"[base{layer + 1}];");
        }
        else
        {
            // Preserve polygon/feather/track/invert behaviour from the
            // existing clip alpha-mask implementation. This branch uses
            // RGBA, matching normal masked clip compositing.
            b.Append(ClipMaskFilterBuilder.VideoRaster(
                clip.Effects.Masks, clip.MaskLocalStart, bitDepth,$"maskrasteradj{layer}_",
                separateApplications: true,referencePixels:referencePixels,timing:timing));
            var hdr = bitDepth == 10;
            b.Append(hdr
                ? ",format=yuva444p10le,geq=lum='lum(X,Y)':cb='cb(X,Y)':cr='cr(X,Y)':a='alpha(X,Y)*"
                : ",format=gbrap,geq=r='r(X,Y)':g='g(X,Y)':b='b(X,Y)':a='alpha(X,Y)*");
            b.Append(Weight("T"));
            b.Append(hdr ? "':interpolation=nearest" : "',format=rgba");
            b.Append($",setpts=PTS+{N(clip.Start)}/TB[video{layer}];");
            b.Append($"[adjOriginal{layer}][video{layer}]overlay=x=0:y=0:");
            b.Append($"format={(hdr ? "yuv420p10" : "auto")}:shortest=1[base{layer + 1}];");
        }
        return b.ToString();
    }
}
