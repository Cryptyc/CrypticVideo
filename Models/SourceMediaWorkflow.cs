using System.Text.Json.Serialization;

namespace CrypticVideo.Models;

/// <summary>Source coordinates are independent of sequence frame rates.</summary>
public sealed record SourceMarker(string Id, string Name, double Time);
public sealed record SourceSubclip(string Id, string Name, double In, double Out);
public enum SourceAudioMapping { Original, SwapStereo, LeftToBoth, RightToBoth }

/// <summary>File-independent primary corrections; no clip-local animation or masks.</summary>
public sealed record SourceCorrection(double Exposure = 0, double Temperature = 0,
    double Tint = 0, bool Enabled = true)
{
    public ColorGrade ToGrade() => new(Exposure: Exposure, Temperature: Temperature,
        Tint: Tint, Enabled: Enabled);
    [JsonIgnore] public bool IsNeutral => ToGrade().IsNeutral;
    [JsonIgnore] public bool IsValid => ColorGrade.IsValid(ToGrade());
}

/// <summary>Production metadata reported by the camera/container, not inferred.</summary>
public sealed record CameraMetadata(string Make = "", string Model = "",
    string Created = "", string Reel = "", string Scene = "", string Take = "")
{
    [JsonIgnore] public bool IsValid => new[] { Make, Model, Created, Reel, Scene, Take }
        .All(s => s is not null && s.Length <= 256);
    public override string ToString() => string.Join(" • ", new[]
    {
        Make, Model, Created, Reel.Length == 0 ? "" : "Reel " + Reel,
        Scene.Length == 0 ? "" : "Scene " + Scene, Take.Length == 0 ? "" : "Take " + Take
    }.Where(s => !string.IsNullOrWhiteSpace(s)));
}

