using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Whitelisted spatial and finite-history software filters. The
/// working depth is explicit for generated RGB math, and time-varying grain
/// is a function of pixel position and the original clip clock.</summary>
internal static class ExpandedVideoEffectFilters
{
    private static string N(double value) => ClipEffectFilterBuilder.Number(value);
    private static int Pixels(double value, int min = 1) =>
        Math.Max(min, (int)Math.Round(value, MidpointRounding.AwayFromZero));
    private static string Planar(int depth) => depth == 10 ? ",format=yuva444p10le" : ",format=gbrap";
    // HDR working YUV is explicitly BT.2020 non-constant-luminance, even
    // when the underlying adjustment canvas was generated without tags.
    private static string Format(int depth) => depth == 10
        ? ",scale=in_color_matrix=bt2020:out_range=pc,format=gbrap10le" : ",format=gbrap";
    private static string Restore(int depth) => depth == 10
        ? ",scale=out_color_matrix=bt2020:in_range=pc:out_range=tv,format=yuva444p10le,setparams=range=limited:colorspace=bt2020nc"
        : "";
    private static string Precise(double value) =>
        value.ToString("0.###############", System.Globalization.CultureInfo.InvariantCulture);
    private static string Rgb(int depth, Func<string, string> expression,
        string alpha = "alpha(X,Y)", bool nearest = false) =>
        Format(depth) + ",geq=r='" + expression("r") + "':g='" + expression("g") +
        "':b='" + expression("b") + "':a='" + alpha + "':interpolation=" +
        (nearest ? "nearest" : "bilinear") + Restore(depth);
    private static string At(string c, string x, string y) => c + "(" + x + "," + y + ")";

    public static string Build(StackEffect effect, double a, string name,
        double timeOffset, int depth, double pixelScale = 1, SequenceFrameRate? motionFlowRate = null,double motionFlowStart=0)
    {
        if (Math.Abs(a) < 1e-6) return "";
        if (!double.IsFinite(pixelScale) || pixelScale <= 0)
            throw new ArgumentOutOfRangeException(nameof(pixelScale));
        var amount = N(a);
        double P(int slot) => StackEffectRules.ParameterValue(effect, slot);
        var max = depth == 10 ? 1023 : 255;
        return effect.Kind switch
        {
            StackEffectKind.DirectionalMotionBlur =>
                Rgb(depth, c => Directional(c, a * pixelScale, P(1))),
            StackEffectKind.Glow => Diffusion(a, P(1) * pixelScale, name, depth, false),
            StackEffectKind.FilmGrain => Grain(a, Math.Max(1, P(1) * pixelScale), "0", depth, effect.GrainHashVersion),
            StackEffectKind.AnimatedFilmGrain => Grain(a, Math.Max(1, P(1) * pixelScale),
                "floor((T+" + Precise(timeOffset) + ")*" + N(P(2)) + "+0.00001)", depth, effect.GrainHashVersion),
            StackEffectKind.ChromaticAberration => Chromatic(a * pixelScale, P(1), depth),
            StackEffectKind.RadialBlur => Rgb(depth, c => Radial(c, a, P(1), P(2))),
            StackEffectKind.Vignette => Rgb(depth, c =>
                c + "(X,Y)*(1-" + amount + "*min(1,2*((X/W-" + N(P(1)) +
                ")*(X/W-" + N(P(1)) + ")+(Y/H-" + N(P(2)) +
                ")*(Y/H-" + N(P(2)) + "))))", nearest: true),
            StackEffectKind.LensDistortion =>
                Planar(depth) + ",lenscorrection=k1=" + amount + ":k2=" + N(P(1)) + ":i=bilinear:fc=black@0",
            StackEffectKind.NoiseReduction =>
                Planar(depth) + ",median=radius=" + Math.Min(127, Pixels(a * pixelScale)) + ":planes=7",
            StackEffectKind.Pixelation =>
                Planar(depth) + ",pixelize=w=" + Math.Min(1024, Pixels(a * pixelScale)) +
                ":h=" + Math.Min(1024, Pixels(a * pixelScale)) + ":planes=7",
            StackEffectKind.EdgeDetection =>
                Format(depth) + ",sobel=planes=7:scale=" + amount + Restore(depth),
            StackEffectKind.Displacement => Displacement(a * pixelScale, P(1), P(2), depth),
            StackEffectKind.TiltShift => TiltShift(a, P(1), P(2), name, depth, pixelScale),
            StackEffectKind.Halation => Diffusion(a, P(1) * pixelScale, name, depth, true),
            StackEffectKind.AdaptiveSharpen =>
                Planar(depth) + ",cas=strength=" + amount + ":planes=7",
            StackEffectKind.LensFlare => Flare(a, P(1), P(2), depth, max),
            StackEffectKind.DropShadow => Shadow(a, P(1) * pixelScale, P(2), depth, max, pixelScale),
            StackEffectKind.MotionTrails => Temporal(a, name, depth, 5, "1 1 2 3 5"),
            StackEffectKind.TemporalShutterBlur => Temporal(a, name, depth, 3, "1 1 1"),
            // Causal temporal approximation when hardware motion vectors are unavailable.
            StackEffectKind.OpticalFlowMotionBlur => OpticalShutter(a,name,depth,motionFlowRate,motionFlowStart),
            _ => throw new ArgumentOutOfRangeException(nameof(effect))
        };
    }

