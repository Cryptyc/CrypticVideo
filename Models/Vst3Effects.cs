namespace CrypticVideo.Models;

/// <summary>
/// Portable identification and settings for a third-party VST 3 *effect*.
/// The plug-in's executable code is NEVER embedded in project files. An
/// unresolved class/path remains in the project for later relinking.
/// </summary>
public sealed record Vst3EffectInstance(
    string Id,
    string ModulePath,
    string ClassId,
    string Name,
    bool Enabled = true,
    string StateBase64 = "",
    IReadOnlyList<Vst3ParameterSetting>? Parameters = null)
{
    public static int MaxPerChain => 12;
    public bool Active => Enabled && ModulePath.Length > 0 && ClassId.Length > 0;

    public static bool IsValid(Vst3EffectInstance? instance) =>
        instance is not null &&
        instance.Id is { Length: > 0 and <= 128 } &&
        instance.ModulePath is { Length: > 0 and <= 4096 } &&
        instance.ModulePath.EndsWith(".vst3", StringComparison.OrdinalIgnoreCase) &&
        instance.ClassId is { Length: 32 } &&
        instance.ClassId.All(Uri.IsHexDigit) &&
        instance.Name is { Length: > 0 and <= 128 } &&
        instance.StateBase64 is { Length: <= 2_800_000 } &&
        (instance.Parameters is null ||
         instance.Parameters.Count <= 256 &&
         instance.Parameters.All(Vst3ParameterSetting.IsValid) &&
         instance.Parameters.Select(p => p.ParameterId).Distinct().Count() ==
             instance.Parameters.Count);
}

/// <summary>Host-normalised parameter [0,1] and piecewise linear automation.
/// Clip lanes are clip-local seconds; track and master lanes use sequence time.
/// Each host execution starts its automation clock at the appropriate origin.
/// </summary>
public sealed record Vst3ParameterSetting(uint ParameterId, double Value = 0,
    IReadOnlyList<Vst3AutomationPoint>? Keys = null)
{
    public static bool IsValid(Vst3ParameterSetting? setting) =>
        setting is not null &&
        double.IsFinite(setting.Value) && setting.Value is >= 0 and <= 1 &&
        (setting.Keys is null ||
         setting.Keys.Count <= 2048 &&
         setting.Keys.All(k => k is not null &&
             double.IsFinite(k.Time) && k.Time is >= 0 and <= 86400 &&
             double.IsFinite(k.Value) && k.Value is >= 0 and <= 1) &&
         setting.Keys.Zip(setting.Keys.Skip(1)).All(pair =>
             pair.First.Time < pair.Second.Time));

    public double At(double seconds)
    {
        var points = Keys;
        if (points is not { Count: > 0 }) return Value;
        if (seconds <= points[0].Time) return points[0].Value;
        if (seconds >= points[^1].Time) return points[^1].Value;
        var low = 0;
        var high = points.Count - 1;
        while (high - low > 1)
        {
            var mid = low + (high - low) / 2;
            if (seconds < points[mid].Time) high = mid;
            else low = mid;
        }
        var left = points[low];
        var right = points[high];
        return left.Value + (right.Value - left.Value) *
            ((seconds - left.Time) / (right.Time - left.Time));
    }
}

public sealed record Vst3AutomationPoint(double Time, double Value);

public static class Vst3EffectRules
{
    public static bool Valid(IReadOnlyList<Vst3EffectInstance>? chain) =>
        chain is null || chain.Count <= Vst3EffectInstance.MaxPerChain &&
        chain.All(Vst3EffectInstance.IsValid) &&
        chain.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() == chain.Count;

    /// <summary>
    /// Keeps the valid, uniquely identified instances of a chain (up to the
    /// per-chain limit) so one corrupt plug-in never discards the rest.
    /// </summary>
    public static List<Vst3EffectInstance>? Repair(
        IReadOnlyList<Vst3EffectInstance>? chain)
    {
        if (chain is null) return null;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        return chain.Where(effect => Vst3EffectInstance.IsValid(effect) &&
                ids.Add(effect.Id))
            .Take(Vst3EffectInstance.MaxPerChain).ToList();
    }

    public static IReadOnlyList<Vst3EffectInstance> Active(
        IReadOnlyList<Vst3EffectInstance>? chain) =>
        chain?.Where(p => p.Active).ToArray() ?? Array.Empty<Vst3EffectInstance>();

    public static IReadOnlyList<Vst3EffectInstance> Rebase(
        IReadOnlyList<Vst3EffectInstance> chain, double start, double end) =>
        chain.Select(instance => instance with
        {
            Parameters = instance.Parameters?.Select(parameter => parameter with
            {
                Keys = parameter.Keys?.Where(k => k.Time >= start &&
                    k.Time <= end).Select(k => k with { Time = k.Time - start })
                    .ToArray()
            }).ToArray()
        }).ToArray();
}
