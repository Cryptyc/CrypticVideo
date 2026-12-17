using System.Globalization;
using System.Text;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Maps decoded frames into a shared timeline clock. A speed ramp is a
/// monotone source-time curve, so invert its integral at bounded anchor
/// samples and rewrite frame PTS in one filter. This avoids thousands of
/// per-clip split/concat subgraphs, and the exact same curve is evaluated
/// for preview windows and export. Reverse uses FFmpeg reverse (which
/// buffers its input), freeze uses a held source frame.
/// </summary>
internal static class TimeRemapFilterBuilder
{
    private static string N(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    private static bool StableClock(RenderClip clip) =>
        clip.StableVideoClock && !clip.IsAudio && !clip.IsStillImage &&
        !clip.IsAdjustmentLayer && !clip.TimeRemap.Enabled;

    private static bool StableLeafClock(RenderClip clip) =>
        StableClock(clip) && clip.NestedSequence is null;

    private static string Precise(double value) =>
        value.ToString("0.###############", CultureInfo.InvariantCulture);

    public static (double Seek, double Length) InputSpan(RenderClip clip, double fps)
    {
        if (StableLeafClock(clip))
        {
            // Whole-second input seek keeps the decoded timestamp lattice
            // intact across demuxer timebases. Bounded lead and tail give
            // the fps filter its neighbouring source samples.
            var stableSeek = Math.Max(0, Math.Floor(clip.SourceIn) - 1);
            return (stableSeek, clip.SourceIn - stableSeek + clip.Duration + 1);
        }
        if (clip.IsStillImage || !clip.TimeRemap.Enabled)
            return (clip.SourceIn, clip.Duration);
        var (min, max) = clip.TimeRemap.SourceRange(clip.SourceIn, clip.Duration);
        // Pre-roll around the requested source window: the decoder can
        // retrieve a neighbouring frame for exact non-integer seek targets.
        var pad = clip.TimeRemap.Reverse && !clip.TimeRemap.Freeze &&
            clip.TimeRemap.FrameInterpolation==TimeRemapInterpolation.OpticalFlow
            ? Math.Max(1,2.0/Math.Max(1,fps)) : 2.0 / Math.Max(1, fps);
        var seek = Math.Max(0, min - pad);
        if (clip.TimeRemap.Reverse && !clip.TimeRemap.Freeze &&
            clip.TimeRemap.FrameInterpolation == TimeRemapInterpolation.OpticalFlow)
            seek = Math.Floor(seek);
        return (seek, Math.Max(.1, max - seek + pad));
    }

    public static string Video(RenderClip clip, SequenceFrameRate frameRate)
    {
        var duration = N(clip.Duration);
        // FFmpeg receives the exact rational rate (e.g. 30000/1001); the
        // decimal value is only used for frame-length arithmetic.
        var rate = frameRate.Ffmpeg;
        var fpsValue = Math.Max(1, frameRate.Value);
        if (StableClock(clip))
        {
            // Nested inputs are already decoded by a child graph. Their
            // SourceIn is relative to the child's retained padded window.
            // The generated trim=start prefix also tells the nested label
            // rewriter not to inject a second SourceIn trim.
            var stableSeek = clip.NestedSequence is null ? InputSpan(clip, fpsValue).Seek : 0;
            var origin = clip.SourceIn - clip.SoftwareEffectTimeOffset;
            // Do not reset to the first decoded frame: that would shift
            // the 24->30 (or VFR->CFR) sampling phase on every window.
            // Quantise absolute clip-local PTS onto the exact destination
            // grid BEFORE fps. Otherwise fps rounds the input and output
            // start_time offsets separately (e.g. 23.976 -> 59.94), and
            // a sliced preview can cross a different rounding boundary.
            // The destination TB makes both offsets integer frame units.
            var grid = frameRate.Denominator.ToString(CultureInfo.InvariantCulture) + "/" +
                frameRate.Numerator.ToString(CultureInfo.InvariantCulture);
            return $"trim=start={Precise(Math.Max(0, origin - stableSeek))},settb=AVTB," +
                $"setpts=PTS+round(({Precise(stableSeek - origin)})/TB),settb={grid}," +
                $"fps={rate}:start_time={Precise(clip.SoftwareEffectTimeOffset)}," +
                $"trim=duration={duration},setpts=PTS-STARTPTS,";
        }
        if (!clip.TimeRemap.Enabled)
            return $"trim=duration={duration},setpts=PTS-STARTPTS,fps={rate},";
        var timeMap = clip.TimeRemap;
        var (minimum, maximum) = timeMap.SourceRange(
            clip.SourceIn, clip.Duration);
        var (seek, _) = InputSpan(clip, fpsValue);
        var start = Math.Max(0, minimum - seek);
        if (timeMap.Freeze)
        {
            // Keep only one frame, extend it to the requested timeline length
            // and end with precisely the ordinary sequence frame rate.
            // Keep exactly one source frame. A duration-based trim can
            // include multiple frames when the original was recorded at a
            // higher frame rate than the sequence, producing a visible
            // two-frame jump before the held image.
            return $"trim=start={N(start)},select=eq(n\\,0),setpts=PTS-STARTPTS," +
                $"tpad=stop_mode=clone:" +
                $"stop_duration={N(clip.Duration + 2.0 / fpsValue)}," +
                $"fps={rate},trim=duration={duration},setpts=PTS-STARTPTS,";
        }

        if(timeMap.Reverse && timeMap.FrameInterpolation==TimeRemapInterpolation.OpticalFlow)
            return OpticalReverse(clip,frameRate,seek);

        var travel = maximum - minimum;
        var sourcePad = 2.0 / fpsValue;
        var filter = new StringBuilder();
        // Reverse must start on the LAST frame within the selected range,
        // not a decoder padding frame just beyond its upper boundary.
        var selectedSpan=timeMap.Reverse?Math.Max(1.0/fpsValue,travel):travel+sourcePad;
        filter.Append($"trim=start={N(start)}:duration={N(selectedSpan)},");
        if (timeMap.Reverse)
            filter.Append("setpts=PTS-STARTPTS,reverse,setpts=PTS-STARTPTS,");
        else
        {
            // Preserve the fractional frame phase of this crop. Using
            // PTS-STARTPTS would reset the phase at every preview seek.
            filter.Append($"setpts=PTS-{N(start)}/TB,");
        }

        if (!timeMap.IsVariable)
        {
            var speed = timeMap.SpeedAt(0);
            filter.Append($"setpts=PTS/{N(speed)},");
        }
        else
            filter.Append("setpts='").Append(timeMap.FrameInterpolation==TimeRemapInterpolation.OpticalFlow?
                ExactOpticalInverse(timeMap,clip.Duration,"PTS*TB"):InverseCurve(timeMap, clip.Duration))
                .Append("/TB',");

        if (timeMap.FrameInterpolation != TimeRemapInterpolation.Duplicate)
        {
            // FFmpeg's minterpolate can synthesize frames for slow motion;
            // it is intentionally opt-in because motion estimation costs
            // significantly more than normal duplicate/drop resampling.
            var mode = timeMap.FrameInterpolation ==
                TimeRemapInterpolation.OpticalFlow ? "mci" : "blend";
            filter.Append(InterpolationFilter(clip, frameRate, mode));
        }
        else filter.Append($"fps={rate},");
        filter.Append($"trim=duration={duration},setpts=PTS-STARTPTS,");
        return filter.ToString();
    }

    // Never reverse the original VFR packet cadence. Map chronological source
    // PTS to a forward output clock, sample that exact CFR lattice, then reverse
    // the sampled frames. The inclusive final anchor is the first output frame.
    private static string OpticalReverse(RenderClip clip,SequenceFrameRate rate,double seek) =>
        OpticalReverseChronological(clip,rate,seek)+"reverse,settb="+rate.Denominator+"/"+rate.Numerator+",setpts=N,";

    internal static bool NeedsOpticalReverse(RenderClip clip)=>!clip.IsAudio && !clip.IsStillImage &&
        clip.TimeRemap.Enabled && clip.TimeRemap.Reverse && !clip.TimeRemap.Freeze &&
        clip.TimeRemap.FrameInterpolation==TimeRemapInterpolation.OpticalFlow;

    // The spool renderer consumes this same forward lattice, without
    // buffering the entire reversed clip in FFmpeg's reverse filter.
    internal static string OpticalReverseChronological(RenderClip clip,SequenceFrameRate rate,double seek)
    {
        long count=SequenceTimecode.LastExclusive(clip.Duration,rate);
        if(count<1)throw new NotSupportedException("Optical reverse requires at least one output frame.");
        double last=SequenceTimecode.SecondsAt(count-1,rate);
        double minimum=clip.TimeRemap.SourceRange(clip.SourceIn,clip.Duration).Minimum;
        double lead=SequenceTimecode.SecondsAt((long)Math.Ceiling((Math.Max(0,minimum-seek)/ClipTimeRemap.MinimumSpeed+1)*rate.Value),rate);
        var travel=$"({Precise(clip.SourceIn-seek)}-PTS*TB)";
        var inverse=clip.TimeRemap.IsVariable?ExactOpticalInverse(clip.TimeRemap,clip.Duration,travel):
            $"({travel}/{Precise(clip.TimeRemap.SpeedAt(0))})";
        // Retain source padding on both sides of the fractional anchor.
        // fps normalizes the destination lattice, not the original VFR clock.
        // Padding after interpolation drains a short or EOF-truncated source.
        // Nested graph inputs are not pre-input seeked by FFmpeg. Retain
        // the same explicit source clock when trimming a child graph.
        string nested=clip.NestedSequence is null?"":$"trim=start={Precise(seek)},settb=AVTB,setpts=PTS-{Precise(seek)}/TB,";
        return nested+"tpad=stop=4:stop_mode=clone,"+
            $"settb=AVTB,setpts='({Precise(lead+last)}-({inverse}))/TB',"+
            InterpolationFilter(clip,rate,"mci")+
            $"fps={rate.Ffmpeg}:start_time={Precise(lead)},setpts=PTS-STARTPTS,"+
            $"tpad=stop_mode=clone:stop_duration={Precise(clip.Duration+2/rate.Value)},"+
            $"trim=end_frame={count},settb={rate.Denominator}/{rate.Numerator},setpts=N,";
    }

    // minterpolate only accepts 8-bit formats. Do not silently quantize a
    // high-bit-depth source to use it: framerate retains precision, with
    // scene-aware blending rather than motion compensation.
    private static string InterpolationFilter(RenderClip clip, SequenceFrameRate rate, string mode) =>
        clip.ColourInfo is { BitDepth: > 8 }
            ? $"framerate=fps={rate.Ffmpeg}:interp_start=0:interp_end=255:scene=8.2,"
            : $"minterpolate=fps={rate.Ffmpeg}:mi_mode={mode},";

    // Use the same polynomial integral as ClipTimeRemap.Travel. Bisection
    // bounds the inverse error below one microsecond even on long clips;
    // fixed 120-anchor interpolation drifts on long smooth speed ramps.
    private static string ExactOpticalInverse(ClipTimeRemap map,double duration,string sourceExpression)
    {
        var absolute=$"(ld(4)+{Precise(map.CurveOffsetSeconds)})";
        var terms=new List<string>();
        var keys=map.SpeedPoints;
        for(int i=0;i<keys.Count;i++)
        {
            var left=keys[i];
            if(i+1==keys.Count)
            {
                terms.Add($"max(0,{absolute}-{Precise(left.Time)})*{Precise(left.Speed)}");
                break;
            }
            var right=keys[i+1];
            var length=right.Time-left.Time;
            var q=$"clip(({absolute}-{Precise(left.Time)})/{Precise(length)},0,1)";
            var integral=map.Interpolation==SpeedRampInterpolation.Smooth?
                $"(pow({q},3)-0.5*pow({q},4))":$"(0.5*pow({q},2))";
            terms.Add($"({Precise(length*left.Speed)}*{q}+({Precise(length*(right.Speed-left.Speed))})*{integral})");
        }
        double origin=map.Travel(-map.CurveOffsetSeconds,0);
        double end=map.Travel(0,duration);
        string travel="("+string.Join("+",terms)+")-"+Precise(origin);
        // Registers 0..4 are private to this setpts expression. Padded
        // samples outside the clip use the endpoint speed extrapolation.
        return $"(st(0,{sourceExpression});if(lt(ld(0),0),ld(0)/{Precise(map.SpeedAt(0))},"+
            $"if(gt(ld(0),{Precise(end)}),{Precise(duration)}+(ld(0)-{Precise(end)})/{Precise(map.SpeedAt(duration))},"+
            $"st(1,0);st(2,{Precise(duration)});st(3,0);"+
            "while(lt(ld(3),40)*gt(ld(2)-ld(1),0.0000001),"+
            $"st(4,(ld(1)+ld(2))/2);if(lt({travel},ld(0)),st(1,ld(4)),st(2,ld(4)));st(3,ld(3)+1));"+
            "(ld(1)+ld(2))/2)))";
    }

    private static string InverseCurve(ClipTimeRemap remap, double duration,string sourceExpression="PTS*TB")
    {
        var n = Math.Clamp((int)Math.Ceiling(duration * 4), 16, 120);
        var times = Enumerable.Range(0, n + 1)
            .Select(i => duration * i / n)
            .Concat(remap.SpeedPoints
                .Select(key => key.Time - remap.CurveOffsetSeconds)
                .Where(t => t > 0 && t < duration))
            .Distinct().OrderBy(time => time).ToArray();
        var source = times.Select(t => remap.Travel(0, t)).ToArray();
        // FFmpeg's expression parser has a finite recursion depth.
        // A linear 120-deep if/else chain fails to initialise. A balanced
        // search tree has O(log N) nesting while evaluating the same
        // piecewise inverse map and is stable with 120+ ramp samples.
        string Branch(int first, int last)
        {
            if (last == first + 1)
            {
                var ds = Math.Max(1e-8, source[last] - source[first]);
                var slope = (times[last] - times[first]) / ds;
                return Precise(times[first]) + "+("+sourceExpression+"-" +
                    Precise(source[first]) + ")*" + Precise(slope);
            }
            var middle = (first + last) / 2;
            return "if(lt("+sourceExpression+"," + Precise(source[middle]) +
                ")," + Branch(first, middle) + "," +
                Branch(middle, last) + ")";
        }
        return Branch(0, times.Length - 1);
    }

    public static string Audio(RenderClip clip, double fps)
    {
        if (StableLeafClock(clip))
        {
            var (stableSeek, _) = InputSpan(clip, fps);
            return $"atrim=start={Precise(clip.SourceIn - stableSeek)}:duration={N(clip.Duration)},asetpts=PTS-STARTPTS,";
        }
        if (!clip.TimeRemap.Enabled)
            return $"atrim=duration={N(clip.Duration)},asetpts=PTS-STARTPTS,";
        var map = clip.TimeRemap;
        if (map.MutesAudio)
            return $"atrim=duration={N(.1)},asetpts=PTS-STARTPTS," +
                $"apad=pad_dur={N(clip.Duration + .1)}," +
                $"atrim=duration={N(clip.Duration)},volume=0,";

        var (minimum, maximum) = map.SourceRange(clip.SourceIn, clip.Duration);
        // Nested input is a complete child graph, not a leaf decoder
        // opened with -ss. Its source range is relative to child zero.
        var seek = clip.NestedSequence is null ? InputSpan(clip, fps).Seek : 0;
        var speed = map.SpeedAt(0);
        var result = new StringBuilder();
        result.Append($"atrim=start={N(minimum - seek)}:" +
            $"duration={N(maximum - minimum)},asetpts=PTS-STARTPTS,");
        // Audio is resampled to a common 48 kHz before tempo adjustment.
        result.Append("aresample=48000,");
        if (map.AudioMode == RemapAudioMode.ChangePitch)
        {
            result.Append($"asetrate={N(48000 * speed)},aresample=48000,");
        }
        else
        {
            // Keep each atempo factor in its high-quality 0.5–2.0 range.
            while (speed > 2.0 + 1e-7)
            {
                result.Append("atempo=2,");
                speed /= 2;
            }
            while (speed < .5 - 1e-7)
            {
                result.Append("atempo=0.5,");
                speed /= .5;
            }
            result.Append($"atempo={N(speed)},");
        }
        result.Append($"apad=pad_dur={N(1.0 / Math.Max(1, fps))}," +
            $"atrim=duration={N(clip.Duration)},asetpts=PTS-STARTPTS,");
        return result.ToString();
    }
}
