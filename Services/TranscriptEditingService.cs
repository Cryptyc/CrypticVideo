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

    // Import a conventional Whisper/WhisperX-style segments JSON file.
    // A word without both boundaries is not considered precisely timed.
    internal static SourceTranscript ImportJson(MediaAsset media, string json)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var segments = document.RootElement.GetProperty("segments");
        var passages = new List<TranscriptPassage>();
        foreach (var segment in segments.EnumerateArray())
        {
            if (passages.Count >= 50000) throw new InvalidDataException("Too many transcript segments.");
            var start = segment.GetProperty("start").GetDouble();
            var end = segment.GetProperty("end").GetDouble();
            var text = segment.GetProperty("text").GetString()?.Trim() ?? "";
            var speaker = segment.TryGetProperty("speaker", out var label) && label.ValueKind == System.Text.Json.JsonValueKind.String
                ? label.GetString() ?? "" : "";
            if (segment.TryGetProperty("words", out var list) && list.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                var words = new List<TranscriptWord>();
                foreach (var word in list.EnumerateArray())
                {
                    if (words.Count >= 500) throw new InvalidDataException("Too many words in one segment.");
                    if (!word.TryGetProperty("start", out var a) || !word.TryGetProperty("end", out var b) ||
                        a.ValueKind != System.Text.Json.JsonValueKind.Number || b.ValueKind != System.Text.Json.JsonValueKind.Number)
                        continue;
                    var value = word.GetProperty("word").GetString()?.Trim() ?? "";
                    if (value.Length > 0) words.Add(new(value, a.GetDouble(), b.GetDouble(), false));
                }
                passages.Add(new(text, start, end, speaker, words.ToArray()));
            }
            else
            {
                var estimated = Import(media, new[] { new CaptionCue(start, end, text, Speaker: speaker) });
                passages.AddRange(estimated.Passages.Select(p => p with {
                    Words = p.Words.Select(w => w with { Estimated = true }).ToArray() }));
            }
        }
        var result = new SourceTranscript(media.SourceGeneration, passages.OrderBy(p => p.Start).ToArray());
        if (result.Passages.Count == 0 || !SourceTranscript.Valid(result, media.DurationSeconds, media.HasAudio))
            throw new InvalidDataException("Invalid or overlapping timed transcript JSON.");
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
    internal static bool Ripple(EditorProject project, IReadOnlyList<Row> selected, bool closeGap = true)
    {
        if (selected.Count == 0 || selected.Count > 500 || selected.Any(r => r.Estimated || !Current(project, r)))
            return false;
        return RippleRanges(project, selected.Select(r => (r.Start, r.End)), closeGap);
    }

    internal static bool RippleRanges(EditorProject project, IEnumerable<(double Start, double End)> ranges, bool closeGap = true)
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
            if (!(closeGap ? TimelineEditing.RippleDeleteRange(project, range.Start, range.End, tracks) :
                LiftRange(project, range.Start, range.End))) return false;
        return true;
    }

    // Lift leaves the gap and markers in place. Require aligned linked
    // geometry at both boundaries before calling the existing split/delete code.
    private static bool LiftRange(EditorProject project, double start, double end)
    {
        var affected = project.Clips.Where(c => c.Start < end - 1e-7 &&
            c.Start + c.Duration > start + 1e-7).ToArray();
        if (affected.Length == 0 || !ProfessionalTrimEditing.CanRipple(project, affected,
            c => ProfessionalTrimEditing.DeleteAction(c, start, end))) return false;
        foreach (var boundary in new[] { end, start })
        {
            var crossing = project.Clips.Where(c => c.Start < boundary - 1e-7 &&
                c.Start + c.Duration > boundary + 1e-7).ToArray();
            if (crossing.Length == 0) continue;
            // Reject sub-frame fragments, and groups that would split only one side.
            var ids = crossing.Select(c => c.Id).ToHashSet();
            if (crossing.Any(c => boundary - c.Start <= TimelineEditing.Frame(project) * .5 ||
                    c.Start + c.Duration - boundary <= TimelineEditing.Frame(project) * .5) ||
                TimelineEditing.WithLinkedClips(project, ids).Any(c => !ids.Contains(c.Id)) ||
                !TimelineEditing.Split(project, ids, boundary)) return false;
        }
        var inside = project.Clips.Where(c => c.Start >= start - 1e-7 &&
            c.Start + c.Duration <= end + 1e-7 && c.Start < end - 1e-7).Select(c => c.Id).ToHashSet();
        if (inside.Count == 0 || TimelineEditing.WithLinkedClips(project, inside).Any(c => !inside.Contains(c.Id)))
            return false;
        return TimelineEditing.Delete(project, inside);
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
