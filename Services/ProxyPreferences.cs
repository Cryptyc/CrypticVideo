using System.Text.Json;

namespace CrypticVideo.Services;

internal enum ProxyMode { Off, Auto }

/// <summary>
/// Global, user-specific setting. Proxy data is disposable and never appears
/// in a .crypticvideo project; the project retains original media paths.
/// </summary>
internal static class ProxyPreferences
{
    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "proxy-settings.json");

    public static ProxyMode Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return ProxyMode.Auto;
            using var json = JsonDocument.Parse(File.ReadAllText(FilePath));
            if (json.RootElement.TryGetProperty("mode", out var mode) &&
                mode.ValueKind == JsonValueKind.String &&
                Enum.TryParse<ProxyMode>(mode.GetString(), true, out var value) &&
                Enum.IsDefined(value))
                return value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or JsonException) { }
        return ProxyMode.Auto;
    }

    public static void Save(ProxyMode mode)
    {
        var file = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var json = JsonSerializer.Serialize(new { mode = mode.ToString() },
            new JsonSerializerOptions { WriteIndented = true });
        AtomicFile.WriteAllText(file, json);
    }
}