    private static (double X, double Y) Vector(double distance, double degrees)
    {
        var angle = degrees * Math.PI / 180;
        return (distance * Math.Cos(angle), distance * Math.Sin(angle));
    }

    private static string Add(string coordinate, double value) =>
        "(" + coordinate + "+(" + N(value) + "))";

    private static string Directional(string channel, double radius, double angle)
    {
        var (x, y) = Vector(radius, angle);
        return "(" + string.Join("+", Enumerable.Range(-4, 9).Select(i =>
            At(channel, Add("X", x * i / 4), Add("Y", y * i / 4)))) + ")/9";
    }

    private static string Chromatic(double amount, double angle, int depth)
    {
        var (x, y) = Vector(amount, angle);
        return Rgb(depth, c => c == "g" ? "g(X,Y)" :
            At(c, Add("X", c == "r" ? x : -x), Add("Y", c == "r" ? y : -y)));
    }

    private static string Radial(string channel, double strength, double cx, double cy)
    {
        return "(" + string.Join("+", Enumerable.Range(0, 5).Select(i =>
        {
            var t = N(strength * i / 4);
            return At(channel, "X+(W*" + N(cx) + "-X)*" + t,
                "Y+(H*" + N(cy) + "-Y)*" + t);
        })) + ")/5";
    }

    private static string Grain(double strength, double size, string clock, int depth,int version)
    {
        // Stateless hash of integer grain cells and clip-local grain time;
        // no RNG reset, frame-number dependence, or thread-local state.
        var scale = N(size);
        var hash = "sin((floor(X/" + scale + ")*12.9898+floor(Y/" + scale +
            ")*78.233+(" + clock + ")*37.719))*43758.5453";
        var noise = "(2*((" + hash + ")-floor(" + hash + "))-1)";
        if(version==1)
        {
            // Integer operations fit both HLSL uint32 and exact FFmpeg
            // double integer arithmetic. Preserve old projects' sine noise.
            var cell=Pixels(size);
            var initial=$"mod(floor(X/{cell})*257+floor(Y/{cell})*911+mod({clock},65521)*3571,65521)";
            var mixed=$"mod(({initial})*({initial})+12345,65521)";
            noise=$"(2*mod(({mixed})*25173+13849,65521)/65521-1)";
        }
        var max = depth == 10 ? 1023 : 255;
        return Rgb(depth, c => "clip(" + c + "(X,Y)+" + N(strength / 100) +
            "*" + N(max) + "*" + noise + ",0," + N(max) + ")", nearest: true);
    }

    private static string Displacement(double strength, double cycles, double phase, int depth)
    {
        var x = "X+" + N(strength) + "*sin(2*PI*Y/H*" + N(cycles) + "+" +
            N(phase * Math.PI / 180) + ")";
        return Rgb(depth, c => At(c, x, "Y"), At("alpha", x, "Y"));
    }

