using System.Text.Json;

namespace CrypticVideo.Services;

/// <summary>Global, named view presets; they are deliberately separate from
/// project save files and never alter timeline clips or render settings.</summary>
internal sealed record WorkspaceLayoutPreset(
    string Name, double LeftWidth, double RightWidth, double TimelineHeight,
    double TrackHeight, bool Swapped, string Workspace)
{
    // Init property defaults preserve older user-saved layout JSON that
    // predates floating timelines (System.Text.Json versions differ in how
    // missing optional positional constructor arguments are handled).
    public bool TimelineFloating { get; init; }
    public double TimelineWindowWidth { get; init; } = 1400;
    public double TimelineWindowHeight { get; init; } = 535;
}

internal static class WorkspaceLayouts
{
    private static string PathName => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "workspace-layouts.json");

    internal static List<WorkspaceLayoutPreset> Load()
    {
        try
        {
            if (!File.Exists(PathName)) return new();
            var loaded = JsonSerializer.Deserialize<List<WorkspaceLayoutPreset>>(
                File.ReadAllText(PathName)) ?? new();
            return loaded.Where(p => Valid(p)).Take(20).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                    or JsonException) { return new(); }
    }

    internal static bool Valid(WorkspaceLayoutPreset? value) =>
        value is not null && !string.IsNullOrWhiteSpace(value.Name) &&
        value.Name.Length <= 48 &&
        value.LeftWidth is >= 150 and <= 1200 &&
        value.RightWidth is >= 150 and <= 1200 &&
        value.TimelineHeight is >= 200 and <= 850 &&
        value.TrackHeight is >= 60 and <= 120 &&
        value.Workspace is "Editing" or "Effects" or "Color" or "Audio" &&
        double.IsFinite(value.TimelineWindowWidth) &&
        value.TimelineWindowWidth is >= 720 and <= 8192 &&
        double.IsFinite(value.TimelineWindowHeight) &&
        value.TimelineWindowHeight is >= 300 and <= 8192;

    internal static void Save(List<WorkspaceLayoutPreset> presets)
    {
        if (presets.Count > 20 || presets.Any(p => !Valid(p)))
            throw new ArgumentException("Invalid workspace preset.");
        Directory.CreateDirectory(Path.GetDirectoryName(PathName)!);
        var temp = PathName + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(presets,
            new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, PathName, true);
    }
}
