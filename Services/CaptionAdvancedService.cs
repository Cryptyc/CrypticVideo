using System.Text.RegularExpressions;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Frame-aware caption edits, quality control and karaoke segment
/// generation. All operations mutate only the active sequence; UI wraps them
/// in the normal timeline undo/redo transaction.</summary>
internal static class CaptionAdvancedService
{
    internal sealed record Finding(string ClipId, string Message, double Time,
        bool IsError = false);

    public static IReadOnlyList<CaptionWordTiming> EstimateWords(
        string captionText, double duration, double fps)
    {
        var tokens = Regex.Matches(captionText, @"\S+")
            .Select(m => m.Value).ToArray();
        if (tokens.Length == 0) return Array.Empty<CaptionWordTiming>();
        if (tokens.Length > 200)
            throw new InvalidOperationException("A caption supports at most 200 timed words.");
        var frames = Math.Max(1, (int)Math.Round(duration * fps));
        if (tokens.Length > frames)
            throw new InvalidOperationException("Too many words for frame-precise timing.");
        var weights = tokens.Select(w => Math.Max(1, w.Length)).ToArray();
        var total = weights.Sum();
        var result = new List<CaptionWordTiming>();
        var position = 0;
        for (var i = 0; i < tokens.Length; i++)
        {
            var remaining = tokens.Length - i - 1;
            var proportionalEnd = (int)Math.Round(
                frames * weights.Take(i + 1).Sum() / (double)total);
            var next = i == tokens.Length - 1 ? frames :
                Math.Clamp(proportionalEnd, position + 1, frames - remaining);
            result.Add(new CaptionWordTiming(tokens[i],
                position / (double)fps, next / (double)fps));
            position = next;
        }
        return result;
    }

    public static void SetCaptionBounds(EditorProject project, TimelineClip clip,
        double start, double end, bool snap)
    {
        if (!CaptionService.IsCaption(clip) || project.LockedTracks[clip.TrackIndex])
            throw new InvalidOperationException("Unlock and select a caption.");
        var fps = Math.Max(1, project.FrameRate);
        var frame = 1d / fps;
        if (!double.IsFinite(start) || !double.IsFinite(end) || start < 0 ||
            end > 24 * 3600 || end - start < frame * .5)
            throw new ArgumentException("Caption duration must be at least one frame.");
        if (snap)
        {
            start = Math.Round(start * fps) / fps;
            end = Math.Round(end * fps) / fps;
            end = Math.Max(start + frame, end);
        }
        var oldDuration = clip.Duration;
        var oldStart = clip.Start;
        // When dragging the start edge, move the word timestamps with
        // the media. The end edge only truncates words that exceed the clip.
        var delta = oldStart - start;
        var newDuration = end - start;
        var words = clip.CaptionWords.Select(w => w with
        {
            Start = Math.Clamp(w.Start + delta, 0, newDuration),
            End = Math.Clamp(w.End + delta, 0, newDuration)
        }).Where(w => w.End - w.Start >= frame - 1e-5).ToArray();
        clip.Start = start;
        clip.Duration = newDuration;
        clip.CaptionWords.Clear();
        if (CaptionWordTiming.Valid(words, newDuration))
            clip.CaptionWords.AddRange(words);
        clip.ClampTransitionsToDuration(newDuration);
    }

    public static (TimelineClip Left, TimelineClip Right) Split(
        EditorProject project, TimelineClip clip, double time)
    {
        var frame = 1d / project.FrameRate;
        if (!CaptionService.IsCaption(clip) || project.LockedTracks[clip.TrackIndex] ||
            time < clip.Start + frame || time > clip.Start + clip.Duration - frame)
            throw new InvalidOperationException("Split inside an unlocked caption, not at its edges.");
        var cut = Math.Round(time * project.FrameRate) / project.FrameRate;
        var offset = cut - clip.Start;
        var right = clip.Copy(cut, clip.Duration - offset, 0);
        right.CaptionWords.Clear();
        right.CaptionWords.AddRange(clip.CaptionWords
            .Where(w => w.End > offset + 1e-6)
            .Select(w => w with
            {
                Start = Math.Max(0, w.Start - offset),
                End = w.End - offset
            }));
        clip.CaptionWords.RemoveAll(w => w.Start >= offset - 1e-6);
        for (var i = 0; i < clip.CaptionWords.Count; i++)
            if (clip.CaptionWords[i].End > offset)
                clip.CaptionWords[i] = clip.CaptionWords[i] with { End = offset };
        clip.Duration = offset;
        clip.ClampTransitionsToDuration(offset);
        right.ClampTransitionsToDuration(right.Duration);
        project.Clips.Add(right);
        return (clip, right);
    }

