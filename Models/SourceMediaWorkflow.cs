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
    public bool IsNeutral => ToGrade().IsNeutral;
    public bool IsValid => ColorGrade.IsValid(ToGrade());
}

/// <summary>Production metadata reported by the camera/container, not inferred.</summary>
public sealed record CameraMetadata(string Make = "", string Model = "",
    string Created = "", string Reel = "", string Scene = "", string Take = "")
{
    public bool IsValid => new[] { Make, Model, Created, Reel, Scene, Take }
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
    IReadOnlyList<SourceMarker>? Markers = null, IReadOnlyList<SourceSubclip>? Subclips = null)
{
    public const int MaxAnnotations = 1024;
    public IReadOnlyList<SourceMarker> MarkerList => Markers ?? Array.Empty<SourceMarker>();
    public IReadOnlyList<SourceSubclip> SubclipList => Subclips ?? Array.Empty<SourceSubclip>();
    public double RequiredEnd => Math.Max(MarkerList.Select(m => m.Time).DefaultIfEmpty(0).Max(),
        SubclipList.Select(s => s.Out).DefaultIfEmpty(0).Max());

    public static bool SupportsMapping(bool audio, string? layout, SourceAudioMapping mapping) =>
        Enum.IsDefined(mapping) && (mapping == SourceAudioMapping.Original ||
            (audio && string.Equals(layout, "stereo", StringComparison.OrdinalIgnoreCase)));

    public static bool IsValid(SourceMediaSettings? value, double duration, bool video,
        bool audio, string? layout)
    {
        if (value is null || !double.IsFinite(duration) || duration <= 0 ||
            value.Correction is { IsValid: false } ||
            (!video && value.Correction is { IsNeutral: false }) ||
            !SupportsMapping(audio, layout, value.AudioMapping) ||
            value.MarkerList.Count > MaxAnnotations || value.SubclipList.Count > MaxAnnotations)
            return false;
        static bool Named(string? id, string? name) => !string.IsNullOrWhiteSpace(id) &&
            id.Length <= 64 && !string.IsNullOrWhiteSpace(name) && name.Length <= 128;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        return value.MarkerList.All(m => m is not null && Named(m.Id, m.Name) &&
                ids.Add(m.Id) && double.IsFinite(m.Time) && m.Time >= 0 && m.Time <= duration) &&
            value.SubclipList.All(s => s is not null && Named(s.Id, s.Name) &&
                ids.Add(s.Id) && double.IsFinite(s.In) && double.IsFinite(s.Out) &&
                s.In >= 0 && s.Out > s.In && s.Out <= duration);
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

