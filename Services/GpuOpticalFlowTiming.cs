using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Exact CFR source lattice; never infer VFR frame timestamps.
/// The native decoder independently verifies both requested PTS values.</summary>
internal static class GpuOpticalFlowTiming
{
    internal const string OptInVariable = "CRYPTICVIDEO_EXPERIMENTAL_GPU_OPTICAL_FLOW";
    internal static bool Enabled => Environment.GetEnvironmentVariable(OptInVariable)=="1";

    internal static bool IsActiveShutter(StackEffect e)=>e.Enabled && e.Kind==StackEffectKind.OpticalFlowMotionBlur &&
        (e.AmountKeys is { Count: > 0 } ? e.AmountKeys.Any(k=>k.Amount>1e-6) : e.Amount>1e-6);
    internal static bool HasShutter(RenderClip clip) => clip.Effects.EffectStack?.Any(IsActiveShutter)==true;
    internal static bool WantsFlow(RenderClip clip) => !clip.IsAudio &&
        (clip.TimeRemap.Enabled && clip.TimeRemap.FrameInterpolation==TimeRemapInterpolation.OpticalFlow || HasShutter(clip));

    // The decoder certifies actual timestamps; average/nominal rate is not
    // a source frame index. Only bound the requested interval by known media duration.
    internal static bool IsSupportedSourceRange(RenderClip clip, SequenceFrameRate rate, double duration)
    {
        if (!rate.IsValid || !double.IsFinite(duration) || duration<=0 || duration>86400 ||
            !ClipTimeRemap.IsValid(clip.TimeRemap) ||
            !NativeGpuExportService.IsFrameAligned(clip.Start,rate) ||
            !NativeGpuExportService.IsFrameAligned(clip.Duration,rate) || clip.Duration<=0) return false;
        double lastLocal=SequenceTimecode.SecondsAt(SequenceTimecode.FrameAt(clip.Duration,rate)-1,rate);
        double a=clip.TimeRemap.Enabled?clip.TimeRemap.SourceAt(clip.SourceIn,0):clip.SourceIn;
        double b=clip.TimeRemap.Enabled?clip.TimeRemap.SourceAt(clip.SourceIn,lastLocal):clip.SourceIn+lastLocal;
        return double.IsFinite(a) && double.IsFinite(b) && Math.Min(a,b)>=0 && Math.Max(a,b)<duration;
    }

    internal readonly record struct Pair(double First, double Second, float Phase);

    internal static bool TrySourceLastFrame(double duration, SequenceFrameRate rate, out long last)
    {
        last = -1;
        if (!rate.IsValid || !double.IsFinite(duration) || duration <= 0 ||
            duration > 86400 || !NativeGpuExportService.IsFrameAligned(duration, rate))
            return false;
        last = SequenceTimecode.FrameAt(duration, rate) - 1;
        return last >= 0;
    }

    internal static bool IsSupportedRange(RenderClip clip, SequenceFrameRate rate, long last)
    {
        if (last < 0 || !rate.IsValid || !ClipTimeRemap.IsValid(clip.TimeRemap) ||
            !NativeGpuExportService.IsFrameAligned(clip.Start, rate) ||
            !NativeGpuExportService.IsFrameAligned(clip.Duration, rate) ||
            clip.Duration <= 0) return false;
        var lastLocal = SequenceTimecode.SecondsAt(
            SequenceTimecode.FrameAt(clip.Duration, rate) - 1, rate);
        double first = clip.TimeRemap.SourceAt(clip.SourceIn, 0);
        double end = clip.TimeRemap.SourceAt(clip.SourceIn, lastLocal);
        if (!double.IsFinite(first) || !double.IsFinite(end)) return false;
        return Math.Min(first, end) >= 0 &&
            Math.Max(first, end) <= SequenceTimecode.SecondsAt(last, rate) + 1e-8;
    }

    internal static Pair Evaluate(RenderClip clip, double local, SequenceFrameRate rate)
    {
        double source = clip.TimeRemap.SourceAt(clip.SourceIn, local);
        if (!rate.IsValid || !double.IsFinite(source) || source < 0 || source > 86400)
            throw new NotSupportedException("Invalid native optical flow source time.");
        double frame = source * rate.Numerator / rate.Denominator;
        double nearest = Math.Round(frame);
        if (Math.Abs(frame - nearest) < 1e-7)
        {
            var exact = SequenceTimecode.SecondsAt((long)nearest, rate);
            return new(exact, exact, 0);
        }
        long lower = (long)Math.Floor(frame);
        return new(SequenceTimecode.SecondsAt(lower, rate),
            SequenceTimecode.SecondsAt(lower + 1, rate), (float)(frame - lower));
    }
}
