using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Clip-local amount animation for individual stack instances. Preset
/// instances own their own immutable keyframes. Shortening/slicing clips
/// re-bases the curves so preview windows and trimmed clips interpolate
/// at the same times as full export.
/// </summary>
internal static class StackEffectAutomation
{
    private static string N(double value) => ClipEffectFilterBuilder.Number(value);

    internal static IReadOnlyList<StackAmountKeyframe>? Keys(StackEffect effect,int slot) => slot switch
    { 0=>effect.AmountKeys, 1=>effect.Parameter1Keys, 2=>effect.Parameter2Keys,
        _=>throw new ArgumentOutOfRangeException(nameof(slot)) };
    internal static StackEffect WithKeys(StackEffect effect,int slot,IReadOnlyList<StackAmountKeyframe>? keys) => slot switch
    { 0=>effect with { AmountKeys=keys, AmountEndpoints=null },
        1=>effect with { Parameter1Keys=keys, Parameter1Endpoints=null },
        2=>effect with { Parameter2Keys=keys, Parameter2Endpoints=null }, _=>throw new ArgumentOutOfRangeException(nameof(slot)) };
    internal static StackEffect WithValue(StackEffect effect,int slot,double value) => slot switch
    { 0=>effect with { Amount=value }, 1=>effect with { Parameter1=value },
        2=>effect with { Parameter2=value }, _=>throw new ArgumentOutOfRangeException(nameof(slot)) };
    internal static double BaseValue(StackEffect effect,int slot) => slot==0?effect.Amount:StackEffectRules.ParameterValue(effect,slot);
    internal static StackEffect Detach(StackEffect effect) => effect with {
        AmountKeys=effect.AmountKeys?.ToArray(), Parameter1Keys=effect.Parameter1Keys?.ToArray(),
        Parameter2Keys=effect.Parameter2Keys?.ToArray() };
    private static StackEffect AsAmount(StackEffect effect,int slot) =>
        slot==0?effect:effect with { Amount=BaseValue(effect,slot), AmountKeys=Keys(effect,slot) };
    public static double Evaluate(StackEffect effect,double time,int slot) => Evaluate(AsAmount(effect,slot),time);
    public static string Curve(StackEffect effect,string clock,int slot) => Curve(AsAmount(effect,slot),clock);
    public static IReadOnlyList<StackAmountKeyframe> RemoveAt(StackEffect effect,double time,double fps,int slot) =>
        RemoveAt(AsAmount(effect,slot),time,fps);
    public static IReadOnlyList<StackAmountKeyframe> Set(StackEffect effect,double time,double amount,double fps,int slot)
    {
        if(slot==0)return Set(effect,time,amount,fps);
        if(StackEffectRules.Parameter(effect.Kind,slot) is not { } range ||
            !double.IsFinite(time) || time<0 || time>24*3600 || !double.IsFinite(amount) ||
            amount<range.Min || amount>range.Max)throw new ArgumentOutOfRangeException(nameof(amount));
        return SetCore(AsAmount(effect,slot),time,amount,fps);
    }

    public static double Evaluate(StackEffect effect, double time)
    {
        var keys = effect.AmountKeys;
        if (keys is not { Count: > 0 }) return effect.Amount;
        if (time <= keys[0].Time) return keys[0].Amount;
        for (var i = 1; i < keys.Count; i++)
        {
            var previous = keys[i - 1];
            var next = keys[i];
            if (time >= next.Time) continue;
            if (next.Time <= previous.Time) return next.Amount;
            var t = Math.Clamp((time - previous.Time) / (next.Time - previous.Time),0,1);
            var value = previous.Easing == KeyframeEasing.Bezier
                ? ClipKeyframeMath.Cubic(0,previous.CurveOut,previous.CurveIn,1,t)
                : ClipKeyframeMath.Ease(t,previous.Easing);
            return previous.Amount + (next.Amount - previous.Amount) * value;
        }
        return keys[^1].Amount;
    }

    public static IReadOnlyList<StackAmountKeyframe> Set(
        StackEffect effect, double time, double amount, double fps)
    {
        var range = StackEffectRules.Range(effect.Kind);
        if (!double.IsFinite(time) || time < 0 || time > 24 * 3600 ||
            !double.IsFinite(amount) || amount < range.Min || amount > range.Max)
            throw new ArgumentOutOfRangeException(nameof(amount));
        return SetCore(effect,time,amount,fps);
    }

    private static IReadOnlyList<StackAmountKeyframe> SetCore(StackEffect effect,double time,double amount,double fps)
    {
        // Callers supply clip-local frame-snapped time, including the
        // exact terminal boundary of a non-frame-aligned clip.
        var at = time;
        var existing = effect.AmountKeys ?? Array.Empty<StackAmountKeyframe>();
        var old = existing.Where(k=>Math.Abs(k.Time-at)<.5/Math.Max(1,fps))
            .OrderBy(k=>Math.Abs(k.Time-at)).FirstOrDefault();
        if(old is not null)at=old.Time;
        var next = existing.Where(k => old is null || !ReferenceEquals(k, old))
            .Append(old is null ? new StackAmountKeyframe(at,amount) : old with {Time=at,Amount=amount})
            .OrderBy(k => k.Time).ToArray();
        if (next.Length > 64)
            throw new InvalidOperationException("Maximum 64 animated points per effect.");
        return next;
    }

