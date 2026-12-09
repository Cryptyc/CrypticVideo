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
    { 0=>effect with { AmountKeys=keys }, 1=>effect with { Parameter1Keys=keys },
        2=>effect with { Parameter2Keys=keys }, _=>throw new ArgumentOutOfRangeException(nameof(slot)) };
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
            var value = ClipKeyframeMath.Ease(
                (time - previous.Time) / (next.Time - previous.Time),
                previous.Easing);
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
        var at = Math.Round(time * Math.Max(1, fps)) / Math.Max(1, fps);
        var existing = effect.AmountKeys ?? Array.Empty<StackAmountKeyframe>();
        var old = existing.FirstOrDefault(k => Math.Abs(k.Time - at) <
            0.5 / Math.Max(1, fps));
        var next = existing.Where(k => old is null || !ReferenceEquals(k, old))
            .Append(new StackAmountKeyframe(at, amount,
                old?.Easing ?? KeyframeEasing.Linear))
            .OrderBy(k => k.Time).ToArray();
        if (next.Length > 64)
            throw new InvalidOperationException("Maximum 64 animated points per effect.");
        return next;
    }

    public static IReadOnlyList<StackAmountKeyframe> RemoveAt(
        StackEffect effect, double time, double fps)
    {
        return (effect.AmountKeys ?? Array.Empty<StackAmountKeyframe>())
            .Where(k => Math.Abs(k.Time - time) > 0.5 / Math.Max(1, fps))
            .ToArray();
    }

    public static string Curve(StackEffect effect, string clock = "T")
    {
        var points = effect.AmountKeys;
        if (points is not { Count: > 0 }) return N(effect.Amount);
        var expression = N(points[^1].Amount);
        for (var i = points.Count - 2; i >= 0; i--)
        {
            var a = points[i];
            var b = points[i + 1];
            var span = N(b.Time - a.Time);
            var fraction = $"(({clock}-{N(a.Time)})/{span})";
            var eased = a.Easing switch
            {
                KeyframeEasing.EaseIn => $"{fraction}*{fraction}",
                KeyframeEasing.EaseOut =>
                    $"1-(1-{fraction})*(1-{fraction})",
                KeyframeEasing.EaseInOut =>
                    $"{fraction}*{fraction}*(3-2*{fraction})",
                KeyframeEasing.Hold => "0",
                _ => fraction
            };
            var next = $"({N(a.Amount)}+({N(b.Amount - a.Amount)})*({eased}))";
            expression = $"if(lt({clock}\\,{N(b.Time)})\\,{next}\\,{expression})";
        }
        return $"if(lt({clock}\\,{N(points[0].Time)})\\,{N(points[0].Amount)}\\,{expression})";
    }

    public static StackEffect Rebase(StackEffect effect,double from,double duration,double fps=30)
    {
        var result=RebaseAmount(effect,from,duration,fps);
        for(int slot=1;slot<=2;slot++)
            if(Keys(effect,slot) is { Count: > 0 })
                result=WithKeys(result,slot,RebaseAmount(AsAmount(effect,slot),from,duration,fps).AmountKeys);
        return result;
    }

    private static StackEffect RebaseAmount(StackEffect effect, double from,
        double duration, double fps)
    {
        var keys = effect.AmountKeys;
        if (keys is not { Count: > 0 }) return effect;
        if (duration <= 0) return effect with
        { AmountKeys = Array.Empty<StackAmountKeyframe>() };

        var list = new List<StackAmountKeyframe>
        {
            new(0, Evaluate(effect, from))
        };
        list.AddRange(keys.Where(k => k.Time > from + 1e-5 &&
            k.Time < from + duration - 1e-5)
            .Select(k => k with { Time = k.Time - from }));
        list.Add(new StackAmountKeyframe(duration, Evaluate(effect, from + duration)));

        // Preserve the shape at boundaries of eased intervals. Split/slice
        // uses per-frame sampling (bounded to 32 per cropped segment) only
        // for intervals that started before the new trim region.
        for (var i = 0; i + 1 < keys.Count; i++)
        {
            var a = keys[i];
            var b = keys[i + 1];
            if (a.Easing is KeyframeEasing.Linear or KeyframeEasing.Hold ||
                (a.Time >= from && b.Time <= from + duration))
                continue;
            var start = Math.Max(from, a.Time);
            var end = Math.Min(from + duration, b.Time);
            if (end <= start) continue;
            var steps = Math.Min(32, Math.Max(2,
                (int)Math.Round((end - start) * fps)));
            for (var step = 1; step < steps; step++)
            {
                var t = start + (end - start) * step / steps;
                list.Add(new StackAmountKeyframe(t - from, Evaluate(effect, t)));
            }
        }
        var ordered = list.OrderBy(k => k.Time)
            .GroupBy(k => Math.Round(k.Time * Math.Max(1, fps)))
            .Select(g => g.First()).ToArray();
        // JSON project validation caps animation at 64 keyframes.
        return effect with { AmountKeys = ordered.Length <= 64
            ? ordered : Enumerable.Range(0,64).Select(i=>ordered[(int)Math.Round(i*(ordered.Length-1)/63d)]).ToArray() };
    }

    public static StackEffect FitToDuration(StackEffect effect,double duration)
    {
        var result=FitAmount(effect,duration);
        for(int slot=1;slot<=2;slot++)
            if(Keys(effect,slot) is { Count: > 0 })
                result=WithKeys(result,slot,FitAmount(AsAmount(effect,slot),duration).AmountKeys);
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
