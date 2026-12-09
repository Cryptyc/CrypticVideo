using System.Text.RegularExpressions;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal static class TranscriptEditingService
{
    internal sealed record Row(string ClipId, string MediaId, SourceTranscript Transcript,
        int Passage, int Word, double Start, double End, string Text, string Speaker, bool Estimated, string Instance = "")
    {
        public override string ToString() =>
            $"{Start:0.000}–{End:0.000}  {Speaker}  {Text}" + (Estimated ? " [estimated]" : "");
    }

    internal static TranscriptRecordingStamp? CaptureStamp(MediaAsset media)
    {
        try
        {
            var stamp = MediaSourceFileStamp.Capture(media.FilePath);
            return stamp.Size > 0 ? new(stamp.Size, stamp.LastWriteTicks) : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static bool RecordingCurrent(MediaAsset media, SourceTranscript transcript) =>
        media.SourceGeneration == transcript.Generation &&
        transcript.RecordingStamp is { } expected && CaptureStamp(media) == expected;

    internal static SourceTranscript Import(MediaAsset media, IReadOnlyList<CaptionCue> cues,
        bool joinWordCues = false, bool trustSingleWordCues = true)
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
                start + (end - start) * (i + 1) / tokens.Length, tokens.Length != 1 || !trustSingleWordCues)).ToArray();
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
        var result = new SourceTranscript(media.SourceGeneration, passages.ToArray(), RecordingStamp: CaptureStamp(media));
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
        IReadOnlyList<TranscriptSpeechRegion>? speech = null;
        double? analyzedThrough = document.RootElement.TryGetProperty("analyzed_through_seconds", out var coverage) ? coverage.GetDouble() : null;
        if (document.RootElement.TryGetProperty("speech_regions", out var regions))
        {
            if (regions.ValueKind != System.Text.Json.JsonValueKind.Array || regions.GetArrayLength() > 100000)
                throw new InvalidDataException("Invalid voice activity regions.");
            speech = regions.EnumerateArray().Select(r => new TranscriptSpeechRegion(
                r.GetProperty("start").GetDouble(), Math.Min(media.DurationSeconds, r.GetProperty("end").GetDouble()))).ToArray();
        }
        var passages = new List<TranscriptPassage>();
        foreach (var segment in segments.EnumerateArray())
        {
            if (passages.Count >= 50000) throw new InvalidDataException("Too many transcript segments.");
            var start = segment.GetProperty("start").GetDouble();
            var end = Math.Min(media.DurationSeconds, segment.GetProperty("end").GetDouble());
            var text = segment.GetProperty("text").GetString()?.Trim() ?? "";
            var speaker = segment.TryGetProperty("speaker", out var label) && label.ValueKind == System.Text.Json.JsonValueKind.String
                ? label.GetString() ?? "" : "";
            if (segment.TryGetProperty("words", out var list) && list.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                if (list.GetArrayLength() > 500) throw new InvalidDataException("Too many words in one segment.");
                var candidates = new List<(string Text, string Speaker, double? Start, double? End)>();
                foreach (var word in list.EnumerateArray())
                {
                    var value = word.GetProperty("word").GetString()?.Trim() ?? "";
                    if (value.Length == 0) continue;
                    var wordSpeaker = word.TryGetProperty("speaker", out var ws) && ws.ValueKind == System.Text.Json.JsonValueKind.String ? ws.GetString() ?? "" : "";
                    double? a = word.TryGetProperty("start", out var from) && from.ValueKind == System.Text.Json.JsonValueKind.Number ? from.GetDouble() : null;
                    double? b = word.TryGetProperty("end", out var to) && to.ValueKind == System.Text.Json.JsonValueKind.Number ? to.GetDouble() : null;
                    if (word.TryGetProperty("estimated", out var estimate) && estimate.ValueKind == System.Text.Json.JsonValueKind.True)
                        a = b = null;
                    candidates.Add((value, wordSpeaker, a, b));
                }
                var words = new List<TranscriptWord>();
                var cursor = start;
                for (var i = 0; i < candidates.Count;)
                {
                    var word = candidates[i];
                    bool Timed((string Text, string Speaker, double? Start, double? End) w) =>
                        w.Start.HasValue && w.End.HasValue && double.IsFinite(w.Start.Value) &&
                        double.IsFinite(w.End.Value) && w.Start.Value >= start - 1e-7 &&
                        w.End.Value <= end + .0001 && w.End.Value > w.Start.Value;
                    if (Timed(word))
                    {
                        var from = Math.Max(start, word.Start!.Value);
                        var to = Math.Min(end, word.End!.Value);
                        if (from < cursor - 1e-7 || to <= from)
                            throw new InvalidDataException("Overlapping or invalid aligned words.");
                        words.Add(new(word.Text, from, to, false, word.Speaker));
                        cursor = to; i++; continue;
                    }
                    var next = i + 1;
                    while (next < candidates.Count && !Timed(candidates[next])) next++;
                    var limit = next == candidates.Count ? end : Math.Max(cursor, candidates[next].Start!.Value);
                    // Preserve unaligned tokens, even when the neighbouring
                    // aligned words leave no free time. They stay non-cuttable.
                    for (var j = i; j < next; j++)
                    {
                        var missing = candidates[j];
                        words.Add(new(missing.Text,
                            cursor + (limit - cursor) * (j - i) / (next - i),
                            cursor + (limit - cursor) * (j - i + 1) / (next - i),
                            true, missing.Speaker));
                    }
                    cursor = limit; i = next;
                }
                if (words.Count == 0)
                {
                    var estimated = Import(media, new[] { new CaptionCue(start, end, text, Speaker: speaker) });
                    passages.AddRange(estimated.Passages.Select(p => p with { Words = p.Words.Select(w => w with { Estimated = true }).ToArray() }));
                }
                else passages.Add(new(text, start, end, speaker, words.ToArray()));
            }
            else
            {
                var estimated = Import(media, new[] { new CaptionCue(start, end, text, Speaker: speaker) });
                passages.AddRange(estimated.Passages.Select(p => p with {
                    Words = p.Words.Select(w => w with { Estimated = true }).ToArray() }));
            }
        }
        var result = new SourceTranscript(media.SourceGeneration, passages.OrderBy(p => p.Start).ToArray(), speech, CaptureStamp(media), analyzedThrough);
        if ((result.Passages.Count == 0 && result.SpeechRegions is null) || !SourceTranscript.Valid(result, media.DurationSeconds, media.HasAudio))
            throw new InvalidDataException("Invalid or overlapping timed transcript JSON.");
        return result;
    }

    // Kept for the legacy per-clip raw audio analysis, which cannot
    // decode a nested reference or time-remapped audio window directly.
    internal static bool Eligible(EditorProject project, TimelineClip clip) =>
        TranscriptProjection.Audible(project.ActiveSequence, clip) && !clip.TimeRemap.Enabled &&
        string.IsNullOrEmpty(clip.SourceSequenceId) && string.IsNullOrEmpty(clip.MulticamGroupId);

    internal static Row[] Rows(EditorProject project, bool words)
    {
        var rows = new List<Row>();
        var indices = new Dictionary<SourceTranscript, double[]>(ReferenceEqualityComparer.Instance);
        var work = 0;
        foreach (var window in TranscriptProjection.Windows(project))
        {
            if (TranscriptProjection.Transcript(window) is not { } transcript) continue;
            if (!indices.TryGetValue(transcript, out var maxEnds))
            {
                maxEnds = new double[transcript.Passages.Count];
                for (var j = 0; j < maxEnds.Length; j++)
                    maxEnds[j] = Math.Max(j == 0 ? 0 : maxEnds[j - 1], transcript.Passages[j].End);
                indices.Add(transcript, maxEnds);
            }
            var first = 0; var last = maxEnds.Length;
            while (first < last)
            {
                var mid = first + (last - first) / 2;
                if (maxEnds[mid] <= window.SourceStart) first = mid + 1;
                else last = mid;
            }
            for (var i = first; i < transcript.Passages.Count; i++)
            {
                if (++work > 2000000) throw new InvalidOperationException("Transcript projection is too complex; use a shorter sequence.");
                var p = transcript.Passages[i];
                if (p.Start >= window.SourceEnd) break;
                if (p.End <= window.SourceStart) continue;
                void Add(int word, double start, double end, string text, string speaker, bool estimated)
                {
                    var a = Math.Max(start, window.SourceStart);
                    var b = Math.Min(end, window.SourceEnd);
                    if (b < a || (b == a && (!estimated || start != end || start < window.SourceStart || start >= window.SourceEnd))) return;
                    if (rows.Count >= 200000) throw new InvalidOperationException("Transcript view exceeds 200,000 rows; use a shorter sequence.");
                    rows.Add(new Row(window.RootClipId, window.Media.Id, transcript, i, word,
                        window.At(a), window.At(b), text, speaker,
                        estimated || a > start + 1e-7 || b < end - 1e-7, window.Path));
                }
                if (words)
                    for (var j = 0; j < p.Words.Count; j++)
                    {
                        var w = p.Words[j];
                        Add(j, w.Start, w.End, w.Text, string.IsNullOrEmpty(w.Speaker) ? p.Speaker : w.Speaker, w.Estimated);
                    }
                else Add(-1, p.Start, p.End, p.Text, p.Speaker, false);
            }
        }
        return rows.OrderBy(r => r.Start).ThenBy(r => r.Instance).ThenBy(r => r.Word).ToArray();
    }

    internal static bool Filler(Row row) => row.Word >= 0 &&
        Regex.IsMatch(row.Text.Trim().Trim(',', '.', '!', '?', ';', ':'),
            @"^(um+|uh+|erm+|er+|ah+|hmm+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool Current(EditorProject project, Row row) => CurrentRows(project, new[] { row });

    internal static bool CurrentRows(EditorProject project, IReadOnlyList<Row> rows)
    {
        if (rows.Count == 0) return false;
        var windows = TranscriptProjection.Windows(project).ToDictionary(w => w.Path, StringComparer.Ordinal);
        var checkedSources = new Dictionary<string, bool>();
        return rows.All(row => windows.TryGetValue(row.Instance, out var window) &&
            Current(window, row) && (checkedSources.TryGetValue(window.Media.Id, out var ok) ? ok :
                checkedSources[window.Media.Id] = RecordingCurrent(window.Media, row.Transcript)));
    }

    private static bool Current(TranscriptProjection.Window window, Row row)
    {
        if (window.RootClipId != row.ClipId || window.Media.Id != row.MediaId || !ReferenceEquals(TranscriptProjection.Transcript(window), row.Transcript) ||
            row.Passage < 0 || row.Passage >= row.Transcript.Passages.Count) return false;
        var p = row.Transcript.Passages[row.Passage];
        if (row.Word < -1 || row.Word >= p.Words.Count) return false;
        var a = row.Word < 0 ? p.Start : p.Words[row.Word].Start;
        var b = row.Word < 0 ? p.End : p.Words[row.Word].End;
        var start = Math.Max(a, window.SourceStart);
        var end = Math.Min(b, window.SourceEnd);
        var estimated = (row.Word >= 0 && p.Words[row.Word].Estimated) || start > a + 1e-7 || end < b - 1e-7;
        if (estimated != row.Estimated) return false;
        return (end > start || (row.Estimated && a == b && a >= window.SourceStart && a < window.SourceEnd)) && Math.Abs(window.At(start) - row.Start) < 1e-7 &&
            Math.Abs(window.At(end) - row.End) < 1e-7;
    }

    internal static SourceTranscript RefineWord(MediaAsset media, SourceTranscript transcript,
        int passage, int word, double start, double end, string speaker)
    {
        if (!double.IsFinite(start) || !double.IsFinite(end) || end <= start || passage < 0 || passage >= transcript.Passages.Count ||
            word < 0 || word >= transcript.Passages[passage].Words.Count)
            throw new ArgumentException("Select one source word.");
        var passages = transcript.Passages.ToArray();
        var p = passages[passage];
        var words = p.Words.ToArray();
        words[word] = words[word] with { Start = start, End = end, Estimated = false, Speaker = speaker };
        passages[passage] = p with { Words = words };
        var result = transcript with { Passages = passages };
        if (!RecordingCurrent(media, transcript) || !SourceTranscript.Valid(result, media.DurationSeconds, media.HasAudio))
            throw new ArgumentException("Word bounds must be ordered, non-overlapping and inside the source passage.");
        return result;
    }

    // Must be called inside the shared timeline transaction: any failed range
    // rejects the entire batch. Reverse order preserves earlier coordinates.
    internal static bool Ripple(EditorProject project, IReadOnlyList<Row> selected, bool closeGap = true)
    {
        if (selected.Count == 0 || selected.Count > 500 || selected.Any(r => r.Estimated) || !CurrentRows(project, selected))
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
        // Each interval can split every overlapping clip. Bound work and
        // the persisted clip count before potentially allocating huge histories.
        var clipCount = project.Sequences.Sum(s => (long)s.Clips.Count);
        if ((long)project.Clips.Count * merged.Count > 2000000) return false;
        var addedUpperBound = merged.Sum(r => (long)project.Clips.Count(c => c.Start < r.Start && c.Start + c.Duration > r.End));
        if (clipCount + addedUpperBound > 100000) return false;
        // Explicit all-track operation: never leave an unshifted sync-off lane.
        var tracks = Enumerable.Range(0, project.Tracks.Count).ToHashSet();
        foreach (var range in merged.AsEnumerable().Reverse())
            if (!(closeGap ? TimelineEditing.RippleDeleteRange(project, range.Start, range.End, tracks) :
                LiftRange(project, range.Start, range.End))) return false;
        if (project.Sequences.Sum(s => (long)s.Clips.Count) > 100000) return false;
        ProjectFileService.ValidateTranscriptTimelineSize(project);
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
