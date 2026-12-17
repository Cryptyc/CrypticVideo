using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Advisory, source-relative plans. No analysis mutates the project.</summary>
internal static class AssistedEditPlanning
{
    internal static (int Visible, int Hidden) SelectionCounts(
        IEnumerable<(SmartEditRange Range, bool Selected, bool Visible)> choices)
    {
        int visible = 0, hidden = 0;
        foreach (var choice in choices.Where(c => c.Selected))
            if (choice.Visible) visible++; else hidden++;
        return (visible, hidden);
    }

    internal static SmartEditRange[] ReviewedSelection(
        IEnumerable<(SmartEditRange Range, bool Selected, bool Visible)> choices,
        bool acknowledgeHidden)
    {
        var selected = choices.Where(c => c.Selected).ToArray();
        if (selected.Any(c => !c.Visible) && !acknowledgeHidden)
            throw new InvalidOperationException("Review the hidden selected ranges or explicitly acknowledge their inclusion.");
        return selected.Select(c => c.Range).ToArray();
    }

    internal static SmartEditRange[] Passages(SourceTranscript transcript, double sourceIn,
        double duration, string query, string speaker)
    {
        ValidateWindow(sourceIn, duration);
        query = query.Trim();
        speaker = speaker.Trim();
        var output = new List<SmartEditRange>();
        foreach (var passage in transcript.Passages)
        {
            if (speaker.Length == 0 || (string.Equals(passage.Speaker, speaker, StringComparison.OrdinalIgnoreCase) &&
                !passage.Words.Any(w => w.Speaker.Length > 0 && !string.Equals(w.Speaker, speaker, StringComparison.OrdinalIgnoreCase))))
            {
                if (query.Length == 0 || IntelligentMediaSearch.TextScore(passage.Text, query) > 0)
                    Add(passage.Start, passage.End, Label(passage.Speaker, passage.Text));
            }
            else
            {
                // Mixed-speaker passages: only explicit aligned word intervals are usable.
                foreach (var word in passage.Words)
                    if (!word.Estimated && string.Equals(word.Speaker, speaker, StringComparison.OrdinalIgnoreCase) &&
                        (query.Length == 0 || IntelligentMediaSearch.TextScore(passage.Text, query) > 0))
                        Add(word.Start, word.End, Label(word.Speaker, word.Text));
            }
        }
        if (speaker.Length > 0)
        {
            // Remove conflicting evidence, including uncertain word timing in
            // mixed passages. Never allow overlapping other-speaker annotations
            // to be silently restored by a selected passage.
            var exclusions = new List<SmartEditRange>();
            foreach (var passage in transcript.Passages)
            {
                bool target = string.Equals(passage.Speaker, speaker, StringComparison.OrdinalIgnoreCase);
                bool mixed = passage.Words.Any(w => w.Speaker.Length > 0 &&
                    !string.Equals(w.Speaker, passage.Speaker, StringComparison.OrdinalIgnoreCase));
                if (!target && !passage.Words.Any(w => !w.Estimated &&
                    string.Equals(w.Speaker, speaker, StringComparison.OrdinalIgnoreCase)))
                {
                    if (Clip(passage.Start, passage.End, sourceIn, duration, "") is { } excluded)
                        exclusions.Add(excluded);
                }
                else if (mixed || !target)
                {
                    foreach (var word in passage.Words)
                        if (word.Estimated || !string.Equals(word.Speaker, speaker, StringComparison.OrdinalIgnoreCase))
                            if (Clip(word.Start, word.End, sourceIn, duration, "") is { } excluded)
                                exclusions.Add(excluded);
                }
            }
            // Merge exclusions first, then subtract from each positive interval.
            var blocked = new List<SmartEditRange>();
            foreach (var exclusion in exclusions.OrderBy(r => r.Start))
            {
                if (blocked.Count > 0 && exclusion.Start <= blocked[^1].End)
                    blocked[^1] = blocked[^1] with { End = Math.Max(blocked[^1].End, exclusion.End) };
                else blocked.Add(exclusion);
            }
            var safe = new List<SmartEditRange>();
            foreach (var range in output)
            {
                double cursor = range.Start;
                foreach (var exclusion in blocked)
                {
                    if (exclusion.End <= cursor) continue;
                    if (exclusion.Start >= range.End) break;
                    if (exclusion.Start > cursor)
                        safe.Add(range with { Start = cursor, End = exclusion.Start });
                    cursor = Math.Max(cursor, exclusion.End);
                    if (cursor >= range.End) break;
                }
                if (cursor < range.End) safe.Add(range with { Start = cursor });
            }
            output = safe;
        }
        return output.OrderBy(x => x.Start).ThenBy(x => x.End).ToArray();

        void Add(double start, double end, string label)
        {
            var range = Clip(start, end, sourceIn, duration, label);
            if (range is not null) output.Add(range);
        }
    }

