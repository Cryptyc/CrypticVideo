using CrypticVideo.Services;

namespace CrypticVideo.Tests;

internal static class ProfessionalUsabilityChecks
{
    internal static void Contracts()
    {
        static void Check(bool condition, string description)
        { if (!condition) throw new InvalidOperationException("Professional usability: " + description); }
        Check(ProfessionalUsability.Matches("zoom fit", "Zoom timeline to fit", "Ctrl+Shift+F"), "multi-token search");
        Check(!ProfessionalUsability.Matches("zoom export", "Zoom timeline to fit"), "all search tokens required");
        Check(ProfessionalUsability.IsGlobalCommand("Save") && !ProfessionalUsability.IsGlobalCommand("Delete"), "shortcut context");
        var root = Path.GetTempPath();
        var path = Path.Combine(root, "Project.crypticvideo");
        var recent = ProfessionalUsability.NormalizeRecent(new[] { path, path.ToUpperInvariant(), "relative.crypticvideo", Path.Combine(root, "other.txt") });
        Check(recent.Count == 1 && recent[0] == path, "recent project normalization");
        Check(ProfessionalUsability.NormalizeRecent(Enumerable.Range(0, 30).Select(i => Path.Combine(root, i + ".crypticvideo"))).Count == 15, "recent limit");
        var activity = new EditorActivityHistory();
        for (var i = 0; i < 110; i++) activity.Add(i.ToString(), DateTimeOffset.Now);
        activity.Add("109", DateTimeOffset.Now);
        var entries = activity.Snapshot();
        Check(entries.Length == 100 && entries[0].Message == "109" && entries[^1].Message == "10", "bounded deduplicated activity");
        Console.WriteLine("PASS professional usability contracts");
    }
}