    private static string Flare(double strength, double cx, double cy, int depth, int max)
    {
        // Broad halo, bright core and one mirrored ghost. Analytic and
        // resolution-independent, not a simulated physical lens.
        string Radius(double x, double y) => "((X/W-" + N(x) + ")*(X/W-" + N(x) +
            ")+(Y/H-" + N(y) + ")*(Y/H-" + N(y) + "))";
        var d = Radius(cx, cy);
        var ghost = Radius(1 - cx, 1 - cy);
        var intensity = N(strength) + "*(0.65*exp(-180*" + d +
            ")+0.25*exp(-14*" + d + ")+0.10*exp(-100*" + ghost + "))";
        return Rgb(depth, c =>
        {
            var target = max * (c == "r" ? 1 : c == "g" ? .85 : .55);
            return c + "(X,Y)+(" + N(target) + "-" + c + "(X,Y))*(" + intensity + ")";
        }, nearest: true);
    }

    private static string Shadow(double strength, double distance, double angle, int depth, int max, double pixelScale)
    {
        var (x, y) = Vector(distance, angle);
        // Sample zero beyond the canvas rather than extending the edge matte.
        string Alpha(double dx, double dy)
        {
            var sx = Add("X", -x + dx);
            var sy = Add("Y", -y + dy);
            return "if(between(" + sx + ",0,W-1)*between(" + sy +
                ",0,H-1)," + At("alpha", sx, sy) + ",0)";
        }
        var soft = "(" + string.Join("+", new[] { Alpha(0, 0), Alpha(-3 * pixelScale, 0),
            Alpha(3 * pixelScale, 0), Alpha(0, -3 * pixelScale), Alpha(0, 3 * pixelScale) }) + ")/5";
        var alpha = "alpha(X,Y)";
        var combined = "(" + alpha + "+" + N(strength) + "*(" + soft +
            ")*(1-" + alpha + "/" + N(max) + "))";
        // Straight-alpha RGB over a black shadow. Fully opaque pixels keep
        // their RGB; transparent pixels gain a soft black alpha silhouette.
        return Rgb(depth, c => c + "(X,Y)*" + alpha + "/max(1," + combined + ")", combined);
    }

    private static string Branch(string name, string effect, string merge)
    {
        var id = "expanded" + name;
        return ",split=2[" + id + "original][" + id + "work];[" + id +
            "work]null" + effect + "[" + id + "processed];[" + id +
            "original][" + id + "processed]" + merge + "[" + id +
            "result];[" + id + "result]null";
    }

    private static string Diffusion(double strength, double radius, string name, int depth, bool redOnly)
    {
        var opacity = N(strength);
        var blend = "blend=" +
            (redOnly ? "c0_mode=normal:c1_mode=normal:" :
                "c0_mode=screen:c0_opacity=" + opacity +
                ":c1_mode=screen:c1_opacity=" + opacity + ":") +
            "c2_mode=screen:c2_opacity=" + opacity + ":c3_expr='A':shortest=1";
        return Format(depth) + Branch(name, ",gblur=sigma=" + N(radius) + ":planes=7", blend) + Restore(depth);
    }

    private static string TiltShift(double strength, double centre, double width, string name, int depth, double pixelScale)
    {
        var weight = N(strength) + "*min(1,max(0,(abs(Y/H-" + N(centre) +
            ")-" + N(width / 2) + ")/" + N(Math.Max(.05, .5 - width / 2)) + "))";
        return Planar(depth) + Branch(name, ",gblur=sigma=" + N(10 * pixelScale) + ":planes=7", Blend(weight));
    }

    private static string Blend(string weight)
    {
        var expression = "A*(1-(" + weight + "))+B*(" + weight + ")";
        return "blend=c0_expr='" + expression + "':c1_expr='" + expression +
            "':c2_expr='" + expression + "':c3_expr='A':shortest=1";
    }

