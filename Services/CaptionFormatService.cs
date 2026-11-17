using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Safe, bounded text import/export of SRT, WebVTT and a useful
/// subset of ASS/SSA. All times are absolute sequence times. ASS overrides
/// are never evaluated as code; karaoke \k timings are retained for editing.</summary>
internal static class CaptionFormatService
{
    public enum Format { Srt, WebVtt, Ass }

    public static Format FromPath(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".srt" => Format.Srt,
            ".vtt" => Format.WebVtt,
            ".ass" or ".ssa" => Format.Ass,
            _ => throw new InvalidDataException("Select a .srt, .vtt, .ass or .ssa file.")
        };

    public static string Extension(Format type) => type switch
    {
        Format.Srt => ".srt", Format.WebVtt => ".vtt", _ => ".ass"
    };

    public static IReadOnlyList<CaptionCue> Parse(string text, Format format)
    {
        if (text.Length > 10 * 1024 * 1024)
            throw new InvalidDataException("Subtitle import cannot exceed 10 MiB.");
        var cues = format switch
        {
            Format.Srt => CaptionService.ParseSrt(text),
            Format.WebVtt => ParseVtt(text),
            Format.Ass => ParseAss(text),
            _ => throw new InvalidDataException("Unsupported subtitle format.")
        };
        if (cues.Count == 0)
            throw new InvalidDataException("No subtitle cues found.");
        if (cues.Count > CaptionService.MaximumCuesPerSequence)
            throw new InvalidDataException(
                $"Limit is {CaptionService.MaximumCuesPerSequence} cues per sequence.");
        return cues;
    }

    public static string Write(IEnumerable<CaptionCue> cues, Format format)
    {
        var ordered = cues.Where(c => c.End > c.Start &&
            !string.IsNullOrWhiteSpace(c.Text)).OrderBy(c => c.Start).ToArray();
        return format switch
        {
            Format.Srt => CaptionService.WriteSrt(ordered),
            Format.WebVtt => WriteVtt(ordered),
            Format.Ass => WriteAss(ordered),
            _ => throw new ArgumentException("Unsupported subtitle format.")
        };
    }

    private static double StampSeconds(string time)
    {
        var source = time.Trim().Replace(',', '.');
        var pieces = source.Split(':');
        if (pieces.Length is < 2 or > 3)
            throw new InvalidDataException("Invalid subtitle timestamp.");
        var h = pieces.Length == 3 ? int.Parse(pieces[0], CultureInfo.InvariantCulture) : 0;
        var m = int.Parse(pieces[^2], CultureInfo.InvariantCulture);
        var sec = double.Parse(pieces[^1], CultureInfo.InvariantCulture);
        if (h < 0 || m is < 0 or >= 60 || sec < 0 || sec >= 60)
            throw new InvalidDataException("Invalid subtitle timestamp components.");
        return h * 3600d + m * 60 + sec;
    }

    private static string Stamp(double seconds, bool ass = false)
    {
        var stamp = TimeSpan.FromMilliseconds(Math.Round(seconds * 1000));
        if (ass) return $"{(int)stamp.TotalHours}:{stamp.Minutes:00}:{stamp.Seconds:00}.{stamp.Milliseconds / 10:00}";
        return $"{(int)stamp.TotalHours:00}:{stamp.Minutes:00}:{stamp.Seconds:00}.{stamp.Milliseconds:000}";
    }

    private static void Guard(double start, double end, string text)
    {
        if (!double.IsFinite(start) || !double.IsFinite(end) || start < 0 ||
            end <= start || end > 24 * 3600 ||
            string.IsNullOrWhiteSpace(text) || text.Length > 800)
            throw new InvalidDataException("Invalid subtitle time range or text (maximum 800 characters).");
    }

