using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// SRT cues are normal editable transparent title clips on a dedicated
/// video track; nested sequences, preview, export, undo and project storage
/// therefore use exactly the existing timeline infrastructure.
/// </summary>
internal sealed record CaptionCue(double Start, double End, string Text,
    IReadOnlyList<CaptionWordTiming>? Words = null,
    string? Speaker = null, TitleGraphic? Graphic = null);

internal static class CaptionService
{
    internal const string TrackName = "CC • Captions";
    internal const int MaximumCuesPerSequence = 180; // Leaves FFmpeg input headroom.
    private static readonly Regex TimeLine = new(
        @"^\s*(?<a>\d{1,3}:\d{2}:\d{2}[,.]\d{1,3})\s*-->\s*(?<b>\d{1,3}:\d{2}:\d{2}[,.]\d{1,3})(?:\s+.*)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static TitleGraphic DefaultGraphic(string text, CaptionStyle style)
    {
        var graphic = new TitleGraphic(Text: text, Layout: TitleLayout.Caption,
            FontSize: 54, Bold: true, OutlineWidth: 3,
            Color: "#FFFFFFFF", OutlineColor: "#EF000000",
            ShadowColor: "#B0000000", ShadowBlur: 2,
            PanelColor: "#B5101726");
        return ApplyStyle(graphic, style);
    }

    internal enum CaptionStyle
    {
        Classic, HighContrast, Neon, Documentary, Social, Broadcast
    }

    internal static TitleGraphic ApplyStyle(TitleGraphic graphic, CaptionStyle style) =>
        style switch
        {
            CaptionStyle.HighContrast => graphic with
            {
                Color = "#FFFFFFFF", OutlineWidth = 5,
                OutlineColor = "#FF000000", PanelColor = "#E0000000",
                ShadowColor = "#00000000"
            },
            CaptionStyle.Neon => graphic with
            {
                Color = "#FFECFFFF", OutlineColor = "#FF7535FF",
                OutlineWidth = 4, PanelColor = "#D0111837",
                ShadowColor = "#B000E5FF", ShadowBlur = 7
            },
            CaptionStyle.Documentary => graphic with
            {
                FontFamily = "Arial", FontSize = 45, Bold = false,
                Color = "#FFFFFFFF", OutlineWidth = 2,
                OutlineColor = "#FF000000", PanelColor = "#850C1524",
                ShadowColor = "#80000000", ShadowBlur = 1
            },
            CaptionStyle.Social => graphic with
            {
                FontFamily = "Arial", FontSize = 67, Bold = true,
                Color = "#FFFFFF72", OutlineWidth = 5,
                OutlineColor = "#FF111111", PanelColor = "#00000000",
                ShadowColor = "#FF000000", ShadowBlur = 3
            },
            CaptionStyle.Broadcast => graphic with
            {
                FontFamily = "Arial", FontSize = 50, Bold = true,
                Color = "#FFFFFFFF", OutlineWidth = 4,
                OutlineColor = "#FF152333", PanelColor = "#CF101A30",
                ShadowColor = "#00000000", ShadowBlur = 0
            },
            _ => graphic with
            {
                Color = "#FFFFFFFF", OutlineWidth = 3,
                OutlineColor = "#EF000000", PanelColor = "#B5101726",
                ShadowColor = "#B0000000", ShadowBlur = 2
            }
        };

    internal static bool IsCaption(TimelineClip clip) =>
        clip.Title is { Layout: TitleLayout.Caption };

    internal static TimelineClip[] Captions(EditorSequence sequence) =>
        sequence.Clips.Where(IsCaption).OrderBy(c => c.Start)
            .ThenBy(c => c.Id, StringComparer.Ordinal).ToArray();

    /// <summary>Logical subtitle cues. Karaoke-highlight slices are folded
    /// back into one cue on SRT/VTT/ASS export, so selecting a karaoke
    /// animation does not multiply the subtitle text in delivery.</summary>
    internal static IReadOnlyList<CaptionCue> LogicalCues(EditorSequence sequence)
    {
        var sorted = Captions(sequence);
        var results = new List<CaptionCue>();
        for (var i = 0; i < sorted.Length;)
        {
            var clip = sorted[i];
            var group = clip.CaptionGroupId;
            var finish = i + 1;
            if (group.Length > 0)
                while (finish < sorted.Length &&
                    sorted[finish].CaptionGroupId == group &&
                    sorted[finish].Title?.Text == clip.Title?.Text &&
                    sorted[finish].Start >= sorted[finish - 1].Start +
                        sorted[finish - 1].Duration - .04 &&
                    sorted[finish].Start <= sorted[finish - 1].Start +
                        sorted[finish - 1].Duration + .04)
                    finish++;

            if (finish > i + 1)
            {
                var fragments = sorted[i..finish];
                var text = clip.Title!.Text;
                var tokens = System.Text.RegularExpressions.Regex.Matches(
                    text, @"\S+").Select(m => m.Value).ToArray();
                var words = fragments
                    .Where(part => part.Title is { HighlightWordIndex: >= 0 } &&
                        part.Title.HighlightWordIndex < tokens.Length)
                    .Select(part => new CaptionWordTiming(
                        tokens[part.Title!.HighlightWordIndex],
                        part.Start - clip.Start,
                        part.Start + part.Duration - clip.Start)).ToArray();
                results.Add(new CaptionCue(clip.Start,
                    fragments[^1].Start + fragments[^1].Duration,
                    text, words, clip.CaptionSpeaker, clip.Title));
            }
            else
                results.Add(new CaptionCue(clip.Start,
                    clip.Start + clip.Duration, clip.Title!.Text,
                    clip.CaptionWords.ToArray(), clip.CaptionSpeaker, clip.Title));
            i = finish;
        }
        return results;
    }

    internal static IReadOnlyList<CaptionCue> ParseSrt(string source)
    {
        var result = new List<CaptionCue>();
        source = source.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
        foreach (var block in Regex.Split(source.Trim(), @"\n\s*\n"))
        {
            var lines = block.Split('\n');
            var index = Array.FindIndex(lines, line => TimeLine.IsMatch(line));
            if (index < 0) continue;
            var match = TimeLine.Match(lines[index]);
            if (!TryTimestamp(match.Groups["a"].Value, out var start) ||
                !TryTimestamp(match.Groups["b"].Value, out var end) ||
                end <= start || end > 24 * 3600)
                throw new InvalidDataException("Invalid SRT caption timestamps.");
            var text = string.Join("\n", lines.Skip(index + 1)).Trim();
            if (text.Length == 0) continue;
            if (text.Length > 800)
                throw new InvalidDataException("Caption text exceeds 800 characters.");
            result.Add(new CaptionCue(start, end, text));
            if (result.Count > 10000)
                throw new InvalidDataException("Caption file contains too many cues.");
        }
        if (result.Count == 0)
            throw new InvalidDataException("No timed SRT subtitles found.");
        return result.OrderBy(c => c.Start).ToArray();
    }

    private static bool TryTimestamp(string value, out double seconds)
    {
        seconds = 0;
        var match = Regex.Match(value,
            @"^(?<h>\d{1,3}):(?<m>\d{2}):(?<s>\d{2})[,.](?<ms>\d{1,3})$");
        if (!match.Success) return false;
        var hours = int.Parse(match.Groups["h"].Value, CultureInfo.InvariantCulture);
        var minutes = int.Parse(match.Groups["m"].Value, CultureInfo.InvariantCulture);
        var secs = int.Parse(match.Groups["s"].Value, CultureInfo.InvariantCulture);
        if (minutes >= 60 || secs >= 60) return false;
        var digits = match.Groups["ms"].Value;
        var millis = int.Parse(digits.PadRight(3, '0'), CultureInfo.InvariantCulture);
        seconds = hours * 3600d + minutes * 60 + secs + millis / 1000d;
        return true;
    }

    internal static string WriteSrt(IEnumerable<CaptionCue> cues)
    {
        var builder = new StringBuilder();
        var n = 0;
        foreach (var cue in cues.OrderBy(c => c.Start))
        {
            if (cue.End <= cue.Start || cue.Text.Length == 0) continue;
            builder.Append(++n).Append("\r\n")
                .Append(Stamp(cue.Start)).Append(" --> ")
                .Append(Stamp(cue.End)).Append("\r\n")
                .Append(cue.Text.Replace("\r", "").Trim())
                .Append("\r\n\r\n");
        }
        return builder.ToString();
    }

    private static string Stamp(double seconds)
    {
        var time = TimeSpan.FromMilliseconds(Math.Round(seconds * 1000));
        return $"{(int)time.TotalHours:00}:{time.Minutes:00}:" +
            $"{time.Seconds:00},{time.Milliseconds:000}";
    }

    internal static IReadOnlyList<TimelineClip> Import(EditorProject project,
        IReadOnlyList<CaptionCue> cues, double offset = 0,
        CaptionStyle style = CaptionStyle.Classic)
    {
        var sequence = project.ActiveSequence;
        if (cues.Count + Captions(sequence).Length > MaximumCuesPerSequence)
            throw new InvalidOperationException(
                $"Caption track supports up to {MaximumCuesPerSequence} cues. " +
                "Split longer films into nested sequences before importing.");
        if (!double.IsFinite(offset) || offset < 0)
            throw new ArgumentException("Invalid caption import offset.");
        // A subtitle is a normal FFmpeg graphic input. Preflight the entire
        // batch so import never partially mutates the timeline on failure.
        if (project.Clips.Count + cues.Count > 256)
            throw new InvalidOperationException(
                "This export engine supports at most 256 media/title inputs per " +
                "sequence. Reduce clips or split the video into nested sequences.");
        var fps = project.FrameRate;
        foreach (var cue in cues)
        {
            if (cue is null || !double.IsFinite(cue.Start) ||
                !double.IsFinite(cue.End) || cue.Start < 0 ||
                cue.End <= cue.Start || offset + cue.End > 24 * 3600 ||
                string.IsNullOrWhiteSpace(cue.Text) || cue.Text.Length > 800)
                throw new InvalidDataException("Invalid caption timing or text.");
            var start = Math.Round((offset + cue.Start) * fps) / fps;
            var end = Math.Max(start + 1d / fps,
                Math.Round((offset + cue.End) * fps) / fps);
            if (end > 24 * 3600)
                throw new InvalidDataException("Caption extends beyond 24 hours.");
        }
        var index = project.Tracks.FindIndex(t => t.Kind == TimelineTrackKind.Video &&
            t.Name == TrackName);
        if (index < 0)
        {
            if (project.Tracks.Count >= EditorProject.MaxTracks)
                throw new InvalidOperationException("No room for a caption track.");
            index = project.InsertTrack(TimelineTrackKind.Video, TrackName);
        }
        if (project.LockedTracks[index])
            throw new InvalidOperationException("Unlock the caption track first.");
        var added = new List<TimelineClip>();
        foreach (var cue in cues)
        {
            var start = Math.Max(0, Math.Round((offset + cue.Start) * fps) / fps);
            var end = Math.Round((offset + cue.End) * fps) / fps;
            if (end <= start) end = start + 1.0 / fps;
            if (end > 24 * 3600)
                throw new InvalidDataException("Caption extends beyond 24 hours.");
            var graphic = cue.Graphic is { Layout: TitleLayout.Caption } supplied
                ? supplied with { Text = cue.Text } : DefaultGraphic(cue.Text, style);
            GraphicOverlayService.Validate(graphic);
            var clip = project.AddTitle(graphic, index, start);
            clip.Duration = end - start;
            clip.CaptionPreset = (int)style;
            clip.CaptionSpeaker = (cue.Speaker ?? "").Trim()[..Math.Min(
                (cue.Speaker ?? "").Trim().Length, 64)];
            if (cue.Words is { Count: > 0 } words &&
                CaptionWordTiming.Valid(words, clip.Duration))
                clip.CaptionWords.AddRange(words);
            added.Add(clip);
        }
        return added;
    }
}
