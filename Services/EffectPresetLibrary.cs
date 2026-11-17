using System.Text.Json;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Portable presets contain *whitelisted* existing visual effects,
/// style, base grade and supported masks, never executable FFmpeg commands.
/// These settings can be applied to ordinary footage and adjustment layers.
/// A saved preset does not change existing instances until explicitly applied.
/// </summary>
internal sealed record VideoEffectPreset(
    string Id, string Name, string Category, ClipEffectPreset Style,
    ColorGrade Grade, IReadOnlyList<StackEffect> Stack,
    IReadOnlyList<ClipMask> Masks,
    double Opacity = 1, double AdjustmentStrength = 1);

internal static class EffectPresetLibrary
{
    internal const int MaxPresets = 100;
    private const long MaxBytes = 1_000_000;
    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "effect-presets.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static VideoEffectPreset BuiltIn(
        string id, string name, string category, ColorLook look,
        IEnumerable<StackEffect>? stack = null) =>
        new(id, name, category, ClipEffectPreset.None, ColorGrade.FromLook(look),
            (stack ?? Array.Empty<StackEffect>()).ToArray(),
            Array.Empty<ClipMask>());

    public static List<VideoEffectPreset> Defaults() => new()
    {
        BuiltIn("starter-natural", "Clean Natural", "Essentials", ColorLook.Neutral),
        BuiltIn("starter-film", "Cinematic Contrast", "Film", ColorLook.Cinematic,
            new[] { StackEffectRules.Create(StackEffectKind.Contrast) }),
        BuiltIn("starter-warm", "Warm Skin Tones", "Portrait", ColorLook.Warm),
        BuiltIn("starter-cool", "Cool Documentary", "Documentary", ColorLook.Cool),
        BuiltIn("starter-vintage", "Soft Vintage", "Film", ColorLook.Vintage),
        BuiltIn("starter-pop", "Vivid Punch", "Creative", ColorLook.Punchy)
    };

    public static bool Valid(VideoEffectPreset? preset)
    {
        if (preset is null || preset.Id is not { Length: >= 1 and <= 64 } ||
            preset.Name is not { Length: >= 1 and <= 90 } ||
            string.IsNullOrWhiteSpace(preset.Name) ||
            preset.Category is not { Length: >= 1 and <= 48 } ||
            string.IsNullOrWhiteSpace(preset.Category) ||
            !Enum.IsDefined(preset.Style) ||
            !ColorGrade.IsValid(preset.Grade) ||
            !double.IsFinite(preset.Opacity) || preset.Opacity is < 0 or > 1 ||
            !double.IsFinite(preset.AdjustmentStrength) ||
            preset.AdjustmentStrength is < 0 or > 1 ||
            preset.Stack is not { Count: <= StackEffectRules.MaxPerClip } ||
            preset.Stack.Any(effect => !StackEffectRules.IsValid(effect, isAudio: false)) ||
            preset.Stack.Select(effect => effect.Id).Distinct(StringComparer.Ordinal)
                .Count() != preset.Stack.Count ||
            preset.Masks is not { Count: <= ClipMask.MaxPerClip } ||
            preset.Masks.Any(mask => !ClipMask.IsValid(mask, 24 * 3600)) ||
            preset.Masks.Select(mask => mask.Id).Distinct(StringComparer.Ordinal)
                .Count() != preset.Masks.Count)
            return false;
        return true;
    }

    private static void ValidateLibrary(IReadOnlyList<VideoEffectPreset> library)
    {
        if (library.Count > MaxPresets || library.Any(p => !Valid(p)) ||
            library.Select(p => p.Id).Distinct(StringComparer.Ordinal)
                .Count() != library.Count)
            throw new InvalidDataException(
                "Invalid effect preset collection (duplicate IDs or unsafe settings).");
    }

    public static List<VideoEffectPreset> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return Defaults();
            if (new FileInfo(FilePath).Length > MaxBytes)
                return Defaults();
            var list = JsonSerializer.Deserialize<List<VideoEffectPreset>>(
                File.ReadAllText(FilePath), Json) ?? new();
            ValidateLibrary(list);
            return list;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                    or JsonException or InvalidDataException)
        {
            return Defaults();
        }
    }

    public static void Save(IReadOnlyList<VideoEffectPreset> library)
    {
        ValidateLibrary(library);
        var json = JsonSerializer.Serialize(library, Json);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxBytes)
            throw new InvalidDataException("Preset library exceeds 1 MiB.");
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, json);
            File.Move(temp, FilePath, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public static VideoEffectPreset Capture(TimelineClip clip,
        string name, string category)
    {
        if (clip.IsAudio || clip.Title is not null ||
            string.IsNullOrWhiteSpace(name) || name.Length > 90 ||
            string.IsNullOrWhiteSpace(category) || category.Length > 48)
            throw new InvalidOperationException(
                "Select a video or adjustment clip, and enter a preset name/category.");
        var preset = new VideoEffectPreset(Guid.NewGuid().ToString("N"),
            name.Trim(), category.Trim(), clip.EffectPreset, clip.Grade,
            clip.EffectStack.Select(e => e with
                { Id = Guid.NewGuid().ToString("N") }).ToArray(),
            clip.Masks.Select(mask => mask.DeepCopy() with
                { Id = Guid.NewGuid().ToString("N") }).ToArray(),
            clip.Opacity, clip.IsAdjustmentLayer ? clip.AdjustmentStrength : 1);
        if (!Valid(preset)) throw new InvalidOperationException(
            "Clip effects contain settings that cannot be saved as a reusable preset.");
        return preset;
    }

    public static void Apply(TimelineClip clip, VideoEffectPreset preset)
    {
        if (!Valid(preset) || clip.IsAudio || clip.Title is not null)
            throw new InvalidOperationException(
                "Select an ordinary video or adjustment layer.");
        if (preset.Masks.Any(m => !ClipMask.IsValid(m, clip.Duration)))
            throw new InvalidOperationException(
                "Preset mask tracking extends beyond this clip. " +
                "Select a longer clip or save the preset without those masks.");
        // Replace the entire visual stack and base look atomically; all
        // effect/mask instance identities are new, avoiding ID aliasing.
        var effects = preset.Stack.Select(e =>
            StackEffectAutomation.FitToDuration(e,
                clip.Duration) with { Id = Guid.NewGuid().ToString("N") }).ToArray();
        var masks = preset.Masks.Select(m => m.DeepCopy() with
            { Id = Guid.NewGuid().ToString("N") }).ToArray();
        if (effects.Any(e => !StackEffectRules.IsValid(e, isAudio: false)))
            throw new InvalidOperationException(
                "Effect automation cannot be fitted to this clip duration.");
        clip.EffectStack.Clear();
        clip.EffectStack.AddRange(effects);
        clip.Masks.Clear();
        clip.Masks.AddRange(masks);
        clip.Grade = preset.Grade;
        clip.EffectPreset = preset.Style;
        clip.Opacity = preset.Opacity;
        if (clip.IsAdjustmentLayer)
            clip.AdjustmentStrength = preset.AdjustmentStrength;
    }

    public static VideoEffectPreset Import(string path)
    {
        if (new FileInfo(path).Length > MaxBytes)
            throw new InvalidDataException("Effect preset exceeds 1 MiB.");
        var preset = JsonSerializer.Deserialize<VideoEffectPreset>(
            File.ReadAllText(path), Json);
        if (!Valid(preset))
            throw new InvalidDataException("Preset is invalid or contains unsupported effects.");
        // Imported IDs never collide with existing library entries.
        return preset! with
        {
            Id = Guid.NewGuid().ToString("N"),
            Stack = preset.Stack.Select(e => e with
                { Id = Guid.NewGuid().ToString("N") }).ToArray(),
            Masks = preset.Masks.Select(m => m.DeepCopy() with
                { Id = Guid.NewGuid().ToString("N") }).ToArray()
        };
    }

    public static void Export(VideoEffectPreset preset, string path)
    {
        if (!Valid(preset))
            throw new InvalidDataException("Cannot export invalid effect preset.");
        File.WriteAllText(path, JsonSerializer.Serialize(preset, Json));
    }
}
