using System.Text.Json;

namespace CrypticVideo.Services;

/// <summary>How many still images the timeline requests while drawing video clips.</summary>
internal enum TimelineThumbnailMode
{
    FirstFrame,
    Filmstrip,
    None
}

/// <summary>
/// The global export default. HardwarePreferred uses the existing automatic
/// GPU-first mode with safe software fallback; SoftwareOnly never tries GPUs.
/// Individual exports may still override the mode in the export dialog.
/// </summary>
internal enum ExportEncodingPreference
{
    HardwarePreferred,
    SoftwareOnly
}

internal sealed record EditorSettings(
    TimelineThumbnailMode Thumbnails = TimelineThumbnailMode.FirstFrame,
    ExportEncodingPreference ExportEncoding = ExportEncodingPreference.HardwarePreferred,
    bool BackgroundRenderEnabled = true,
    int RenderCacheMegabytes = 2048);

/// <summary>
/// User-wide settings (not properties of the open video project). Invalid
/// preferences never prevent CrypticVideo from starting; previous installs
/// without this file automatically use the performance-friendly defaults.
/// </summary>
internal static class EditorPreferences
{
    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "editor-settings.json");

    public static EditorSettings Load()
    {
        var defaults = new EditorSettings();
        try
        {
            if (!File.Exists(FilePath)) return defaults;
            using var document = JsonDocument.Parse(File.ReadAllText(FilePath));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return defaults;
            var thumbnails = defaults.Thumbnails;
            var export = defaults.ExportEncoding;
            if (root.TryGetProperty("timelineThumbnails", out var thumb) &&
                thumb.ValueKind == JsonValueKind.String &&
                Enum.TryParse<TimelineThumbnailMode>(thumb.GetString(), true, out var parsedThumb) &&
                Enum.IsDefined(parsedThumb))
                thumbnails = parsedThumb;
            if (root.TryGetProperty("exportEncoding", out var encoding) &&
                encoding.ValueKind == JsonValueKind.String &&
                Enum.TryParse<ExportEncodingPreference>(encoding.GetString(), true, out var parsedEncoding) &&
                Enum.IsDefined(parsedEncoding))
                export = parsedEncoding;
            var enabled = defaults.BackgroundRenderEnabled;
            var megabytes = defaults.RenderCacheMegabytes;
            if (root.TryGetProperty("backgroundRenderEnabled", out var cacheEnabled) &&
                cacheEnabled.ValueKind is JsonValueKind.True or JsonValueKind.False)
                enabled = cacheEnabled.GetBoolean();
            if (root.TryGetProperty("renderCacheMegabytes", out var size) &&
                size.ValueKind == JsonValueKind.Number &&
                size.TryGetInt32(out var mb) && mb is 512 or 2048 or 8192)
                megabytes = mb;
            return new EditorSettings(thumbnails, export, enabled, megabytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return defaults;
        }
    }

    public static void Save(EditorSettings settings)
    {
        var path = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            timelineThumbnails = settings.Thumbnails.ToString(),
            exportEncoding = settings.ExportEncoding.ToString(),
            backgroundRenderEnabled = settings.BackgroundRenderEnabled,
            renderCacheMegabytes = settings.RenderCacheMegabytes
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
