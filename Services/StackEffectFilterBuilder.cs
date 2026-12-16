using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Compile a validated, ordered clip effect stack into standard FFmpeg filters.
/// A filter chain is non-destructive and identical for preview and export.
/// No raw FFmpeg expressions are accepted from project files or drag payloads.
/// </summary>
internal static class StackEffectFilterBuilder
{
    private static string N(double value) => ClipEffectFilterBuilder.Number(value);

    /// <summary>
    /// When a filter has animated amount keys, evaluate its true endpoint
    /// settings on two branches and blend those results by a frame-evaluated
    /// curve. This works for exposure, blur, saturation, grading and every
    /// other whitelisted video kind, including filters lacking eval=frame.
    /// The interpolation is a perceptual crossfade between effect endpoints
    /// (not always mathematically equal to an intermediate kernel radius).
    /// </summary>
    public static string Video(IEnumerable<StackEffect>? effects, int layer = 0,
        double timeOffset = 0, string labelPrefix = "", int bitDepth = 8, double pixelScale = 1, SequenceFrameRate? motionFlowRate = null,double motionFlowStart=0)
    {
        var filters = "";
        var index = 0;
        foreach (var effect in effects ?? Array.Empty<StackEffect>())
        {
            if (!StackEffectRules.IsValid(effect, isAudio: false))
                throw new ArgumentException("Invalid video effect stack.");
            if (!effect.Enabled) { index++; continue; }
            var name = labelPrefix + layer + "_" + index;
            if (StackEffectRules.HasParameterKeys(effect))
            {
                filters += AnimatedParameters(effect,name,timeOffset,bitDepth,pixelScale,motionFlowRate,motionFlowStart);
                index++;
                continue;
            }
            if (effect.AmountKeys is not { Count: > 0 } keys)
            {
                filters += StaticVideo(effect, effect.Amount, name, timeOffset, bitDepth, pixelScale,motionFlowRate,motionFlowStart);
                index++;
                continue;
            }
            var basis=StackEffectRules.Endpoints(effect,0)!;
            var minimum = basis.Low;
            var maximum = basis.High;
            if (maximum - minimum < 1e-6)
            {
                filters += StaticVideo(effect, minimum, name, timeOffset, bitDepth, pixelScale,motionFlowRate,motionFlowStart);
                index++;
                continue;
            }
            var low = StaticVideo(effect, minimum, name + "lo", timeOffset, bitDepth, pixelScale,motionFlowRate,motionFlowStart);
            var high = StaticVideo(effect, maximum, name + "hi", timeOffset, bitDepth, pixelScale,motionFlowRate,motionFlowStart);
            var clock = timeOffset == 0 ? "T" : $"(T+{N(timeOffset)})";
            var position = StackEffectAutomation.Curve(effect, clock);
            var fraction = $"(({position}-{N(minimum)})/{N(maximum - minimum)})";
            var custom=keys.Any(k=>k.Easing==KeyframeEasing.Bezier);
            var blend=custom?$"A+(B-A)*({ClipEffectFilterBuilder.CachePerFrame(fraction,"T")})":
                $"A*(1-({fraction}))+B*({fraction})";
            filters += $",split=2[fxLow{name}][fxHigh{name}];" +
                $"[fxLow{name}]null{low}[fxLowReady{name}];" +
                $"[fxHigh{name}]null{high}[fxHighReady{name}];" +
                $"[fxLowReady{name}][fxHighReady{name}]" +
                $"blend=all_expr='{blend}'[fxMixed{name}];" +
                $"[fxMixed{name}]null";
            index++;
        }
        return filters;
    }

    // At most three animation axes, eight endpoint appearances.
    private static string AnimatedParameters(StackEffect effect,string name,double timeOffset,
        int bitDepth,double pixelScale,SequenceFrameRate? motionFlowRate,double motionFlowStart)
    {
        var clock=timeOffset==0?"T":$"(T+{N(timeOffset)})";
        string Build(StackEffect item,int slot,string label)
        {
            if(slot==3)return StaticVideo(item,item.Amount,label,timeOffset,bitDepth,pixelScale,motionFlowRate,motionFlowStart);
            var keys=StackEffectAutomation.Keys(effect,slot);
            if(keys is not { Count: > 0 })return Build(item,slot+1,label);
            var basis=StackEffectRules.Endpoints(effect,slot)!;
            var min=basis.Low; var max=basis.High;
            var low=StackEffectAutomation.WithValue(item,slot,min);
            if(max-min<1e-6)return Build(low,slot+1,label);
            var high=StackEffectAutomation.WithValue(item,slot,max);
            var curve=StackEffectAutomation.Curve(effect,clock,slot);
            var fraction=$"(({curve}-{N(min)})/{N(max-min)})";
            var custom=keys.Any(k=>k.Easing==KeyframeEasing.Bezier);
            var blend=custom?$"A+(B-A)*({ClipEffectFilterBuilder.CachePerFrame(fraction,"T")})":
                $"A*(1-({fraction}))+B*({fraction})";
            return $",split=2[pa{label}lo][pa{label}hi];"+
                $"[pa{label}lo]null{Build(low,slot+1,label+"l")}[pa{label}lr];"+
                $"[pa{label}hi]null{Build(high,slot+1,label+"h")}[pa{label}hr];"+
                $"[pa{label}lr][pa{label}hr]blend=all_expr='{blend}'[pa{label}out];[pa{label}out]null";
        }
        return Build(effect,0,name);
    }