    private static IReadOnlyList<CaptionCue> ParseVtt(string source)
    {
        source = source.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
        if (!source.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("WebVTT file must begin with WEBVTT.");
        var result = new List<CaptionCue>();
        foreach (var block in Regex.Split(source, @"\n\s*\n"))
        {
            var lines = block.Split('\n');
            if (lines.Length == 0 || lines[0].StartsWith("NOTE", StringComparison.Ordinal) ||
                lines[0].StartsWith("STYLE", StringComparison.Ordinal) ||
                lines[0].StartsWith("REGION", StringComparison.Ordinal))
                continue;
            var index = Array.FindIndex(lines, l => l.Contains("-->", StringComparison.Ordinal));
            if (index < 0) continue;
            var times = lines[index].Split("-->", 2, StringSplitOptions.TrimEntries);
            var endPart = times[1].Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            var start = StampSeconds(times[0]);
            var end = StampSeconds(endPart);
            var raw = string.Join("\n", lines.Skip(index + 1)).Trim();
            if (raw.Length == 0) continue;
            var speaker = Regex.Match(raw, @"<v\s+([^>]{1,64})>",
                RegexOptions.IgnoreCase).Groups[1].Value.Trim();
            // Never import HTML/XML markup as title drawing or code.
            var plain = Regex.Replace(raw, @"<[^>]*>", "").Replace("&amp;", "&")
                .Replace("&lt;", "<").Replace("&gt;", ">");
            Guard(start, end, plain);
            result.Add(new CaptionCue(start, end, plain, Speaker: speaker));
        }
        return result.OrderBy(c => c.Start).ToArray();
    }

    private static string WriteVtt(IEnumerable<CaptionCue> cues)
    {
        var output = new StringBuilder("WEBVTT\r\n\r\n");
        var i = 0;
        foreach (var cue in cues)
        {
            output.Append(++i).Append("\r\n")
                .Append(Stamp(cue.Start)).Append(" --> ")
                .Append(Stamp(cue.End)).Append("\r\n");
            if (!string.IsNullOrEmpty(cue.Speaker))
                output.Append("<v ").Append(cue.Speaker.Replace(">", ""))
                    .Append('>');
            output.Append(cue.Text.Replace("\r", "").Replace("&", "&amp;")
                .Replace("<", "&lt;").Replace(">", "&gt;"))
                .Append("\r\n\r\n");
        }
        return output.ToString();
    }

    private static IReadOnlyList<CaptionCue> ParseAss(string text)
    {
        var cues = new List<CaptionCue>();
        var styles = new Dictionary<string, TitleGraphic>(
            StringComparer.OrdinalIgnoreCase);
        var eventSection = false;
        var styleSection = false;
        string[] styleColumns = { "Name", "Fontname", "Fontsize",
            "PrimaryColour", "SecondaryColour", "OutlineColour", "BackColour",
            "Bold", "Italic", "Underline", "StrikeOut", "ScaleX", "ScaleY",
            "Spacing", "Angle", "BorderStyle", "Outline", "Shadow",
            "Alignment", "MarginL", "MarginR", "MarginV", "Encoding" };
        string[] columns = { "Layer", "Start", "End", "Style", "Name",
            "MarginL", "MarginR", "MarginV", "Effect", "Text" };
        foreach (var raw in text.TrimStart('\uFEFF')
            .Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("[", StringComparison.Ordinal))
            {
                eventSection = line.Equals("[Events]", StringComparison.OrdinalIgnoreCase);
                styleSection = line.Equals("[V4+ Styles]", StringComparison.OrdinalIgnoreCase) ||
                    line.Equals("[V4 Styles]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (styleSection)
            {
                if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
                {
                    styleColumns = line[7..].Split(',').Select(c => c.Trim()).ToArray();
                    continue;
                }
                if (!line.StartsWith("Style:", StringComparison.OrdinalIgnoreCase))
                    continue;
                var values = line[6..].Split(',', styleColumns.Length);
                if (values.Length != styleColumns.Length) continue;
                string Value(string key)
                {
                    var index = Array.FindIndex(styleColumns, c =>
                        c.Equals(key, StringComparison.OrdinalIgnoreCase));
                    return index < 0 ? "" : values[index].Trim();
                }
                var name = Value("Name");
                if (name.Length == 0 || name.Length > 128) continue;
                var font = Value("Fontname");
                var standard = CaptionService.DefaultGraphic(" ", CaptionService.CaptionStyle.Classic);
                double Float(string key, double fallback, double min, double max) =>
                    double.TryParse(Value(key), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var n) &&
                    double.IsFinite(n) ? Math.Clamp(n, min, max) : fallback;
                var alignment = Value("Alignment") switch
                {
                    "1" or "4" or "7" => TitleTextAlignment.Left,
                    "3" or "6" or "9" => TitleTextAlignment.Right,
                    _ => TitleTextAlignment.Center
                };
                var styleGraphic = standard with
                {
                    FontFamily = font.Length is >= 1 and <= 128 ? font : "Arial",
                    FontSize = Float("Fontsize", 54, 18, 240),
                    Color = FromAssColor(Value("PrimaryColour"), standard.Color),
                    OutlineColor = FromAssColor(Value("OutlineColour"), standard.OutlineColor),
                    PanelColor = FromAssColor(Value("BackColour"), standard.PanelColor),
                    Bold = Value("Bold") != "0",
                    Italic = Value("Italic") == "-1",
                    OutlineWidth = Float("Outline", 3, 0, 24),
                    Tracking = Float("Spacing", 0, -5, 30),
                    Alignment = alignment
                };
                styles[name] = styleGraphic;
                continue;
            }
            if (!eventSection) continue;
            if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
            {
                columns = line[7..].Split(',').Select(c => c.Trim()).ToArray();
                continue;
            }
            if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
                continue;
            var fields = line[9..].Split(',', columns.Length);
            if (fields.Length != columns.Length)
                throw new InvalidDataException("Incomplete ASS Dialogue line.");
            string Field(string name)
            {
                var index = Array.FindIndex(columns, c =>
                    c.Equals(name, StringComparison.OrdinalIgnoreCase));
                return index < 0 ? "" : fields[index].Trim();
            }
            var start = StampSeconds(Field("Start"));
            var end = StampSeconds(Field("End"));
            var rawText = Field("Text");
            var words = ParseKaraoke(rawText, end - start);
            var plain = Regex.Replace(rawText, @"\{[^}]*\}", "")
                .Replace(@"\N", "\n").Replace(@"\n", "\n")
                .Replace(@"\h", " ").Trim();
            Guard(start, end, plain);
            var styleName = Field("Style");
            styles.TryGetValue(styleName, out var graphic);
            cues.Add(new CaptionCue(start, end, plain, words, Field("Name"),
                graphic is null ? null : graphic with { Text = plain }));
        }
        return cues.OrderBy(c => c.Start).ToArray();
    }

    private static IReadOnlyList<CaptionWordTiming>? ParseKaraoke(
        string text, double duration)
    {
        var tags = Regex.Matches(text, @"\{\\k[fFoO]?(\d{1,5})\}");
        if (tags.Count == 0) return null;
        var words = new List<CaptionWordTiming>();
        var at = 0d;
        for (var i = 0; i < tags.Count; i++)
        {
            var match = tags[i];
            var length = int.Parse(match.Groups[1].Value,
                CultureInfo.InvariantCulture) / 100d;
            var from = match.Index + match.Length;
            var to = i + 1 < tags.Count ? tags[i + 1].Index : text.Length;
            var chunk = Regex.Replace(text[from..to], @"\{[^}]*\}", "")
                .Replace(@"\N", " ").Trim();
            var tokens = Regex.Matches(chunk, @"\S+").Select(t => t.Value).ToArray();
            if (tokens.Length == 0) { at += length; continue; }
            for (var n = 0; n < tokens.Length; n++)
                words.Add(new CaptionWordTiming(tokens[n],
                    at + length * n / tokens.Length,
                    at + length * (n + 1) / tokens.Length));
            at += length;
        }
        return CaptionWordTiming.Valid(words, duration) ? words : null;
    }

    private static string FromAssColor(string source, string fallback)
    {
        var value = source.Trim().Trim('&').TrimStart('&');
        if (value.StartsWith("H", StringComparison.OrdinalIgnoreCase))
            value = value[1..];
        if (value.Length is < 6 or > 8 ||
            !value.All(char.IsAsciiHexDigit))
            return fallback;
        value = value.PadLeft(8, '0');
        var alpha = 255 - Convert.ToInt32(value[..2], 16);
        return $"#{alpha:X2}{value[6..8]}{value[4..6]}{value[2..4]}";
    }

    private static string AssColor(string html)
    {
        var color = html.TrimStart('#');
        if (color.Length == 6) color = "FF" + color;
        if (color.Length != 8) return "&H00FFFFFF";
        // ASS uses AABBGGRR, with alpha inverted relative to ARGB.
        var alpha = 255 - Convert.ToInt32(color[..2], 16);
        return $"&H{alpha:X2}{color[6..8]}{color[4..6]}{color[2..4]}";
    }

    private static string WriteAss(IReadOnlyList<CaptionCue> cues)
    {
        var output = new StringBuilder(
            "[Script Info]\r\nScriptType: v4.00+\r\nPlayResX: 1920\r\nPlayResY: 1080\r\n" +
            "WrapStyle: 0\r\n\r\n[V4+ Styles]\r\n" +
            "Format: Name,Fontname,Fontsize,PrimaryColour,SecondaryColour,OutlineColour,BackColour,Bold,Italic," +
            "Underline,StrikeOut,ScaleX,ScaleY,Spacing,Angle,BorderStyle,Outline,Shadow,Alignment,MarginL,MarginR,MarginV,Encoding\r\n");
        for (var i = 0; i < cues.Count; i++)
        {
            var g = cues[i].Graphic ?? CaptionService.DefaultGraphic(
                cues[i].Text, CaptionService.CaptionStyle.Classic);
            var font = g.FontFamily.Replace(",", " ").Replace("\r", " ").Replace("\n", " ");
            output.Append("Style: CV").Append(i).Append(',')
                .Append(font).Append(',')
                .Append(g.FontSize.ToString("0.#", CultureInfo.InvariantCulture))
                .Append(',').Append(AssColor(g.Color)).Append(",&H00FFFFFF,")
                .Append(AssColor(g.OutlineColor)).Append(',')
                .Append(AssColor(g.PanelColor)).Append(',')
                .Append(g.Bold ? "-1" : "0").Append(',')
                .Append(g.Italic ? "-1" : "0")
                .Append(",0,0,100,100,")
                .Append(g.Tracking.ToString("0.#", CultureInfo.InvariantCulture))
                .Append(",0,1,")
                .Append(g.OutlineWidth.ToString("0.#", CultureInfo.InvariantCulture))
                .Append(",1,")
                .Append(g.Alignment switch
                {
                    TitleTextAlignment.Left => "1",
                    TitleTextAlignment.Right => "3", _ => "2"
                }).Append(",110,110,60,1\r\n");
        }
        output.Append("\r\n[Events]\r\n")
            .Append("Format: Layer,Start,End,Style,Name,MarginL,MarginR,MarginV,Effect,Text\r\n");
        for (var i = 0; i < cues.Count; i++)
        {
            var cue = cues[i];
            var text = cue.Text.Replace("\r", "").Replace("\n", @"\N")
                .Replace("{", "").Replace("}", "");
            if (cue.Words is { Count: > 0 } words &&
                CaptionWordTiming.Valid(words, cue.End - cue.Start))
            {
                // Karaoke centisecond duration comes from verified manual
                // word timings; start gaps are assigned to the next word.
                var builder = new StringBuilder();
                var previous = 0d;
                foreach (var w in words)
                {
                    var centiseconds = Math.Max(1,
                        (int)Math.Round((w.End - previous) * 100));
                    builder.Append(@"{\k").Append(centiseconds).Append('}')
                        .Append(w.Text.Replace("{", "").Replace("}", ""))
                        .Append(' ');
                    previous = w.End;
                }
                text = builder.ToString().TrimEnd();
            }
            output.Append("Dialogue: 0,").Append(Stamp(cue.Start, true))
                .Append(',').Append(Stamp(cue.End, true))
                .Append(",CV").Append(i).Append(',')
                .Append((cue.Speaker ?? "").Replace(",", " ").Replace("\n", " "))
                .Append(",,0,0,0,,").Append(text).Append("\r\n");
        }
        return output.ToString();
    }
}
