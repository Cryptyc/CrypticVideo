namespace CrypticVideo.Models;

/// <summary>Review information is per-sequence, portable and non-destructive.
/// All entries are immutable: undo/redo and autosave never share mutable notes.</summary>
public enum ReviewPriority { Normal, High, Blocking }
public enum ReviewStatus { Open, Resolved }
public enum ReviewDecision { Approved, ChangesRequested }

public sealed record ReviewReply(
    string Id, string Author, string Text, DateTimeOffset CreatedUtc);

public sealed record ReviewComment(
    string Id, double Start, double End, string ClipId, string Author,
    string Text, ReviewPriority Priority, ReviewStatus Status,
    DateTimeOffset CreatedUtc, DateTimeOffset UpdatedUtc,
    IReadOnlyList<ReviewReply>? Replies = null);

/// <summary>Lightweight fingerprints only. Version snapshots do not duplicate
/// media or pretend to provide historical video playback.</summary>
public sealed record ReviewClipStamp(
    string Id, string Name, int TrackIndex, double Start,
    double Duration, string Digest);

public sealed record ReviewVersion(
    string Id, string Name, string Author, DateTimeOffset CreatedUtc,
    string Fingerprint, IReadOnlyList<ReviewClipStamp> Clips);

public sealed record ReviewSignoff(
    string Id, string VersionId, string Reviewer, ReviewDecision Decision,
    string Note, DateTimeOffset CreatedUtc,
    bool PictureChecked = false, bool AudioChecked = false,
    bool CaptionsChecked = false, bool FeedbackChecked = false);

public static class ReviewRules
{
    public const int MaxComments = 2000;
    public const int MaxVersions = 50;
    public const int MaxSignoffs = 400;
    public const int MaxReplies = 50;

    private static bool Id(string? id) => id is { Length: >= 1 and <= 128 } &&
        id.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_');
    private static bool Person(string? s) => !string.IsNullOrWhiteSpace(s) &&
        s.Length <= 100;
    private static bool Time(double s) =>
        double.IsFinite(s) && s >= 0 && s <= 24 * 3600;
    private static bool Utc(DateTimeOffset dt) =>
        dt > DateTimeOffset.UnixEpoch &&
        dt < DateTimeOffset.UtcNow.AddYears(2);

    public static bool ValidComment(ReviewComment? note) =>
        note is not null && Id(note.Id) &&
        Time(note.Start) && Time(note.End) && note.End >= note.Start &&
        (string.IsNullOrEmpty(note.ClipId) || Id(note.ClipId)) &&
        Person(note.Author) &&
        note.Text is { Length: >= 1 and <= 4000 } &&
        Enum.IsDefined(note.Priority) && Enum.IsDefined(note.Status) &&
        Utc(note.CreatedUtc) && Utc(note.UpdatedUtc) &&
        note.UpdatedUtc >= note.CreatedUtc &&
        note.Replies is { Count: <= MaxReplies } replies &&
        replies.All(r => r is not null && Id(r.Id) && Person(r.Author) &&
            r.Text is { Length: >= 1 and <= 4000 } && Utc(r.CreatedUtc)) &&
        replies.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() ==
            replies.Count;

    public static bool ValidVersion(ReviewVersion? version) =>
        version is not null && Id(version.Id) &&
        version.Name is { Length: >= 1 and <= 128 } &&
        Person(version.Author) && Utc(version.CreatedUtc) &&
        version.Fingerprint is { Length: 64 } &&
        version.Fingerprint.All(char.IsAsciiHexDigit) &&
        version.Clips is { Count: <= 3000 } &&
        version.Clips.All(c => c is not null && Id(c.Id) &&
            c.Name is { Length: <= 512 } &&
            c.TrackIndex is >= 0 and < 128 && Time(c.Start) &&
            double.IsFinite(c.Duration) && c.Duration > 0 &&
            c.Digest is { Length: 64 } &&
            c.Digest.All(char.IsAsciiHexDigit)) &&
        version.Clips.Select(c => c.Id).Distinct(StringComparer.Ordinal)
            .Count() == version.Clips.Count;

    public static bool ValidSignoff(ReviewSignoff? signoff) =>
        signoff is not null && Id(signoff.Id) && Id(signoff.VersionId) &&
        Person(signoff.Reviewer) && Enum.IsDefined(signoff.Decision) &&
        signoff.Note is { Length: <= 2000 } && Utc(signoff.CreatedUtc) &&
        (signoff.Decision != ReviewDecision.Approved ||
         (signoff.PictureChecked && signoff.AudioChecked &&
          signoff.CaptionsChecked && signoff.FeedbackChecked));

    public static bool ValidCollection(
        IReadOnlyList<ReviewComment>? comments,
        IReadOnlyList<ReviewVersion>? versions,
        IReadOnlyList<ReviewSignoff>? signoffs)
    {
        if (comments is not { Count: <= MaxComments } ||
            versions is not { Count: <= MaxVersions } ||
            signoffs is not { Count: <= MaxSignoffs } ||
            comments.Any(c => !ValidComment(c)) ||
            versions.Any(v => !ValidVersion(v)) ||
            signoffs.Any(s => !ValidSignoff(s)))
            return false;
        var versionIds = versions.Select(v => v.Id)
            .ToHashSet(StringComparer.Ordinal);
        return comments.Select(c => c.Id)
                .Distinct(StringComparer.Ordinal).Count() == comments.Count &&
            versions.Select(v => v.Id)
                .Distinct(StringComparer.Ordinal).Count() == versions.Count &&
            signoffs.Select(s => s.Id)
                .Distinct(StringComparer.Ordinal).Count() == signoffs.Count &&
            signoffs.All(s => versionIds.Contains(s.VersionId));
    }
}
