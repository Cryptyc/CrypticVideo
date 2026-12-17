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
        var settings = new UsabilityPreferences { Favorites = new[] { "Save", "Save", "" },
            RecentCommands = new[] { "Open", "Save" } }.Normalized();
        Check(settings.Favorites.SequenceEqual(new[] { "Save" }), "deduplicated favourites");
        settings = settings.ToggleFavorite("Open").RecordCommand("Save");
        Check(settings.Favorites.Contains("Open") && settings.RecentCommands.SequenceEqual(new[] { "Save", "Open" }), "command usage order");
        Check(!settings.ToggleFavorite("Open").Favorites.Contains("Open"), "unfavourite");
        activity.Add("failed", DateTimeOffset.Now, isError: true);
        Check(activity.Snapshot()[0].IsError && activity.Revision == 112, "activity severity and revision");
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        Check(CrypticVideo.Inspector.InspectorNumericEntry.TryRead("0.25", 0, 1, culture, out var parsed) && parsed == .25, "numeric commit");
        Check(!CrypticVideo.Inspector.InspectorNumericEntry.TryRead("NaN", 0, 1, culture, out _), "reject nonfinite value");
        Check(!CrypticVideo.Inspector.InspectorNumericEntry.TryRead("1.5", 0, 1, culture, out _), "reject outside range");
        var fit = WorkspaceLayouts.Fit(1200, 1200, 850, 1030, 640);
        Check(fit.Left >= 150 && fit.Right >= 150 && fit.Left + fit.Right <= 686 &&
            fit.Timeline >= 200 && fit.Timeline <= 312, "small display layout fit");
        var normal = WorkspaceLayouts.Fit(310, 360, 390, 1510, 920);
        Check(normal == (310d, 360d, 390d), "normal layout unchanged");
        var projectIdentity = new object();
        var clipIdentity = new object();
        var binding = new CrypticVideo.Inspector.NumericEditTarget(projectIdentity, "sequence", clipIdentity);
        Check(binding.Matches(new(projectIdentity, "sequence", clipIdentity)), "same numeric target");
        Check(!binding.Matches(new(projectIdentity, "sequence", new object())), "same numeric value does not imply same clip");
        Check(!binding.Matches(new(projectIdentity, "other", clipIdentity)), "sequence switch invalidates numeric target");
        Check(!binding.Matches(new(new object(), "sequence", clipIdentity)), "project switch invalidates numeric target");
        var parameter = new CrypticVideo.Inspector.NumericEditTarget(projectIdentity, "sequence", clipIdentity, ("effect", 1));
        Check(!parameter.Matches(new(projectIdentity, "sequence", clipIdentity, ("effect", 2))), "parameter switch invalidates numeric target");
        var lease = new ProjectReplacementStamp(projectIdentity, "test.crypticvideo", 42);
        Check(lease.Matches(projectIdentity, "test.crypticvideo", 42, false, false), "confirmed replacement lease");
        Check(!lease.Matches(projectIdentity, "test.crypticvideo", 43, false, false), "new edit invalidates replacement");
        Check(!lease.Matches(projectIdentity, "other.crypticvideo", 42, false, false), "save as invalidates replacement");
        Check(!lease.Matches(new object(), "test.crypticvideo", 42, false, false), "project swap invalidates replacement");
        Check(!lease.Matches(projectIdentity, "test.crypticvideo", 42, true, false), "pending edit blocks replacement");
        Check(!lease.Matches(projectIdentity, "test.crypticvideo", 42, false, true), "closing blocks replacement");
        Console.WriteLine("PASS professional usability contracts");
    }
}
