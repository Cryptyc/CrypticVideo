using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal enum IntegritySeverity { Info, Warning, Error }
internal sealed record IntegrityIssue(
    IntegritySeverity Severity, string Location, string Detail);

/// <summary>
/// Non-destructive audit against all sequences and referenced assets,
/// including inactive sequences and external LUTs. Unlike JSON validation,
/// the audit reports recoverable offline media as warnings.
/// </summary>
internal static class ProjectIntegrityService
{
    internal static IReadOnlyList<IntegrityIssue> Check(EditorProject project)
    {
        var report = new List<IntegrityIssue>();
        void Issue(IntegritySeverity severity, string location, string detail)
        {
            if (report.Count < 1000)
                report.Add(new IntegrityIssue(severity, location, detail));
        }
        var mediaIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var asset in project.Media)
        {
            if (!mediaIds.Add(asset.Id))
                Issue(IntegritySeverity.Error, asset.Name, "Duplicate media identifier.");
            if (asset.IsMissing)
                Issue(IntegritySeverity.Warning, asset.Name,
                    "Source is offline: " + asset.FilePath);
            else
            {
                try
                {
                    var file = new FileInfo(asset.FilePath);
                    if (file.Length == 0)
                        Issue(IntegritySeverity.Warning, asset.Name,
                            "Source file is zero bytes.");
                    else if (asset.FingerprintSize > 0 &&
                             file.Length != asset.FingerprintSize)
                        Issue(IntegritySeverity.Warning, asset.Name,
                            "Source file size changed since last fingerprint.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Issue(IntegritySeverity.Warning, asset.Name,
                        "Cannot inspect source file: " + ex.Message);
                }
            }
        }

        var sequenceIds = project.Sequences.Select(s => s.Id)
            .ToHashSet(StringComparer.Ordinal);
        if (!sequenceIds.Contains(project.ActiveSequenceId))
            Issue(IntegritySeverity.Error, "Project", "Active sequence is missing.");

        foreach (var seq in project.Sequences)
        {
            var clipIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var clip in seq.Clips)
            {
                var name = seq.Name + " / " + clip.Name;
                if (!clipIds.Add(clip.Id))
                    Issue(IntegritySeverity.Error, name,
                        "Duplicate clip identifier in the sequence.");
                if (clip.TrackIndex < 0 || clip.TrackIndex >= seq.Tracks.Count)
                    Issue(IntegritySeverity.Error, name, "Invalid timeline track.");
                if (!string.IsNullOrEmpty(clip.MediaId) &&
                    !mediaIds.Contains(clip.MediaId))
                    Issue(IntegritySeverity.Error, name,
                        "Referenced media identifier is missing from the library.");
                if (!string.IsNullOrEmpty(clip.SourceSequenceId) &&
                    !sequenceIds.Contains(clip.SourceSequenceId))
                    Issue(IntegritySeverity.Error, name,
                        "Referenced nested sequence does not exist.");
                if (!string.IsNullOrEmpty(clip.SourceSequenceId) &&
                    !project.CanNest(clip.SourceSequenceId, seq.Id))
                    Issue(IntegritySeverity.Error, name,
                        "Nested sequence relationship creates a cycle.");
                if (!double.IsFinite(clip.Start) || !double.IsFinite(clip.Duration) ||
                    clip.Start < 0 || clip.Duration <= 0)
                    Issue(IntegritySeverity.Error, name, "Invalid clip timing.");

                void CheckLut(string? path, string kind)
                {
                    if (string.IsNullOrWhiteSpace(path)) return;
                    if (!File.Exists(path))
                        Issue(IntegritySeverity.Warning, name,
                            kind + " LUT is offline: " + path);
                }
                CheckLut(clip.Grade.CubeLutPath, "Clip colour");
                foreach (var effect in clip.EffectStack)
                    CheckLut(effect.Grade?.CubeLutPath, "Effect");
            }
            foreach (var group in seq.MulticamGroups)
                foreach (var angle in group.Angles)
                    if (!mediaIds.Contains(angle.MediaId))
                        Issue(IntegritySeverity.Error, seq.Name,
                            "Multicam angle references missing media.");
        }
        if (report.Count == 0)
            Issue(IntegritySeverity.Info, "Project",
                "No missing references or recoverable integrity problems found.");
        return report;
    }

    internal static string Summarize(IReadOnlyList<IntegrityIssue> issues)
    {
        var errors = issues.Count(x => x.Severity == IntegritySeverity.Error);
        var warnings = issues.Count(x => x.Severity == IntegritySeverity.Warning);
        return $"{errors} error(s), {warnings} warning(s)";
    }
}
