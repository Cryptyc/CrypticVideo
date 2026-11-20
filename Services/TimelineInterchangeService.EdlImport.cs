using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Conservative CMX3600 EDL parser. A reel name alone is not a media path:
/// filenames come from SOURCE FILE/FROM FILE comments, or a relative
/// filename in FROM CLIP NAME. Missing paths are reported, not fabricated.
/// </summary>
internal static partial class TimelineInterchangeService
{
    private const string EdlTc = @"\d{2,4}:\d{2}:\d{2}[:;]\d{2}";
    private static readonly Regex EdlEvent = new(
        @"^\s*(?<number>\d{3,4})\s+(?<reel>\S+)\s+" +
        @"(?<channel>V|A\d?|AA|B|AA/V|V/A)\s+" +
        @"(?<transition>C|D|W\d{3})(?:\s+(?<length>\d{1,4}))?\s+" +
        $@"(?<sourceIn>{EdlTc})\s+(?<sourceOut>{EdlTc})\s+" +
        $@"(?<recordIn>{EdlTc})\s+(?<recordOut>{EdlTc})\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant |
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    private sealed class EdlEntry
    {
        public required string Name { get; set; }
        public string? Path { get; set; }
        public required string Channel { get; init; }
        public required string Transition { get; init; }
        public required int TransitionFrames { get; init; }
        public required long SourceIn { get; init; }
        public required long SourceOut { get; init; }
        public required long RecordIn { get; init; }
        public required long RecordOut { get; init; }
        public double? M2FramesPerSecond { get; set; }
    }

    public static ImportPlan ParseEdl(string content, string? baseDirectory,
        SequenceSettings fallback)
    {
        if (Encoding.UTF8.GetByteCount(content) > MaxImportBytes)
            throw new InvalidDataException("CMX3600 EDL exceeds the 64 MB limit.");
        var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        if (lines.Length > 500000)
            throw new InvalidDataException("CMX3600 EDL contains too many lines.");
        var name = "Imported EDL";
        var drop = false;
        var rate = fallback.FrameRate;
        var sawFcm = false;
        foreach (var line in lines)
        {
            if (line.StartsWith("TITLE:", StringComparison.OrdinalIgnoreCase))
            {
                name = line["TITLE:".Length..].Trim();
                if (name.Length == 0) name = "Imported EDL";
            }
            if (line.StartsWith("FCM:", StringComparison.OrdinalIgnoreCase))
            {
                sawFcm = true;
                drop = line.Contains("DROP FRAME", StringComparison.OrdinalIgnoreCase) &&
                    !line.Contains("NON-DROP", StringComparison.OrdinalIgnoreCase);
            }
        }
        // FCM describes the counter convention, not its exact rational fps.
        // A DF 30/60-base EDL maps to the appropriate NTSC rate; for
        // non-DF EDLs use the current editor sequence's configured rate.
        if (drop && !rate.SupportsDropFrame)
        {
            if (rate.TimecodeBase == 30) rate = SequenceFrameRate.Fps29_97;
            else if (rate.TimecodeBase == 60) rate = SequenceFrameRate.Fps59_94;
        }
        var settings = fallback with
        {
            FrameRate = rate, DropFrame = drop && rate.SupportsDropFrame
        };
        var entries = new List<EdlEntry>();
        var warnings = new List<string>();
        if (!sawFcm || !drop)
            warnings.Add("CMX3600 does not specify an exact frame rate: " +
                "the active sequence frame rate was used.");
        if (drop && !rate.SupportsDropFrame)
            warnings.Add("The EDL requests drop-frame timecode, but the active " +
                "sequence rate does not support it; record frames were parsed as NDF.");
        int ignored = 0;
        int bad = 0;
        EdlEntry? current = null;

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.Length > 8192)
            {
                bad++;
                continue;
            }
            if (line.StartsWith("*", StringComparison.Ordinal))
            {
                if (current is null) continue;
                var comment = line[1..].TrimStart();
                if (comment.StartsWith("SOURCE FILE:", StringComparison.OrdinalIgnoreCase) ||
                    comment.StartsWith("FROM FILE:", StringComparison.OrdinalIgnoreCase))
                {
                    var colon = comment.IndexOf(':');
                    var rawPath = comment[(colon + 1)..].Trim();
                    current.Path = LocalPathFromUrl(rawPath, baseDirectory);
                }
                else if (comment.StartsWith("FROM CLIP NAME:", StringComparison.OrdinalIgnoreCase))
                {
                    current.Name = comment["FROM CLIP NAME:".Length..].Trim();
                }
                continue;
            }
            if (line.StartsWith("M2 ", StringComparison.OrdinalIgnoreCase) &&
                current is not null)
            {
                var fields = Regex.Split(line, @"\s+");
                if (fields.Length >= 3 &&
                    double.TryParse(fields[2], NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var speed) &&
                    double.IsFinite(speed))
                    current.M2FramesPerSecond = speed;
                continue;
            }
            var match = EdlEvent.Match(line);
            if (!match.Success)
            {
                if (char.IsDigit(line[0])) bad++;
                continue;
            }
            if (entries.Count >= 100000)
                throw new InvalidDataException(
                    "CMX3600 EDL contains more than 100,000 edit events.");
            bool Parse(string field, out long value) =>
                SequenceTimecode.TryParseFrame(match.Groups[field].Value,
                    settings, out value);
            if (!Parse("sourceIn", out var sourceIn) ||
                !Parse("sourceOut", out var sourceOut) ||
                !Parse("recordIn", out var recordIn) ||
                !Parse("recordOut", out var recordOut) ||
                recordOut <= recordIn || recordIn > 24L * 3600 * rate.Value ||
                recordOut > 24L * 3600 * rate.Value)
            {
                bad++;
                current = null;
                continue;
            }
            var transition = match.Groups["transition"].Value.ToUpperInvariant();
            var frames = match.Groups["length"].Success &&
                int.TryParse(match.Groups["length"].Value,
                    NumberStyles.None, CultureInfo.InvariantCulture, out var length)
                    ? length : 0;
            current = new EdlEntry
            {
                Name = match.Groups["reel"].Value,
                Channel = match.Groups["channel"].Value.ToUpperInvariant(),
                Transition = transition,
                TransitionFrames = frames,
                SourceIn = sourceIn, SourceOut = sourceOut,
                RecordIn = recordIn, RecordOut = recordOut
            };
            entries.Add(current);
        }
        if (entries.Count == 0)
            throw new InvalidDataException("No readable CMX3600 edit events were found.");
        var origin = entries.Min(e => e.RecordIn);
        var video = new TrackPlan { Name = "V1 · CMX3600" };
        var audio = new TrackPlan { Name = "A1 · CMX3600" };
        foreach (var entry in entries)
        {
            var videoEvent = entry.Channel is "V" or "B" or "V/A" or "AA/V";
            var audioEvent = entry.Channel is "A" or "A1" or "A2" or
                "AA" or "B" or "V/A" or "AA/V";
            if (!videoEvent && !audioEvent) { ignored++; continue; }
            var path = entry.Path;
            if (path is null && baseDirectory is not null &&
                (Path.HasExtension(entry.Name) || entry.Name.Contains('/') ||
                 entry.Name.Contains('\\')))
                path = LocalPathFromUrl(entry.Name, baseDirectory);
            if (path is null)
            {
                ignored++;
                continue;
            }
            var frames = entry.RecordOut - entry.RecordIn;
            var duration = frames / rate.Value;
            var speed = entry.M2FramesPerSecond.HasValue
                ? entry.M2FramesPerSecond.Value / rate.Value
                : (entry.SourceOut - entry.SourceIn) / (double)frames;
            var freeze = Math.Abs(speed) < 1e-9;
            if (Math.Abs(speed) > 1000 || !double.IsFinite(speed))
            {
                ignored++;
                continue;
            }
            var dissolve = entry.Transition == "D" &&
                entry.TransitionFrames > 0;
            if (entry.Transition.StartsWith("W", StringComparison.Ordinal))
                warnings.Add("Wipe edit " + entry.Name +
                    " retained its timing but the wipe needs manual recreation.");
            var fade = dissolve
                ? Math.Min(duration, entry.TransitionFrames / rate.Value) : 0;
            var start = (entry.RecordIn - origin) / rate.Value;
            var baseItem = new ItemPlan(entry.Name, start, duration,
                entry.SourceIn / rate.Value, path, null, speed, freeze,
                null, null);
            if (videoEvent)
                video.Items.Add(baseItem with
                {
                    VideoTransition = fade > 0 ?
                        VideoTransitionKind.Dissolve : VideoTransitionKind.None,
                    VideoFadeIn = fade
                });
            if (audioEvent)
                audio.Items.Add(baseItem with
                {
                    AudioTransition = fade > 0 ?
                        AudioTransitionKind.Crossfade : AudioTransitionKind.None,
                    AudioFadeIn = fade
                });
        }
        video.Duration = video.Items.Select(x => x.Start + x.Duration)
            .DefaultIfEmpty(0).Max();
        audio.Duration = audio.Items.Select(x => x.Start + x.Duration)
            .DefaultIfEmpty(0).Max();
        if (ignored > 0)
            warnings.Add($"{ignored} event(s) without usable SOURCE FILE/" +
                "FROM FILE paths were omitted; reel names alone are not file paths.");
        if (bad > 0)
            warnings.Add($"{bad} event(s) had unsupported or invalid CMX timecode/syntax.");
        var stack = new StackPlan { Name = name };
        if (video.Items.Count > 0) stack.Video.Add(video);
        if (audio.Items.Count > 0) stack.Audio.Add(audio);
        if (stack.Video.Count + stack.Audio.Count == 0)
            throw new InvalidDataException(
                "No EDL events could be mapped to a local media path. " +
                "Add '* SOURCE FILE: <path>' comments or use OTIO/XML.");
        var plan = new ImportPlan
        {
            Name = name, FrameRate = rate, DropFrame = settings.UsesDropFrame,
            Root = stack
        };
        plan.Warnings.AddRange(warnings);
        return plan;
    }
}
