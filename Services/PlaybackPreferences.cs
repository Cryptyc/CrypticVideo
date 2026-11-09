using System.Text.Json;

namespace CrypticVideo.Services;

/// <summary>
/// Auto uses Windows Direct3D 11 video decoding when the source and GPU support
/// it; Software bypasses hardware decoding. The FFmpeg filter/output remains
/// CPU-readable BGRA for Avalonia's current preview control. In Auto mode,
/// multi-layer sequences first attempt CUDA GPU compositing on supported GPUs.
/// </summary>
internal enum PreviewDecodeMode
{
    Auto,
    Software
}

internal enum VideoDecodeBackend
{
    Software,
    Direct3D11,
    CudaCompositing
}

internal static class PlaybackPreferences
{
    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "playback-settings.json");

    public static PreviewDecodeMode Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return PreviewDecodeMode.Auto;
            using var json = JsonDocument.Parse(File.ReadAllText(FilePath));
            if (json.RootElement.TryGetProperty("decodeMode", out var mode) &&
                mode.ValueKind == JsonValueKind.String &&
                Enum.TryParse<PreviewDecodeMode>(mode.GetString(), ignoreCase: true, out var result) &&
                Enum.IsDefined(result))
                return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A malformed or inaccessible preferences file must not prevent startup.
        }
        return PreviewDecodeMode.Auto;
    }

    public static void Save(PreviewDecodeMode mode)
    {
        var path = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = JsonSerializer.Serialize(new { decodeMode = mode.ToString() },
            new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json);
    }
}
