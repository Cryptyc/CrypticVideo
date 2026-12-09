using System.Text.RegularExpressions;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal static class TranscriptEditingService
{
    internal sealed record Row(string ClipId, string MediaId, SourceTranscript Transcript,
        int Passage, int Word, double Start, double End, string Text, string Speaker, bool Estimated)
    {
        public override string ToString() =>
            $"{Start:0.000}–{End:0.000}  {Speaker}  {Text}" + (Estimated ? " [estimated]" : "");
    }

    internal static SourceTranscript Import(MediaAsset media, IReadOnlyList<CaptionCue> cues,
        bool joinWordCues = false)
    {
        var passages = new List<TranscriptPassage>();
        foreach (var cue in cues.OrderBy(c => c.Start))
        {
            var start = cue.Start;
            var end = Math.Min(cue.End, media.DurationSeconds);
            if (!double.IsFinite(start) || !double.IsFinite(end) || start < 0 ||
                end <= start || cue.End > media.DurationSeconds + .05)
                throw new InvalidDataException("Transcript timing is outside the source.");
            var text = cue.Text.Trim();
            var speaker = cue.Speaker ?? "";
            // Recognise explicit speaker labels; do not infer identity from text.
            var label = Regex.Match(text, @"^\[([^\]\r\n]{1,128})\]\s+");
            if (label.Success) { speaker = label.Groups[1].Value; text = text[label.Length..]; }
            var tokens = Regex.Matches(text, @"\S+").Select(m => m.Value).ToArray();
            if (tokens.Length == 0) continue;
            var words = tokens.Select((w, i) => new TranscriptWord(w,
                start + (end - start) * i / tokens.Length,
                start + (end - start) * (i + 1) / tokens.Length, tokens.Length != 1)).ToArray();
            var next = new TranscriptPassage(text, start, end, speaker, words);
            if (joinWordCues && passages.Count > 0 && tokens.Length == 1)
            {
                var prev = passages[^1];
                if (prev.Speaker == speaker && start >= prev.End - 1e-7 &&
                    start - prev.End < .65 && prev.Words.Count < 60 &&
                    !Regex.IsMatch(prev.Text, @"[.!?]$"))
                {
                    passages[^1] = prev with { End = end, Text = prev.Text + " " + text,
                        Words = prev.Words.Concat(words).ToArray() };
                    continue;
                }
            }
            passages.Add(next);
        }
        var result = new SourceTranscript(media.SourceGeneration, passages.ToArray());
        if (!SourceTranscript.Valid(result, media.DurationSeconds, media.HasAudio))
            throw new InvalidDataException("Transcript is too large, overlapping or malformed.");
        return result;
    }

    internal static bool Eligible(EditorProject project, TimelineClip clip)
    {
        if (clip.Title is not null || clip.IsAdjustmentLayer || clip.TimeRemap.Enabled ||
            !string.IsNullOrEmpty(clip.SourceSequenceId) || !string.IsNullOrEmpty(clip.MulticamGroupId))
            return false;
        if (clip.IsAudio) return true;
        if (clip.SuppressEmbeddedAudio) return false;
        return string.IsNullOrEmpty(clip.LinkGroupId) ||
            !project.Clips.Any(c => c.IsAudio && c.LinkGroupId == clip.LinkGroupId);
    }

    internal static Row[] Rows(EditorProject project, bool words)
    {
        var rows = new List<Row>();
        var sources = project.Media.ToDictionary(m => m.Id);
        foreach (var clip in project.Clips.Where(c => Eligible(project, c)))
        {
            if (!sources.TryGetValue(clip.MediaId, out var media) || !media.HasAudio ||
                media.SourceSettings.Transcript is not { } transcript ||
                transcript.Generation != media.SourceGeneration) continue;
            for (var i = 0; i < transcript.Passages.Count; i++)
            {
                var p = transcript.Passages[i];
                if (p.End <= clip.SourceIn || p.Start >= clip.SourceIn + clip.Duration) continue;
                void Add(int word, double start, double end, string text, bool estimated)
                {
                    var a = Math.Max(start, clip.SourceIn);
                    var b = Math.Min(end, clip.SourceIn + clip.Duration);
                    if (b <= a) return;
                    rows.Add(new Row(clip.Id, media.Id, transcript, i, word,
                        clip.Start + a - clip.SourceIn, clip.Start + b - clip.SourceIn,
                        text, p.Speaker, estimated || a > start + 1e-7 || b < end - 1e-7));
                }
                if (words)
                    for (var j = 0; j < p.Words.Count; j++)
                    {
                        var w = p.Words[j];
                        Add(j, w.Start, w.End, w.Text, w.Estimated);
                    }
                else Add(-1, p.Start, p.End, p.Text, false);
            }
        }
        return rows.OrderBy(r => r.Start).ThenBy(r => r.ClipId).ThenBy(r => r.Word).ToArray();
    }

    internal static bool Filler(Row row) => row.Word >= 0 &&
        Regex.IsMatch(row.Text.Trim().Trim(',', '.', '!', '?', ';', ':'),
            @"^(um+|uh+|erm+|er+|ah+|hmm+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool Current(EditorProject project, Row row)
    {
        var clip = project.Clips.FirstOrDefault(c => c.Id == row.ClipId);
        var media = project.Media.FirstOrDefault(m => m.Id == row.MediaId);
        if (clip is null || media is null || clip.MediaId != media.Id ||
            !Eligible(project, clip) || !ReferenceEquals(media.SourceSettings.Transcript, row.Transcript) ||
            media.SourceGeneration != row.Transcript.Generation ||
            row.Passage < 0 || row.Passage >= row.Transcript.Passages.Count) return false;
        var p = row.Transcript.Passages[row.Passage];
        if (row.Word >= p.Words.Count) return false;
        var a = row.Word < 0 ? p.Start : p.Words[row.Word].Start;
        var b = row.Word < 0 ? p.End : p.Words[row.Word].End;
        return Math.Abs(clip.Start + Math.Max(a, clip.SourceIn) - clip.SourceIn - row.Start) < 1e-7 &&
            Math.Abs(clip.Start + Math.Min(b, clip.SourceIn + clip.Duration) - clip.SourceIn - row.End) < 1e-7;
    }

    // Must be called inside the shared timeline transaction: any failed range
    // rejects the entire batch. Reverse order preserves earlier coordinates.
    internal static bool Ripple(EditorProject project, IReadOnlyList<Row> selected)
    {
        if (selected.Count == 0 || selected.Count > 500 || selected.Any(r => r.Estimated || !Current(project, r)))
            return false;
        return RippleRanges(project, selected.Select(r => (r.Start, r.End)));
    }

    internal static bool RippleRanges(EditorProject project, IEnumerable<(double Start, double End)> ranges)
    {
        var fps = project.FrameRate;
        if (!double.IsFinite(fps) || fps <= 0) return false;
        var merged = new List<(double Start, double End)>();
        foreach (var range in ranges.OrderBy(r => r.Start))
        {
            // Round inward: never delete unselected speech outside the interval.
            var a = Math.Ceiling(range.Start * fps - 1e-7) / fps;
            var b = Math.Floor(range.End * fps + 1e-7) / fps;
            if (!double.IsFinite(a) || !double.IsFinite(b) || a < 0 || b <= a ||
                b > project.ActiveSequence.DurationSeconds + 1e-7) return false;
            if (merged.Count > 0 && a <= merged[^1].End + 1e-7)
                merged[^1] = (merged[^1].Start, Math.Max(b, merged[^1].End));
            else merged.Add((a, b));
        }
        if (merged.Count == 0 || merged.Count > 500) return false;
        // Explicit all-track operation: never leave an unshifted sync-off lane.
        var tracks = Enumerable.Range(0, project.Tracks.Count).ToHashSet();
        foreach (var range in merged.AsEnumerable().Reverse())
            if (!TimelineEditing.RippleDeleteRange(project, range.Start, range.End, tracks))
                return false;
        return true;
    }

    // Complement the existing padded voiced intervals; silence is advisory.
    internal static IReadOnlyList<SmartEditRange> SilenceGaps(
        IReadOnlyList<SmartEditRange> voiced, double duration, double minimum)
    {
        var result = new List<SmartEditRange>();
        var cursor = 0d;
        foreach (var r in voiced.OrderBy(r => r.Start))
        {
            if (r.Start - cursor >= minimum) result.Add(new(cursor, r.Start, "Detected silence"));
            cursor = Math.Max(cursor, r.End);
        }
        if (duration - cursor >= minimum) result.Add(new(cursor, duration, "Detected silence"));
        return result;
    }
}