    public static TimelineClip Merge(EditorProject project, TimelineClip first,
        TimelineClip second)
    {
        if (!CaptionService.IsCaption(first) || !CaptionService.IsCaption(second) ||
            first.TrackIndex != second.TrackIndex ||
            project.LockedTracks[first.TrackIndex])
            throw new InvalidOperationException("Select captions on the same unlocked track.");
        if (second.Start < first.Start) (first, second) = (second, first);
        var between = second.Start - (first.Start + first.Duration);
        if (between < -1d / project.FrameRate)
            throw new InvalidOperationException("Overlapping captions cannot be merged.");
        var text = first.Title!.Text.Trim() + " " + second.Title!.Text.Trim();
        if (text.Length > 800)
            throw new InvalidOperationException("The merged caption would exceed 800 characters.");
        var shift = second.Start - first.Start;
        var mergedWords = first.CaptionWords.Concat(second.CaptionWords.Select(w =>
            w with { Start = w.Start + shift, End = w.End + shift })).ToArray();
        var duration = second.Start + second.Duration - first.Start;
        first.Duration = duration;
        first.Title = first.Title with { Text = text, HighlightWordIndex = -1 };
        first.CaptionWords.Clear();
        if (CaptionWordTiming.Valid(mergedWords, duration))
            first.CaptionWords.AddRange(mergedWords);
        project.Clips.Remove(second);
        return first;
    }

    public static int GenerateWordHighlights(EditorProject project, TimelineClip clip,
        string highlightColor)
    {
        if (clip.Title is null || !CaptionService.IsCaption(clip) ||
            project.LockedTracks[clip.TrackIndex] ||
            !GraphicOverlayService.IsColor(highlightColor) ||
            !CaptionWordTiming.Valid(clip.CaptionWords, clip.Duration) ||
            clip.CaptionWords.Count < 2)
            throw new InvalidOperationException("Refine at least two valid words on an unlocked caption.");
        var words = clip.CaptionWords.ToArray();
        var plain = Regex.Matches(clip.Title.Text, @"\S+").Select(m => m.Value).ToArray();
        if (!plain.SequenceEqual(words.Select(w => w.Text), StringComparer.Ordinal))
            throw new InvalidOperationException(
                "Caption text changed. Rebuild word timings before generating highlights.");
        if (project.Clips.Count - 1 + words.Length > 256 ||
            CaptionService.Captions(project.ActiveSequence).Length - 1 +
                words.Length > CaptionService.MaximumCuesPerSequence)
            throw new InvalidOperationException(
                "Highlight segments exceed the 256-source or 180-caption rendering limit.");

        // Every segment displays the full caption with one highlighted word.
        // The final segment owns any trailing silence, the first any leading
        // silence. No extra source type or preview-only rendering path.
        var cutTimes = new double[words.Length + 1];
        cutTimes[0] = 0;
        for (var i = 1; i < words.Length; i++)
            cutTimes[i] = words[i].Start;
        cutTimes[^1] = clip.Duration;
        if (cutTimes.Zip(cutTimes.Skip(1)).Any(p =>
            p.Second - p.First < 1d / project.FrameRate - 1e-6))
            throw new InvalidOperationException("Word boundaries must be at least one frame apart.");
        var original = clip.Title;
        var group = Guid.NewGuid().ToString("N");
        var created = new List<TimelineClip>();
        for (var i = 0; i < words.Length; i++)
        {
            var segment = clip.Copy(clip.Start + cutTimes[i],
                cutTimes[i + 1] - cutTimes[i], 0);
            segment.Title = original with
            {
                HighlightWordIndex = i, HighlightColor = highlightColor
            };
            segment.CaptionWords.Clear();
            segment.CaptionGroupId = group;
            segment.VideoTransition = VideoTransitionKind.None;
            segment.VideoFadeIn = segment.VideoFadeOut = 0;
            created.Add(segment);
        }
        project.Clips.Remove(clip);
        foreach (var item in created) project.Clips.Add(item);
        return created.Count;
    }

    public static IReadOnlyList<Finding> Check(EditorProject project,
        double maxCharactersPerSecond = 20, int maxLineLength = 42)
    {
        var physical = CaptionService.Captions(project.ActiveSequence);
        var cues = CaptionService.LogicalCues(project.ActiveSequence);
        var result = new List<Finding>();
        var otherEnd = project.Clips.Where(c => !CaptionService.IsCaption(c))
            .Select(c => c.Start + c.Duration).DefaultIfEmpty(0).Max();
        var priorEnd = 0d;
        foreach (var cue in cues)
        {
            var clip = physical.First(c => Math.Abs(c.Start - cue.Start) < .0001 &&
                c.Title?.Text == cue.Text);
            var text = cue.Text.Replace("\r", "");
            var lines = text.Split('\n');
            void Report(string message, bool error = false) =>
                result.Add(new Finding(clip.Id, message, cue.Start, error));
            if (cue.Start < priorEnd - .001)
                Report("Overlaps previous caption", true);
            if (otherEnd > 0 &&
                cue.End > otherEnd + 1d / project.FrameRate)
                Report("Extends past the programme media", true);
            if (lines.Length > 2) Report("More than two text lines");
            if (lines.Any(l => l.Length > maxLineLength))
                Report($"Line longer than {maxLineLength} characters");
            var duration = cue.End - cue.Start;
            var cps = text.Count(ch => !char.IsWhiteSpace(ch)) /
                Math.Max(0.05, duration);
            if (cps > maxCharactersPerSecond)
                Report($"Reading speed {cps:0.#} cps exceeds {maxCharactersPerSecond:0.#}");
            if (duration < 0.8) Report("Duration under 0.8 seconds");
            if (duration > 7) Report("Duration over 7 seconds");
            if (text.Trim().Length == 0) Report("Empty caption", true);
            if (cue.Words is { } words && !CaptionWordTiming.Valid(words, duration))
                Report("Invalid word timing", true);
            priorEnd = Math.Max(priorEnd, cue.End);
        }
        return result;
    }
}
