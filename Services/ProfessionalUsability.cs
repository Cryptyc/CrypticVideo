using System.Text.Json;

namespace CrypticVideo.Services;

internal static class ProfessionalUsability
{
    internal const int RecentLimit = 15;
    internal static bool IsGlobalCommand(string command) =>
        command is "Save" or "SaveAs" or "Open" or "New" or "Export" or "CommandPalette";

    internal static bool Matches(string? query, params string[] fields) =>
        (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .All(word => fields.Any(field => field.Contains(word, StringComparison.OrdinalIgnoreCase)));

    internal static List<string> NormalizeRecent(IEnumerable<string?> paths)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) continue;
            string full;
            try { full = Path.GetFullPath(path); }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { continue; }
            if (!full.EndsWith(".crypticvideo", StringComparison.OrdinalIgnoreCase) || !seen.Add(full)) continue;
            result.Add(full);
            if (result.Count == RecentLimit) break;
        }
        return result;
    }

    private static string RecentPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "recent-projects.json");

    internal static List<string> LoadRecent()
    {
        try
        {
            return File.Exists(RecentPath)
                ? NormalizeRecent(JsonSerializer.Deserialize<List<string?>>(File.ReadAllText(RecentPath)) ?? new())
                : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            DiagnosticsLog.Write("Could not load recent projects", ex);
            return new();
        }
    }

    internal static void SaveRecent(IEnumerable<string> paths) =>
        AtomicFile.WriteAllText(RecentPath, JsonSerializer.Serialize(NormalizeRecent(paths)));
}

internal sealed class EditorActivityHistory
{
    internal sealed record Entry(DateTimeOffset Time, string Message);
    private const int Capacity = 100;
    private readonly List<Entry> _entries = new();
    internal void Add(string message, DateTimeOffset time)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        if (_entries.Count > 0 && _entries[^1].Message == message)
            _entries[^1] = new(time, message);
        else
        {
            _entries.Add(new(time, message));
            if (_entries.Count > Capacity) _entries.RemoveAt(0);
        }
    }
    internal Entry[] Snapshot() => _entries.AsEnumerable().Reverse().ToArray();
}