    public static IReadOnlyList<StackAmountKeyframe> RemoveAt(
        StackEffect effect, double time, double fps)
    {
        var keys=effect.AmountKeys ?? Array.Empty<StackAmountKeyframe>();
        var nearest=keys.Where(k=>Math.Abs(k.Time-time)<=.5/Math.Max(1,fps))
            .OrderBy(k=>Math.Abs(k.Time-time)).FirstOrDefault();
        return keys.Where(k=>k!=nearest).ToArray();
    }

    public static string Curve(StackEffect effect, string clock = "T")
    {
        var points = effect.AmountKeys;
        if (points is not { Count: > 0 }) return N(effect.Amount);
        var precise=points.Any(k=>k.Easing==KeyframeEasing.Bezier);
        string F(double v)=>precise?v.ToString("G17",System.Globalization.CultureInfo.InvariantCulture):N(v);
        var expression = F(points[^1].Amount);
        for (var i = points.Count - 2; i >= 0; i--)
        {
            var a = points[i];
            var b = points[i + 1];
            var span = F(b.Time - a.Time);
            var fraction = $"(({clock}-({F(a.Time)}))/({span}))";
            var eased = a.Easing switch
            {
                KeyframeEasing.EaseIn => $"{fraction}*{fraction}",
                KeyframeEasing.EaseOut =>
                    $"1-(1-{fraction})*(1-{fraction})",
                KeyframeEasing.EaseInOut =>
                    $"{fraction}*{fraction}*(3-2*{fraction})",
                KeyframeEasing.Hold => "0",
                KeyframeEasing.Bezier => $"({fraction}*(({F(3*a.CurveOut)})+{fraction}*(({F(3*(a.CurveIn-2*a.CurveOut))})+{fraction}*({F(1+3*(a.CurveOut-a.CurveIn))}))))",
                _ => fraction
            };
            var next = $"({F(a.Amount)}+({F(b.Amount - a.Amount)})*({eased}))";
            expression = $"if(lt({clock}\\,{F(b.Time)})\\,{next}\\,{expression})";
        }
        return $"if(lt({clock}\\,{F(points[0].Time)})\\,{F(points[0].Amount)}\\,{expression})";
    }

    public static StackEffect Rebase(StackEffect effect,double from,double duration,double fps=30)
    {
        var result=effect;
        for(int slot=0;slot<=2;slot++)
        {
            if(Keys(effect,slot) is not { Count: > 0 })continue;
            var basis=StackEffectRules.Endpoints(effect,slot);
            var rebased=RebaseAmount(AsAmount(effect,slot),from,duration,fps).AmountKeys;
            result=WithKeys(result,slot,rebased);
            if(rebased is not { Count: > 0 })continue;
            result=slot switch {
                0=>result with { AmountEndpoints=basis },
                1=>result with { Parameter1Endpoints=basis },
                _=>result with { Parameter2Endpoints=basis }
            };
        }
        return result;
    }

    private static StackAmountKeyframe Subsegment(StackAmountKeyframe left,StackAmountKeyframe right,
        double begin,double end,double newTime)
    {
        var t0=Math.Clamp((begin-left.Time)/(right.Time-left.Time),0,1);
        var t1=Math.Clamp((end-left.Time)/(right.Time-left.Time),0,1);
        if(left.Easing is KeyframeEasing.Linear or KeyframeEasing.Hold)
            return left with {Time=newTime,Amount=left.Amount+(right.Amount-left.Amount)*ClipKeyframeMath.Ease(t0,left.Easing)};
        var (first,second)=left.Easing switch
        {
            KeyframeEasing.Bezier=>(left.CurveOut,left.CurveIn),
            KeyframeEasing.EaseIn=>(0d,1d/3),
            KeyframeEasing.EaseOut=>(2d/3,1d),
            _=>(0d,1d)
        };
        var (a,b,c,d)=ClipKeyframeMath.Subcurve(0,first,second,1,t0,t1);
        var span=d-a;
        var outValue=span>1e-14?Math.Clamp((b-a)/span,0,1):0;
        var inValue=span>1e-14?Math.Clamp((c-a)/span,outValue,1):1;
        return new StackAmountKeyframe(newTime,Math.Clamp(left.Amount+(right.Amount-left.Amount)*a,
            Math.Min(left.Amount,right.Amount),Math.Max(left.Amount,right.Amount)),KeyframeEasing.Bezier)
            {CurveOut=outValue,CurveIn=inValue};
    }

