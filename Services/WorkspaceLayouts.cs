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

    // Reserve real space for the viewer, timeline, splitters and fixed chrome.
    // Work in client DIPs rather than screen pixels.
    internal static (double Left, double Right, double Timeline) Fit(
        double left, double right, double timeline, double width, double height)
    {
        static double Safe(double value, double fallback) => double.IsFinite(value) && value > 0 ? value : fallback;
        width = Safe(width, 1030);
        height = Safe(height, 640);
        left = Math.Clamp(Safe(left, 310), 150, 1200);
        right = Math.Clamp(Safe(right, 360), 150, 1200);
        var sides = Math.Max(0, width - 24 - 320);
        // At normal supported window widths both sides retain 150 DIPs.
        // At smaller OS-constrained sizes, shrink both proportionally.
        if (left + right > sides)
        {
            if (sides >= 300)
            {
                var scale = (sides - 300) / Math.Max(1, left + right - 300);
                left = 150 + (left - 150) * scale;
                right = 150 + (right - 150) * scale;
            }
            else { left = sides / 2; right = sides / 2; }
        }
        timeline = Math.Min(Math.Clamp(Safe(timeline, 390), 200, 850), Math.Max(0, height - 128 - 200));
        return (left, right, timeline);
    }

    internal static void Save(List<WorkspaceLayoutPreset> presets)
    {
        if (presets.Count > 20 || presets.Any(p => !Valid(p)))
            throw new ArgumentException("Invalid workspace preset.");
        AtomicFile.WriteAllText(PathName, JsonSerializer.Serialize(presets,
            new JsonSerializerOptions { WriteIndented = true }));
    }
}