    // Conservative cut guard: detect large average differences in any
    // colour plane at the sampling cadence, then bypass the blurred
    // appearance for the entire affected trailing window. Unlike tmix alone,
    // no previous-shot colours survive a detected boundary.
    private static string CutAwareMix(string prefix,int frames,string weights,int depth)
    {
        int max=(1<<depth)-1;
        string Avg(string plane)=>"("+string.Join("+",new[]{"0,0","0,1","1,0","1,1"}.Select(x=>plane+"("+x+")"))+")/4";
        var expr=$"if(gt(max({Avg("lum")},max({Avg("cb")},{Avg("cr")})),{N(max*35d/255)}),{max},0)";
        var gate=$"if(gt(val,0),{max},0)";
        return ",split=4["+prefix+"base]["+prefix+"ref]["+prefix+"mix]["+prefix+"det];"+
            "["+prefix+"mix]tmix=frames="+frames+":weights='"+weights+"'["+prefix+"blur];"+
            "["+prefix+"det]tpad=start=1:start_mode=clone,tblend=all_mode=difference,setpts=PTS-STARTPTS,"+
            "scale=2:2:flags=area,geq=lum='"+expr+"':cb='"+expr+"':cr='"+expr+"',"+
            "tmix=frames="+frames+",lut=y='"+gate+"':u='"+gate+"':v='"+gate+"'["+prefix+"mask];"+
            "["+prefix+"mask]["+prefix+"ref]scale=w=rw:h=rh:flags=neighbor["+prefix+"fullmask];"+
            "["+prefix+"blur]["+prefix+"base]["+prefix+"fullmask]maskedmerge=planes=7";
    }

    private static string OpticalShutter(double amount,string name,int depth,SequenceFrameRate? rate,double start)
    {
        // Unknown/adjustment clocks have no certified exposure window.
        // Bypass instead of smearing an uncertifiable cut.
        if(rate is null || !rate.IsValid) return "";
        int oversample=depth==8?4:1;
        double intervals=amount*2*oversample;
        int count=Math.Clamp((int)Math.Ceiling(intervals)+1,2,2*oversample+1);
        var weights=new[]{N(Math.Clamp(intervals-(count-2),0,1))}
            .Concat(Enumerable.Repeat("1",count-1));
        var prefix="flowshutter"+name;
        var high=(rate.Numerator*oversample).ToString(System.Globalization.CultureInfo.InvariantCulture)+"/"+
            rate.Denominator.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var tb=rate.Denominator.ToString(System.Globalization.CultureInfo.InvariantCulture)+"/"+
            rate.Numerator.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var clock="N+"+N(Math.Round(start*rate.Value));
        var alpha=depth==8?"yuva444p":"yuva444p10le";
        var colour=depth==8?"yuv444p":"yuv444p10le";
        // The original alpha-bearing stream is the first (duration-owning)
        // blend input. Padding never extends output or removes the last frame.
        // Native 10-bit fallback avoids minterpolate's 8-bit conversion.
        return ",settb="+tb+",setpts="+clock+",format="+alpha+",split=2["+prefix+"color]["+prefix+"original];"+
            "["+prefix+"color]format="+colour+",tpad=start=2:stop=5:start_mode=clone:stop_mode=clone,settb="+tb+",setpts=N"+
            (depth==8?",minterpolate=fps="+high+":mi_mode=mci:mc_mode=aobmc:me_mode=bidir:vsbmc=1:scd=fdiff":"")+
            CutAwareMix(prefix,count,string.Join(" ",weights),depth)+
            (oversample>1?",select='not(mod(n,"+oversample+"))'":"")+
            ",trim=start_frame=2,settb="+tb+",setpts="+clock+",format="+alpha+"["+prefix+"filtered];"+
            "["+prefix+"original]["+prefix+"filtered]blend=c0_expr=B:c1_expr=B:c2_expr=B:c3_expr=A:shortest=0:repeatlast=0";
    }

    private static string Temporal(double amount, string name, int depth, int frames, string weights) =>
        Planar(depth) + Branch(name, ",tmix=frames=" + frames + ":weights='" + weights +
            "':planes=7", Blend(N(amount)));
}
