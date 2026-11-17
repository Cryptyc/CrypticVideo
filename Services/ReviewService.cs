using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Versions refer to immutable edit-state fingerprints, not copied
/// video media. Signoffs attach to a frozen version; editing the sequence
/// makes them historical rather than falsely keeping it approved.</summary>
internal static class ReviewService
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = true
    };

    internal sealed record Difference(int Added, int Removed, int Modified,
        int Moved, IReadOnlyList<string> Details)
    {
        public string Summary =>
            $"{Added} added, {Removed} removed, {Modified} modified " +
            $"({Moved} moved/retrimmed).";
    }

    internal sealed record MergeReport(int NewComments, int AddedReplies,
        int UpdatedStates, int NewSignoffs, int Conflicts)
    {
        public override string ToString() =>
            $"Imported {NewComments} comments, {AddedReplies} replies, " +
            $"{UpdatedStates} status changes and {NewSignoffs} decisions. " +
            $"{Conflicts} conflicts retained locally.";
    }

    internal sealed record ReviewExchange(int SchemaVersion,
        string SequenceId, string VersionId,
        List<ReviewComment> Comments, List<ReviewSignoff> Signoffs);

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static ReviewVersion Snapshot(EditorProject project,
        string title, string author)
    {
        var sequence = project.ActiveSequence;
        if (sequence.Clips.Count > 3000)
            throw new InvalidOperationException(
                "Review snapshots support up to 3,000 timeline clips.");
        if (sequence.ReviewVersions.Count >= ReviewRules.MaxVersions)
            throw new InvalidOperationException(
                "This sequence reached its 50-version review snapshot limit.");
        if (string.IsNullOrWhiteSpace(title) || title.Length > 128 ||
            string.IsNullOrWhiteSpace(author) || author.Length > 100)
            throw new ArgumentException("Enter a version name and reviewer name.");

        var clips = sequence.Clips.Select(c => new ReviewClipStamp(
            c.Id, c.Name, c.TrackIndex, c.Start, c.Duration,
            Hash(JsonSerializer.Serialize(TimelineClipState.Capture(c)))))
            .ToArray();
        var fingerprint = Fingerprint(project, clips);
        return new ReviewVersion(Guid.NewGuid().ToString("N"),
            title.Trim(), author.Trim(), DateTimeOffset.UtcNow,
            fingerprint, clips);
    }

    private static string Fingerprint(EditorProject project,
        IReadOnlyList<ReviewClipStamp> clips)
    {
        var sequence = project.ActiveSequence;
        // Keep draw order, track state, mixer, visible markers and colour
        // configuration in the identity. UI playhead/zoom and review notes
        // deliberately do not invalidate an edit version.
        var state = new
        {
            SequenceId = sequence.Id,
            Clips = clips,
            Tracks = sequence.Tracks,
            AudioTracks = sequence.AudioTracks,
            MasterAudio = sequence.MasterAudio,
            Markers = sequence.Markers,
            MulticamGroups = sequence.MulticamGroups,
            Colour = project.ColourSettings
        };
        return Hash(JsonSerializer.Serialize(state));
    }

    public static string CurrentFingerprint(EditorProject project)
    {
        var clips = project.ActiveSequence.Clips.Select(c =>
            new ReviewClipStamp(c.Id, c.Name, c.TrackIndex,
                c.Start, c.Duration,
                Hash(JsonSerializer.Serialize(TimelineClipState.Capture(c)))))
            .ToArray();
        return Fingerprint(project, clips);
    }

    public static Difference Compare(ReviewVersion old,
        ReviewVersion current)
    {
        var left = old.Clips.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var right = current.Clips.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var details = new List<string>();
        var added = 0;
        var removed = 0;
        var modified = 0;
        var moved = 0;
        foreach (var c in right.Values)
        {
            if (!left.TryGetValue(c.Id, out var previous))
            {
                added++;
                if (details.Count < 100) details.Add("+ " + c.Name);
            }
            else if (previous.Digest != c.Digest)
            {
                modified++;
                var positional = previous.TrackIndex != c.TrackIndex ||
                    Math.Abs(previous.Start - c.Start) > 0.0001 ||
                    Math.Abs(previous.Duration - c.Duration) > 0.0001;
                if (positional) moved++;
                if (details.Count < 100)
                    details.Add("~ " + c.Name + (positional ?
                        " (placement/trim changed)" : " (properties changed)"));
            }
        }
        foreach (var c in left.Values)
            if (!right.ContainsKey(c.Id))
            {
                removed++;
                if (details.Count < 100) details.Add("- " + c.Name);
            }
        if (old.Fingerprint != current.Fingerprint &&
            added == 0 && removed == 0 && modified == 0)
            details.Add("Track, marker, mixer or colour settings changed.");
        return new Difference(added, removed, modified, moved, details);
    }

    public static ReviewVersion CurrentForComparison(EditorProject project)
    {
        var clips = project.ActiveSequence.Clips.Select(c =>
            new ReviewClipStamp(c.Id, c.Name, c.TrackIndex,
                c.Start, c.Duration,
                Hash(JsonSerializer.Serialize(TimelineClipState.Capture(c)))))
            .ToArray();
        return new ReviewVersion("current", "Current timeline", "Editor",
            DateTimeOffset.UtcNow, Fingerprint(project, clips), clips);
    }

    public static bool ApprovedForCurrent(EditorProject project, ReviewVersion version)
    {
        if (version.Fingerprint != CurrentFingerprint(project) ||
            project.ActiveSequence.ReviewComments.Any(c =>
                c.Priority == ReviewPriority.Blocking &&
                c.Status == ReviewStatus.Open))
            return false;
        var mostRecent = project.ActiveSequence.ReviewSignoffs
            .Where(s => s.VersionId == version.Id)
            .GroupBy(s => s.Reviewer, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(s => s.CreatedUtc).First())
            .ToArray();
        return mostRecent.Length > 0 &&
            mostRecent.All(s => s.Decision == ReviewDecision.Approved &&
                s.PictureChecked && s.AudioChecked &&
                s.CaptionsChecked && s.FeedbackChecked);
    }

    public static ReviewExchange CaptureExchange(EditorSequence sequence,
        string versionId) => new(1, sequence.Id, versionId,
        sequence.ReviewComments.ToList(),
        sequence.ReviewSignoffs.Where(s => s.VersionId == versionId).ToList());

    public static string Serialize(ReviewExchange exchange) =>
        JsonSerializer.Serialize(exchange, Json);

    public static ReviewExchange Parse(string json)
    {
        if (json.Length > 2 * 1024 * 1024)
            throw new InvalidDataException("Review feedback must be under 2 MiB.");
        var payload = JsonSerializer.Deserialize<ReviewExchange>(json, Json)
            ?? throw new InvalidDataException("Review feedback is empty.");
        if (payload.SchemaVersion != 1 ||
            string.IsNullOrWhiteSpace(payload.SequenceId) ||
            payload.Comments is null || payload.Signoffs is null ||
            !ReviewRules.ValidCollection(payload.Comments,
                Array.Empty<ReviewVersion>(), Array.Empty<ReviewSignoff>()) ||
            payload.Signoffs.Count > ReviewRules.MaxSignoffs ||
            payload.Signoffs.Any(s => !ReviewRules.ValidSignoff(s)))
            throw new InvalidDataException(
                "Invalid feedback schema, comment text or time ranges.");
        return payload;
    }

    /// <summary>Merge by immutable IDs. Incoming new replies and newer
    /// status changes are applied; original comment text/author/position
    /// and divergent signoff IDs are never silently overwritten.</summary>
    public static MergeReport Merge(EditorSequence sequence, ReviewExchange incoming)
    {
        if (incoming.SequenceId != sequence.Id ||
            !sequence.ReviewVersions.Any(v => v.Id == incoming.VersionId))
            throw new InvalidDataException(
                "Feedback belongs to a different sequence or unknown review version.");
        var comments = sequence.ReviewComments.ToList();
        var signoffs = sequence.ReviewSignoffs.ToList();
        var created = 0;
        var replies = 0;
        var changed = 0;
        var decisions = 0;
        var conflicts = 0;

        foreach (var external in incoming.Comments)
        {
            var index = comments.FindIndex(c => c.Id == external.Id);
            if (index < 0)
            {
                comments.Add(external);
                created++;
                continue;
            }
            var local = comments[index];
            if (local.Start != external.Start || local.End != external.End ||
                local.ClipId != external.ClipId || local.Author != external.Author ||
                local.Text != external.Text ||
                local.Priority != external.Priority)
            {
                conflicts++; // Preserve local authored information.
                continue;
            }
            var known = (local.Replies ?? Array.Empty<ReviewReply>())
                .ToDictionary(r => r.Id, StringComparer.Ordinal);
            var merged = known.Values.ToList();
            foreach (var reply in external.Replies ?? Array.Empty<ReviewReply>())
            {
                if (known.TryGetValue(reply.Id, out var existing))
                {
                    if (existing != reply) conflicts++;
                }
                else { merged.Add(reply); known.Add(reply.Id, reply); replies++; }
            }
            if (merged.Count > ReviewRules.MaxReplies)
                throw new InvalidDataException("Merged review thread exceeds reply limit.");
            var status = local.Status;
            var updated = local.UpdatedUtc;
            if (external.UpdatedUtc > local.UpdatedUtc)
            {
                status = external.Status;
                updated = external.UpdatedUtc;
                if (status != local.Status) changed++;
            }
            comments[index] = local with
            {
                Status = status, UpdatedUtc = updated,
                Replies = merged.OrderBy(r => r.CreatedUtc).ToArray()
            };
        }
        foreach (var external in incoming.Signoffs)
        {
            if (external.VersionId != incoming.VersionId)
                throw new InvalidDataException("Feedback approval references another version.");
            var local = signoffs.FirstOrDefault(s => s.Id == external.Id);
            if (local is null)
            {
                signoffs.Add(external);
                decisions++;
            }
            else if (local != external) conflicts++;
        }
        if (!ReviewRules.ValidCollection(comments, sequence.ReviewVersions, signoffs))
            throw new InvalidDataException("Review merge exceeds limits or contains invalid data.");
        sequence.ReviewComments.Clear();
        sequence.ReviewComments.AddRange(comments);
        sequence.ReviewSignoffs.Clear();
        sequence.ReviewSignoffs.AddRange(signoffs);
        return new MergeReport(created, replies, changed, decisions, conflicts);
    }
}