    // Speaker isolation deliberately retains only complete frames inside reviewed
    // speaker evidence. Handles and gap bridging would reintroduce excluded speech.
    internal static SmartEditingService.FrameRange[] SpeakerFrames(IEnumerable<SmartEditRange> selected,
        double duration, double fps)
    {
        ValidateWindow(0, duration);
        if (!double.IsFinite(fps) || fps < 1 || fps > 240) throw new ArgumentException("Invalid frame rate.");
        var intervals = new List<SmartEditRange>();
        foreach (var range in selected.Where(r => double.IsFinite(r.Start) && double.IsFinite(r.End) &&
            r.End > r.Start).OrderBy(r => r.Start))
        {
            var start = Math.Clamp(range.Start, 0, duration);
            var end = Math.Clamp(range.End, 0, duration);
            if (end <= start) continue;
            if (intervals.Count > 0 && start <= intervals[^1].End)
                intervals[^1] = intervals[^1] with { End = Math.Max(end, intervals[^1].End) };
            else intervals.Add(range with { Start = start, End = end });
        }
        return intervals.Select(r => new SmartEditingService.FrameRange(
            (long)Math.Ceiling(r.Start * fps - 1e-7),
            (long)Math.Floor(r.End * fps + 1e-7), r.Label))
            .Where(r => r.Count > 0).ToArray();
    }

    internal static SmartEditRange[] Speech(SourceTranscript transcript, double sourceIn, double duration)
    {
        ValidateWindow(sourceIn, duration);
        if (transcript.SpeechRegions is not { } speech ||
            transcript.AnalyzedThroughSeconds is not double through ||
            !double.IsFinite(through) || through + 1e-7 < sourceIn + duration)
            throw new InvalidOperationException("Complete voice activity analysis is required for this clip. Use Professional Transcript Editing > Aligned speech analysis.");
        // Preserve transcript evidence even when VAD misses a quiet word.
        return speech.Select(x => Clip(x.Start, x.End, sourceIn, duration, "Voice activity"))
            .Concat(transcript.Passages.Select(x => Clip(x.Start, x.End, sourceIn, duration, "Transcript speech")))
            .OfType<SmartEditRange>().OrderBy(x => x.Start).ToArray();
    }

    internal static SmartEditRange[] Footage(IEnumerable<IntelligentMediaSearch.Hit> hits,
        double sourceIn, double duration, double seconds, int limit)
    {
        ValidateWindow(sourceIn, duration);
        if (!double.IsFinite(seconds) || seconds < .25 || seconds > 30 || limit is < 1 or > 100)
            throw new ArgumentException("Invalid footage selection limits.");
        var result = new List<SmartEditRange>();
        foreach (var hit in hits.Where(h => h.Kind == "visual" && h.Time is double t &&
                     double.IsFinite(t) && t >= sourceIn && t < sourceIn + duration &&
                     double.IsFinite(h.Score) && h.Score > 0)
                     .OrderByDescending(h => h.Score).ThenBy(h => h.Time))
        {
            var time = hit.Time!.Value;
            var range = Clip(time - seconds / 2, time + seconds / 2, sourceIn, duration,
                $"Visual match ({hit.Score:0.00}): {hit.Text}");
            if (range is null || result.Any(r => r.Start < range.End && range.Start < r.End)) continue;
            result.Add(range);
            if (result.Count == limit) break;
        }
        return result.OrderBy(x => x.Start).ToArray();
    }

    private static string Label(string speaker, string text) =>
        (string.IsNullOrWhiteSpace(speaker) ? "" : "[" + speaker + "] ") + text.Replace('\r', ' ').Replace('\n', ' ');

    private static void ValidateWindow(double sourceIn, double duration)
    {
        if (!double.IsFinite(sourceIn) || sourceIn < 0 || !double.IsFinite(duration) ||
            duration <= 0 || duration > 14400 || !double.IsFinite(sourceIn + duration))
            throw new ArgumentException("Invalid source window.");
    }

    private static SmartEditRange? Clip(double start, double end, double sourceIn, double duration, string label)
    {
        if (!double.IsFinite(start) || !double.IsFinite(end) || end <= start) return null;
        var from = Math.Max(0, start - sourceIn);
        var to = Math.Min(duration, end - sourceIn);
        return to > from ? new(from, to, label) : null;
    }
}
