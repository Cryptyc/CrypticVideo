using System.Text.Json;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal sealed record UserAnimationPreset(string Name,double Duration,IReadOnlyList<ClipKeyframe> Keys);
internal static class UserAnimationPresets
{
    private const int MaxBytes = 2*1024*1024;
    private static string PathName => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo","AnimationPresets.json");
    internal static bool Valid(UserAnimationPreset? p) => p is not null &&
        !string.IsNullOrWhiteSpace(p.Name) && p.Name.Length<=80 && double.IsFinite(p.Duration) && p.Duration>0 &&
        p.Keys is {Count:>0 and <=2048} && p.Keys.All(k => k is not null && Enum.IsDefined(k.Property) &&
            Enum.IsDefined(k.Easing) && double.IsFinite(k.Time) && k.Time>=0 && k.Time<=p.Duration &&
            k.Value==ClipKeyframeMath.ClampValue(k.Property,k.Value) &&
            double.IsFinite(k.BezierOut) && Math.Abs(k.BezierOut)<=1 &&
            double.IsFinite(k.BezierIn) && Math.Abs(k.BezierIn)<=1 &&
            ClipKeyframeMath.ValidTimeControls(k.BezierTimeOut,k.BezierTimeIn)) &&
        p.Keys.Select(k=>(k.Property,ClipKeyframeMath.TimeSlot(k.Time))).Distinct().Count()==p.Keys.Count;

    internal static UserAnimationPreset Capture(TimelineClip clip,string name)
    {
        var preset = new UserAnimationPreset(name.Trim(),clip.Duration,clip.Keyframes.ToArray());
        if (!Valid(preset)) throw new ArgumentException("Enter a name (1–80 characters) and animate at least one valid property.");
        return preset;
    }
    internal static List<UserAnimationPreset> Load()
    {
        try
        {
            if (!File.Exists(PathName) || new FileInfo(PathName).Length>MaxBytes) return new();
            return (JsonSerializer.Deserialize<List<UserAnimationPreset>>(File.ReadAllText(PathName)) ?? new())
                .Where(Valid).Take(128).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }
    internal static void Save(List<UserAnimationPreset> presets)
    {
        if (presets.Count>128 || presets.Any(p=>!Valid(p))) throw new ArgumentException("Invalid animation preset library.");
        var json=JsonSerializer.Serialize(presets);
        if(System.Text.Encoding.UTF8.GetByteCount(json)>MaxBytes) throw new ArgumentException("Preset library exceeds 2 MiB.");
        AtomicFile.WriteAllText(PathName,json);
    }
    internal static IReadOnlyList<ClipKeyframe> Fit(UserAnimationPreset preset,TimelineClip clip,double fps)
    {
        if (!Valid(preset) || !double.IsFinite(fps) || fps<=0 || !double.IsFinite(clip.Duration) ||
            clip.Duration<1/fps || clip.Keyframes.Count+preset.Keys.Count>2048) return Array.Empty<ClipKeyframe>();
        if(preset.Keys.Any(k=>clip.IsAdjustmentLayer!=(k.Property==ClipKeyframeProperty.AdjustmentStrength) ||
            (clip.IsAudio && k.Property!=ClipKeyframeProperty.VolumeDb) ||
            clip.Keyframes.Any(existing=>existing.Property==k.Property))) return Array.Empty<ClipKeyframe>();
        var end=Math.Floor(clip.Duration*fps+1e-6);
        var keys=preset.Keys.Select(k=>k with {Time=Math.Clamp(Math.Round(k.Time/preset.Duration*end),0,end)/fps}).ToArray();
        return keys.Select(k=>(k.Property,ClipKeyframeMath.TimeSlot(k.Time))).Distinct().Count()==keys.Length
            ? keys : Array.Empty<ClipKeyframe>();
    }
}