    private static string StaticVideo(StackEffect effect, double a, string name,
        double timeOffset, int bitDepth, double pixelScale, SequenceFrameRate? motionFlowRate,double motionFlowStart) => effect.Kind switch
    {
        StackEffectKind.Grayscale => ",hue=s=" + N(1 - a),
        StackEffectKind.Sepia => Sepia(a),
        StackEffectKind.Blur => a < .001 ? "" : ",gblur=sigma=" + N(a),
        StackEffectKind.Sharpen => a < .001 ? "" : ",unsharp=5:5:" + N(a),
        StackEffectKind.Exposure => Math.Abs(a) < 1e-6 ? "" :
            ",exposure=exposure=" + N(a),
        StackEffectKind.Contrast => ",eq=contrast=" + N(a),
        StackEffectKind.Saturation => ",eq=saturation=" + N(a),
        StackEffectKind.Gamma => ",eq=gamma=" + N(a),
        StackEffectKind.Vibrance => Math.Abs(a) < 1e-6 ? "" :
            ",vibrance=intensity=" + N(a),
        StackEffectKind.ColourLook => Look(effect.Grade!, a, bitDepth),
        _ => ExpandedVideoEffectFilters.Build(effect, a, name, timeOffset, bitDepth, pixelScale,motionFlowRate,motionFlowStart)
    };

    private static string Sepia(double strength)
    {
        if (strength < .00001) return "";
        // Interpolate the identity matrix and sepia matrix instead of
        // applying a fixed look; each duplicate Sepia instance can have
        // a different strength, and ordering remains observable.
        double V(double identity, double sepia) =>
            identity * (1 - strength) + sepia * strength;
        return ",colorchannelmixer=rr=" + N(V(1, .393)) +
            ":rg=" + N(V(0, .769)) + ":rb=" + N(V(0, .189)) +
            ":gr=" + N(V(0, .349)) + ":gg=" + N(V(1, .686)) +
            ":gb=" + N(V(0, .168)) + ":br=" + N(V(0, .272)) +
            ":bg=" + N(V(0, .534)) + ":bb=" + N(V(1, .131));
    }

    private static string Look(ColorGrade grade, double strength, int bitDepth)
    {
        if (strength <= 0 || grade.IsNeutral) return "";
        // Blend towards neutral across the colour parameters, not the
        // flattened output pixels. Grade values remain independently
        // editable in each stack instance's model.
        var mixed = grade with
        {
            Exposure = grade.Exposure * strength,
            Contrast = 1 + (grade.Contrast - 1) * strength,
            Saturation = 1 + (grade.Saturation - 1) * strength,
            Gamma = 1 + (grade.Gamma - 1) * strength,
            Temperature = grade.Temperature * strength,
            Tint = grade.Tint * strength,
            Shadows = grade.Shadows * strength,
            Highlights = grade.Highlights * strength,
            Vibrance = grade.Vibrance * strength
        };
        return ClipEffectFilterBuilder.ColourGrade(SecondaryColourSlots.Scale(grade, mixed, strength), bitDepth);
    }

    public static string Audio(IEnumerable<StackEffect>? effects)
    {
        var filters = "";
        foreach (var effect in effects ?? Array.Empty<StackEffect>())
        {
            // A video clip may contribute embedded audio when no linked
            // A1/A2 partner exists. Its video filters do not belong on the
            // audio branch; ignore those without hiding malformed audio FX.
            if (effect is null || !StackEffectRules.IsAudio(effect.Kind))
                continue;
            if (!StackEffectRules.IsValid(effect, isAudio: true))
                throw new ArgumentException("Invalid audio effect stack.");
            if (!effect.Enabled) continue;
            var a = effect.Amount;
            filters += effect.Kind switch
            {
                StackEffectKind.AudioGain =>
                    Math.Abs(a) < 1e-6 ? "" : ",volume=" + N(a) + "dB",
                StackEffectKind.AudioBass =>
                    Math.Abs(a) < 1e-6 ? "" : ",bass=g=" + N(a),
                StackEffectKind.AudioTreble =>
                    Math.Abs(a) < 1e-6 ? "" : ",treble=g=" + N(a),
                StackEffectKind.AudioHighPass => ",highpass=f=" + N(a),
                StackEffectKind.AudioLowPass => ",lowpass=f=" + N(a),
                _ => ""
            };
        }
        return filters;
    }
}
