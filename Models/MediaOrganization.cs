using System.Text.RegularExpressions;

namespace CrypticVideo.Models;

/// <summary>Project-owned folder. Empty ParentId is the library root.
/// Folder IDs remain stable when folders are renamed or reordered.</summary>
public sealed record MediaBin(string Id, string Name, string ParentId = "");

/// <summary>A live, named query over source properties and timeline usage.
/// This saves search criteria, not a stale list of matched media IDs.</summary>
public sealed record MediaSmartCollection(string Id, string Name, string Query);

public static class MediaOrganization
{
    public const int MaxBins = 256;
    public const int MaxSmartCollections = 128;

    public static bool IsValid(IReadOnlyList<MediaBin>? bins,
        IReadOnlyList<MediaSmartCollection>? collections)
    {
        if (bins is null || collections is null ||
            bins.Count > MaxBins || collections.Count > MaxSmartCollections ||
            bins.Any(bin => bin is null ||
                !ValidId(bin.Id) || !ValidName(bin.Name, 100) ||
                bin.ParentId is null || bin.ParentId.Length > 128) ||
            collections.Any(item => item is null ||
                !ValidId(item.Id) || !ValidName(item.Name, 100) ||
                item.Query is null || item.Query.Length > 512))
            return false;
        var byId = bins.ToDictionaryOrNull(bin => bin.Id);
        if (byId is null ||
            collections.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count()
                != collections.Count)
            return false;
        foreach (var folder in bins)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { folder.Id };
            var parent = folder.ParentId;
            while (parent.Length > 0)
            {
                if (!seen.Add(parent) || !byId.TryGetValue(parent, out var owner))
                    return false; // dangling parent or cycle
                parent = owner.ParentId;
            }
        }
        return true;
    }

    public static bool IsValidAsset(string? binId, string? tags, int rating,
        string? notes, string? sha, long length, long ticks,
        IReadOnlySet<string> folderIds)
    {
        if (binId is null || (binId.Length > 0 && !folderIds.Contains(binId)) ||
            tags is null || tags.Length > 1024 || notes is null ||
            notes.Length > 4000 || rating is < 0 or > 5 ||
            sha is null || length < 0 || ticks < 0)
            return false;
        return (sha.Length == 0 && length == 0 && ticks == 0) ||
            (sha.Length == 64 && Regex.IsMatch(sha, "^[a-f0-9]{64}$") &&
             length > 0 && ticks > 0);
    }

    public static bool ValidName(string? name, int max) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= max;
    private static bool ValidId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 128;

    private static Dictionary<string, T>? ToDictionaryOrNull<T>(
        this IEnumerable<T> source, Func<T, string> key)
    {
        var result = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var value in source)
            if (!result.TryAdd(key(value), value)) return null;
        return result;
    }

    public static string NormalizeTags(string text)
    {
        var tags = (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(tag => tag.Trim()).Where(tag => tag.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(32);
        return string.Join(", ", tags).Length is var length && length > 1024
            ? string.Join(", ", tags)[..1024].TrimEnd(' ', ',')
            : string.Join(", ", tags);
    }

    public static IReadOnlySet<string> Descendants(IReadOnlyList<MediaBin> bins,
        string parentId)
    {
        var found = new HashSet<string>(StringComparer.Ordinal) { parentId };
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var bin in bins)
                if (found.Contains(bin.ParentId) && found.Add(bin.Id))
                    changed = true;
        }
        return found;
    }

    public static IReadOnlyList<MediaBin> Flatten(IReadOnlyList<MediaBin> bins)
    {
        var ordered = new List<MediaBin>();
        void Add(string parent, int depth)
        {
            if (depth > MaxBins) return;
            foreach (var bin in bins.Where(b => b.ParentId == parent)
                         .OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase))
            {
                ordered.Add(bin);
                Add(bin.Id, depth + 1);
            }
        }
        Add("", 0);
        return ordered;
    }

    public static int Depth(IReadOnlyList<MediaBin> bins, string id)
    {
        var n = 0;
        while (id.Length > 0 && n < MaxBins)
        {
            id = bins.FirstOrDefault(b => b.Id == id)?.ParentId ?? "";
            n++;
        }
        return n;
    }
}