/// <summary>Replace collections rather than mutate them, so save snapshots are independent.</summary>
public sealed record SourceMediaSettings(SourceCorrection? Correction = null,
    SourceAudioMapping AudioMapping = SourceAudioMapping.Original,
    IReadOnlyList<SourceMarker>? Markers = null, IReadOnlyList<SourceSubclip>? Subclips = null,
    IReadOnlyList<StackEffect>? Effects = null, SourceTranscript? Transcript = null)
{
    public const int MaxAnnotations = 1024;
    [JsonIgnore] public IReadOnlyList<StackEffect> EffectList => Effects ?? Array.Empty<StackEffect>();
    [JsonIgnore] public IReadOnlyList<SourceMarker> MarkerList => Markers ?? Array.Empty<SourceMarker>();
    [JsonIgnore] public IReadOnlyList<SourceSubclip> SubclipList => Subclips ?? Array.Empty<SourceSubclip>();
    [JsonIgnore] public double RequiredEnd => Math.Max(MarkerList.Select(m => m.Time).DefaultIfEmpty(0).Max(),
        SubclipList.Select(s => s.Out).DefaultIfEmpty(0).Max());

    public static bool SupportsMapping(bool audio, string? layout, SourceAudioMapping mapping) =>
        Enum.IsDefined(mapping) && (mapping == SourceAudioMapping.Original ||
            (audio && string.Equals(layout, "stereo", StringComparison.OrdinalIgnoreCase)));

    public static bool IsValid(SourceMediaSettings? value, double duration, bool video,
        bool audio, string? layout, bool validateTranscript = true)
    {
        if (value is null || !double.IsFinite(duration) || duration <= 0 ||
            value.Correction is { IsValid: false } ||
            (!video && value.Correction is { IsNeutral: false }) ||
            !SupportsMapping(audio, layout, value.AudioMapping) ||
            value.MarkerList.Count > MaxAnnotations || value.SubclipList.Count > MaxAnnotations ||
            !ValidEffects(value.EffectList, video, audio) ||
            (validateTranscript && !SourceTranscript.Valid(value.Transcript, duration, audio)))
            return false;

        var ids = new HashSet<string>(StringComparer.Ordinal);
        return value.MarkerList.All(m => m is not null && Named(m.Id, m.Name) &&
                ids.Add(m.Id) && double.IsFinite(m.Time) && m.Time >= 0 && m.Time <= duration) &&
            value.SubclipList.All(s => s is not null && Named(s.Id, s.Name) &&
                ids.Add(s.Id) && double.IsFinite(s.In) && double.IsFinite(s.Out) &&
                s.In >= 0 && s.Out > s.In && s.Out <= duration);
    }

    private static bool Named(string? id, string? name) => !string.IsNullOrWhiteSpace(id) &&
        id.Length <= 64 && !string.IsNullOrWhiteSpace(name) && name.Length <= 128;

    /// <summary>Keep valid entries, including independent categories, rather
    /// than erase a complete source's editorial metadata on one bad record.</summary>
    internal static SourceMediaSettings Repair(SourceMediaSettings? value, double duration,
        bool video, bool audio, string? layout, Action<string> note)
    {
        if (value is null) { note("missing source settings"); return new(); }
        var correction = value.Correction;
        if (correction is { IsValid: false } || (!video && correction is { IsNeutral: false }))
        { correction = null; note("source colour correction"); }
        var mapping = value.AudioMapping;
        if (!SupportsMapping(audio, layout, mapping))
        { mapping = SourceAudioMapping.Original; note("source audio channel mapping"); }

        var annotationIds = new HashSet<string>(StringComparer.Ordinal);
        var markers = new List<SourceMarker>();
        foreach (var m in value.MarkerList)
        {
            if (m is null || !Named(m.Id, m.Name) || !double.IsFinite(m.Time) ||
                m.Time < 0 || m.Time > duration || markers.Count >= MaxAnnotations ||
                !annotationIds.Add(m.Id)) continue;
            markers.Add(m);
        }
        if (markers.Count != value.MarkerList.Count)
            note($"{value.MarkerList.Count - markers.Count} invalid or excess source marker(s)");
        var subclips = new List<SourceSubclip>();
        foreach (var s in value.SubclipList)
        {
            if (s is null || !Named(s.Id, s.Name) || !double.IsFinite(s.In) ||
                !double.IsFinite(s.Out) || s.In < 0 || s.Out <= s.In || s.Out > duration ||
                subclips.Count >= MaxAnnotations || !annotationIds.Add(s.Id)) continue;
            subclips.Add(s);
        }
        if (subclips.Count != value.SubclipList.Count)
            note($"{value.SubclipList.Count - subclips.Count} invalid or excess source subclip(s)");
        var effects = new List<StackEffect>();
        var effectIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in value.EffectList)
        {
            if (e is null || effects.Count >= StackEffectRules.MaxPerClip ||
                !ValidEffects(new[] { e }, video, audio) || !effectIds.Add(e.Id)) continue;
            effects.Add(e);
        }
        if (effects.Count != value.EffectList.Count)
            note($"{value.EffectList.Count - effects.Count} invalid or excess source effect(s)");
        var transcript = value.Transcript;
        if (!SourceTranscript.Valid(transcript, duration, audio))
        { transcript = null; note("invalid source transcript"); }
        return value with
        {
            Transcript = transcript,
            Correction = correction, AudioMapping = mapping,
            Markers = value.Markers is null ? null : markers.ToArray(),
            Subclips = value.Subclips is null ? null : subclips.ToArray(),
            Effects = value.Effects is null ? null : effects.ToArray()
        };
    }

    internal static bool ValidEffects(IReadOnlyList<StackEffect> effects, bool video, bool audio)
    {
        if (effects.Count > StackEffectRules.MaxPerClip) return false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        return effects.All(e => e is not null &&
            StackEffectRules.CanApplyToSource(e.Kind) &&
            (StackEffectRules.IsAudio(e.Kind) ? audio : video) &&
            StackEffectRules.IsValid(e, StackEffectRules.IsAudio(e.Kind)) &&
            e.AmountKeys is not { Count: > 0 } &&
            string.IsNullOrEmpty(e.GroupId) && ids.Add(e.Id));
    }

    public static string AudioFilter(SourceAudioMapping mapping) => mapping switch
    {
        SourceAudioMapping.Original => "",
        SourceAudioMapping.SwapStereo => "pan=stereo|c0=c1|c1=c0,",
        SourceAudioMapping.LeftToBoth => "pan=stereo|c0=c0|c1=c0,",
        SourceAudioMapping.RightToBoth => "pan=stereo|c0=c1|c1=c1,",
        _ => throw new ArgumentOutOfRangeException(nameof(mapping))
    };
}

