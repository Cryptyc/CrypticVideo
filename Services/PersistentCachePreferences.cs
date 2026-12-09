using System.Text.Json;

namespace CrypticVideo.Services;

internal sealed record PersistentCacheSettings(string Location = "", int CapacityMiB = 1024)
{
    internal const int MinimumMiB = 64, MaximumMiB = 65536;
    internal static string DefaultRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CrypticVideo");
    internal string Root => string.IsNullOrWhiteSpace(Location) ? DefaultRoot :
        Path.Combine(Path.GetFullPath(Location), "CrypticVideoDerived");
    internal string TimelineDirectory => Path.Combine(Root, "DerivedCache", "v1");
    internal string AnalysisDirectory => Path.Combine(Root, "MediaSearch", "v3");
    internal long Bytes => CapacityMiB * 1024L * 1024;
    internal void Validate()
    {
        if (CapacityMiB is < MinimumMiB or > MaximumMiB ||
            (!string.IsNullOrWhiteSpace(Location) && !Path.IsPathFullyQualified(Location)))
            throw new ArgumentException("Use an absolute cache folder and a capacity of 64–65536 MiB.");
        _ = Path.GetFullPath(Root);
    }
}

internal static class PersistentCachePreferences
{
    private static string FilePath => Path.Combine(PersistentCacheSettings.DefaultRoot, "derived-cache-settings.json");
    internal static PersistentCacheSettings Active { get; } = Load(FilePath);
    internal static PersistentCacheSettings Load(string path)
    {
        try
        {
            var settings = JsonSerializer.Deserialize<PersistentCacheSettings>(File.ReadAllText(path));
            if (settings is not null && settings.Location is not null)
            {
                settings.Validate();
                return settings;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException or JsonException) { }
        return new();
    }
    internal static void Save(PersistentCacheSettings settings) => Save(FilePath, settings);
    internal static void Save(string path, PersistentCacheSettings settings)
    {
        settings.Validate();
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(settings));
    }
}