    private static StackEffect RebaseAmount(StackEffect effect,double from,double duration,double fps)
    {
        if(effect.AmountKeys is not {Count:>0} keys)return effect;
        if(duration<=0)return effect with {AmountKeys=Array.Empty<StackAmountKeyframe>()};
        var end=from+duration;
        if(end<=keys[0].Time || from>=keys[^1].Time)
            return effect with {AmountKeys=new[]{new StackAmountKeyframe(0,Evaluate(effect,from))}};
        var result=new SortedDictionary<double,StackAmountKeyframe>();
        foreach(var key in keys)
            if(key.Time>=from&&key.Time<=end)
                result[key.Time-from]=key with {Time=key.Time-from};
        for(var i=1;i<keys.Count;i++)
        {
            var left=keys[i-1];var right=keys[i];
            var lo=Math.Max(from,left.Time);var hi=Math.Min(end,right.Time);
            if(hi-lo<1e-5 || (lo==left.Time&&hi==right.Time))continue;
            result[lo-from]=Subsegment(left,right,lo,hi,lo-from);
            if(hi<right.Time)result[hi-from]=new StackAmountKeyframe(hi-from,Evaluate(effect,hi));
        }
        // Original keys plus clipped boundary replacements cannot exceed
        // the authored key budget. Avoid decimation of untouched segments.
        return effect with {AmountKeys=result.Values.ToArray()};
    }

    internal static StackEffect InsertEvaluated(StackEffect effect,int slot,double time,double fps)
    {
        if(!double.IsFinite(time)||time<0||!double.IsFinite(fps)||fps<=0)
            throw new InvalidOperationException("Invalid key time.");
        var keys=Keys(effect,slot)?.ToList() ?? new List<StackAmountKeyframe>();
        if(keys.Any(k=>Math.Abs(k.Time-time)<1e-5))return effect;
        if(keys.Count>=64)throw new InvalidOperationException("Maximum 64 animated points per effect.");
        var left=keys.LastOrDefault(k=>k.Time<time);var right=keys.FirstOrDefault(k=>k.Time>time);
        if(left is not null && right is not null)
        {
            keys[keys.IndexOf(left)]=Subsegment(left,right,left.Time,time,left.Time);
            keys.Add(Subsegment(left,right,time,right.Time,time));
        }
        else
        {
            if(keys.Count==0&&time>1/fps)keys.Add(new StackAmountKeyframe(0,BaseValue(effect,slot)));
            keys.Add(new StackAmountKeyframe(time,Evaluate(effect,time,slot)));
        }
        var sorted=keys.OrderBy(k=>k.Time).ToArray();
        return slot switch
        {
            0=>effect with {AmountKeys=sorted},
            1=>effect with {Parameter1Keys=sorted},
            2=>effect with {Parameter2Keys=sorted},
            _=>throw new ArgumentOutOfRangeException(nameof(slot))
        };
    }

    // Segment edits change the immutable key record, not a render-only
    // approximation. Keep the appearance basis unless endpoints change.
    internal static StackEffect SetCurve(StackEffect effect,int slot,double time,KeyframeEasing easing,double outValue,double inValue)
    {
        if (!Enum.IsDefined(easing) || !double.IsFinite(outValue) || !double.IsFinite(inValue) ||
            outValue<0 || inValue>1 || outValue>inValue) throw new InvalidOperationException("Invalid ordered curve handles.");
        var keys=Keys(effect,slot)?.ToArray() ?? Array.Empty<StackAmountKeyframe>();
        var i=Array.FindIndex(keys,k=>Math.Abs(k.Time-time)<1e-8);
        if(i<0 || i+1>=keys.Length) return effect;
        keys[i]=keys[i] with { Easing=easing, CurveOut=outValue,CurveIn=inValue };
        return slot switch
        {
            0=>effect with {AmountKeys=keys},
            1=>effect with {Parameter1Keys=keys},
            2=>effect with {Parameter2Keys=keys},
            _=>effect
        };
    }

    public static StackEffect FitToDuration(StackEffect effect,double duration)
    {
        var result=FitAmount(effect,duration);
        for(int slot=1;slot<=2;slot++)
            if(Keys(effect,slot) is { Count: > 0 })
            {
                var fitted=FitAmount(AsAmount(effect,slot),duration).AmountKeys;
                result=slot==1?result with { Parameter1Keys=fitted }:result with { Parameter2Keys=fitted };
            }
        return result;
    }

    private static StackEffect FitAmount(StackEffect effect, double duration)
    {
        if (effect.AmountKeys is not { Count: > 0 } keys)
            return effect with { AmountKeys = Array.Empty<StackAmountKeyframe>() };
        var max = keys.Max(k => k.Time);
        if (max <= duration) return effect;
        var ratio = duration / max;
        var scaled = keys.Select(k => k with { Time = k.Time * ratio })
            .OrderBy(k => k.Time).ToArray();
        return effect with { AmountKeys = scaled };
    }
}
