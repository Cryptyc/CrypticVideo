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
    internal sealed record Entry(DateTimeOffset Time, string Message, bool IsError = false);
    private const int Capacity = 100;
    private readonly List<Entry> _entries = new();
    internal long Revision { get; private set; }
    internal void Add(string message, DateTimeOffset time, bool isError = false)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        Revision++;
        if (_entries.Count > 0 && _entries[^1].Message == message && _entries[^1].IsError == isError)
            _entries[^1] = new(time, message, isError);
        else
        {
            _entries.Add(new(time, message, isError));
            if (_entries.Count > Capacity) _entries.RemoveAt(0);
        }
    }
    internal Entry[] Snapshot() => _entries.AsEnumerable().Reverse().ToArray();
}

internal sealed record UsabilityPreferences
{
    public bool RestoreWorkspace { get; init; } = true;
    public WorkspaceLayoutPreset? LastWorkspace { get; init; }
    public string[] Favorites { get; init; } = Array.Empty<string>();
    public string[] RecentCommands { get; init; } = Array.Empty<string>();

    internal static string[] NormalizeCommands(IEnumerable<string?>? ids, int limit) =>
        (ids ?? Array.Empty<string>()).Where(id => !string.IsNullOrWhiteSpace(id) && id.Length <= 80)
            .Select(id => id!).Distinct(StringComparer.Ordinal).Take(limit).ToArray();

    internal UsabilityPreferences Normalized() => this with
    {
        LastWorkspace = WorkspaceLayouts.Valid(LastWorkspace) ? LastWorkspace : null,
        Favorites = NormalizeCommands(Favorites, 30),
        RecentCommands = NormalizeCommands(RecentCommands, 12)
    };

    internal UsabilityPreferences RecordCommand(string id) => this with
    {
        RecentCommands = NormalizeCommands(new[] { id }.Concat(RecentCommands), 12)
    };

    internal UsabilityPreferences ToggleFavorite(string id) => this with
    {
        Favorites = Favorites.Contains(id, StringComparer.Ordinal)
            ? Favorites.Where(value => value != id).ToArray()
            : NormalizeCommands(new[] { id }.Concat(Favorites), 30)
    };

    private static string PathName => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "professional-usability.json");

    internal static UsabilityPreferences Load()
    {
        try
        {
            return File.Exists(PathName)
                ? (JsonSerializer.Deserialize<UsabilityPreferences>(File.ReadAllText(PathName)) ?? new()).Normalized()
                : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            DiagnosticsLog.Write("Could not load usability preferences", ex);
            return new();
        }
    }

    internal void Save() => AtomicFile.WriteAllText(PathName, JsonSerializer.Serialize(Normalized()));
}

internal sealed record ProjectReplacementStamp(object Project, string? Path, long Revision)
{
    internal bool Matches(object project, string? path, long revision, bool pendingEdit, bool closing) =>
        !closing && !pendingEdit && ReferenceEquals(Project, project) &&
        string.Equals(Path, path, StringComparison.OrdinalIgnoreCase) && Revision == revision;
}
