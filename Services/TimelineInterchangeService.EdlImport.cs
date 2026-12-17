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
        public required string Number { get; init; }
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
        /// <summary>Zero-length "from" half of a CMX dissolve/wipe pair.</summary>
        public bool ZeroLength { get; init; }
        /// <summary>The zero-length outgoing event paired with this one.</summary>
        public EdlEntry? Outgoing { get; set; }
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
        SequenceFrameRate? declaredRate = null;
        foreach (var line in lines)
        {
            if (line.StartsWith("TITLE:", StringComparison.OrdinalIgnoreCase))
            {
                name = line["TITLE:".Length..].Trim();
                if (name.Length == 0) name = "Imported EDL";
            }
            if (line.StartsWith("* CRYPTICVIDEO RATE:", StringComparison.OrdinalIgnoreCase))
            {
                var parts = line["* CRYPTICVIDEO RATE:".Length..].Trim().Split('/');
                if (parts.Length == 2 && int.TryParse(parts[0], out var n) && int.TryParse(parts[1], out var d) && d > 0)
                {
                    var exact = new SequenceFrameRate(n, d);
                    if (exact.IsValid) declaredRate = exact;
                }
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
        rate = declaredRate ?? rate;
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
        if (declaredRate is null && (!sawFcm || !drop))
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
                    comment.StartsWith("FROM FILE:", StringComparison.OrdinalIgnoreCase) ||
                    comment.StartsWith("TO FILE:", StringComparison.OrdinalIgnoreCase))
                {
                    var colon = comment.IndexOf(':');
                    var rawPath = comment[(colon + 1)..].Trim();
                    var owner = comment.StartsWith("FROM FILE:", StringComparison.OrdinalIgnoreCase)
                        ? current.Outgoing ?? current : current;
                    owner.Path = LocalPathFromUrl(rawPath, baseDirectory);
                }
                else if (comment.StartsWith("FROM CLIP NAME:", StringComparison.OrdinalIgnoreCase))
                {
                    // After a dissolve pair, FROM names the outgoing clip.
                    (current.Outgoing ?? current).Name =
                        comment["FROM CLIP NAME:".Length..].Trim();
                }
                else if (comment.StartsWith("TO CLIP NAME:", StringComparison.OrdinalIgnoreCase))
                {
                    current.Name = comment["TO CLIP NAME:".Length..].Trim();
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
                recordOut < recordIn || recordIn > 24L * 3600 * rate.Value ||
                recordOut > 24L * 3600 * rate.Value)
            {
                bad++;
                current = null;
                continue;
            }
            var transition = match.Groups["transition"].Value.ToUpperInvariant();
            // A CMX dissolve or wipe is written as a zero-length cut event
            // (the outgoing source) followed by the D/W event with the same
            // number. Only a cut may be zero-length.
            var zeroLength = recordOut == recordIn;
            if (zeroLength && transition != "C")
            {
                bad++;
                current = null;
                continue;
            }
            var frames = match.Groups["length"].Success &&
                int.TryParse(match.Groups["length"].Value,
                    NumberStyles.None, CultureInfo.InvariantCulture, out var length)
                    ? length : 0;
            var number = match.Groups["number"].Value;
            var outgoing = !zeroLength && entries.Count > 0 &&
                entries[^1] is { ZeroLength: true, Outgoing: null } previous &&
                previous.Number == number && transition != "C"
                ? entries[^1] : null;
            current = new EdlEntry
            {
                Number = number,
                ZeroLength = zeroLength,
                Outgoing = outgoing,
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
        var paired = new HashSet<EdlEntry>(entries.Where(e => e.Outgoing is not null)
            .Select(e => e.Outgoing!));
        bad += entries.Count(e => e.ZeroLength && !paired.Contains(e));
        var origin = entries.Min(e => e.RecordIn);
        var video = new TrackPlan { Name = "V1 · CMX3600" };
        var audio = new TrackPlan { Name = "A1 · CMX3600" };
        var audio2 = new TrackPlan { Name = "A2 · CMX3600" };
        string? EntryPath(EdlEntry entry) =>
            entry.Path ?? (baseDirectory is not null &&
                (Path.HasExtension(entry.Name) || entry.Name.Contains('/') ||
                 entry.Name.Contains('\\'))
                ? LocalPathFromUrl(entry.Name, baseDirectory) : null);
        // Index exact unity-speed source endpoints and audio event geometry.
        // A record cut alone is not evidence of the outgoing recording.
        var endpoints = new Dictionary<(TrackPlan Track, string Path, long RecordEnd, long SourceEnd), HashSet<int>>();
        var audioEvents = new Dictionary<(string Path, long Start, long Source, long Duration), int>();
        string Identity(string path) => path.ToUpperInvariant();
        long Frame(double seconds) => SequenceTimecode.FrameAt(seconds, rate);
        (string Path, long Start, long Source, long Duration) AudioKey(ItemPlan item) =>
            (Identity(item.MediaPath!), Frame(item.Start), Frame(item.SourceStart), Frame(item.Duration));
        bool Indexable(ItemPlan item) => item.MediaPath is not null && !item.Freeze && Math.Abs(item.Speed - 1) < 1e-9;
        (TrackPlan Track, string Path, long RecordEnd, long SourceEnd) Endpoint(TrackPlan track, ItemPlan item) =>
            (track, Identity(item.MediaPath!), Frame(item.Start + item.Duration), Frame(item.SourceStart + item.Duration));
        void Index(TrackPlan track, int index)
        {
            var item = track.Items[index];
            if (ReferenceEquals(track, audio))
            {
                var audioKey = AudioKey(item);
                audioEvents[audioKey] = audioEvents.GetValueOrDefault(audioKey) + 1;
            }
            if (!Indexable(item)) return;
            var key = Endpoint(track, item);
            if (!endpoints.TryGetValue(key, out var indices)) endpoints.Add(key, indices = new());
            indices.Add(index);
        }
        void Append(TrackPlan track, ItemPlan item)
        {
            track.Items.Add(item);
            Index(track, track.Items.Count - 1);
        }
        foreach (var entry in entries)
        {
            if (entry.ZeroLength) continue;
            var videoEvent = entry.Channel is "V" or "B" or "V/A" or "AA/V";
            // A, A1 and AA (a stereo pair) share A1; A2 is its own track.
            var audioEvent = entry.Channel is "A" or "A1" or "A2" or
                "AA" or "B" or "V/A" or "AA/V";
            if (!videoEvent && !audioEvent) { ignored++; continue; }
            var path = EntryPath(entry);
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
                (speed < 0 ? Math.Min(entry.SourceIn, entry.SourceOut) : entry.SourceIn) / rate.Value, path, null, speed, freeze,
                null, null, UnresolvedTimecode: true);
            var audioTrack = entry.Channel == "A2" ? audio2 : audio;
            // A separate A2 event that repeats an A1 event exactly is the
            // second channel of the same source; one clip already plays it.
            if (audioEvent && entry.Channel == "A2" && audioEvents.ContainsKey(AudioKey(baseItem)))
                audioEvent = false;
            if (videoEvent)
                AddWithOutgoing(video, baseItem with
                {
                    VideoTransition = fade > 0 ?
                        VideoTransitionKind.Dissolve : VideoTransitionKind.None,
                    VideoFadeIn = fade,
                    SuppressEmbeddedAudio = true
                });
            if (audioEvent)
                AddWithOutgoing(audioTrack, baseItem with
                {
                    AudioTransition = fade > 0 ?
                        AudioTransitionKind.Crossfade : AudioTransitionKind.None,
                    AudioFadeIn = fade
                });

            // The outgoing side of a dissolve keeps playing for the
            // transition length past the cut: extend the clip that ends at
            // the cut into its handle, or place the outgoing source there.
            void AddWithOutgoing(TrackPlan track, ItemPlan incoming)
            {
                if (entry.Outgoing is { } from && fade > 0)
                {
                    var fromPath = EntryPath(from);
                    bool valid = fromPath is not null && from.RecordIn == entry.RecordIn &&
                        from.SourceIn >= 0 && from.SourceOut >= from.SourceIn &&
                        (from.SourceOut == from.SourceIn || from.SourceOut - from.SourceIn >= Frame(fade)) &&
                        (!from.M2FramesPerSecond.HasValue ||
                         Math.Abs(from.M2FramesPerSecond.Value / rate.Value - 1) < 1e-9);
                    if (valid)
                    {
                        var key = (track, Identity(fromPath!), Frame(start), from.SourceIn);
                        if (endpoints.TryGetValue(key, out var indices) && indices.Count == 1)
                        {
                            int previous = indices.Single();
                            indices.Remove(previous);
                            if (indices.Count == 0) endpoints.Remove(key);
                            if (ReferenceEquals(track, audio))
                            {
                                var oldKey = AudioKey(track.Items[previous]);
                                if (audioEvents[oldKey] == 1) audioEvents.Remove(oldKey);
                                else audioEvents[oldKey]--;
                            }
                            track.Items[previous] = track.Items[previous] with
                            {
                                Duration = track.Items[previous].Duration + fade,
                                RequireFullSourceRange = true
                            };
                            Index(track, previous);
                        }
                        else
                        {
                            // The explicit outgoing source is authoritative.
                            // A different preceding cut is left untouched.
                            Append(track, new ItemPlan(from.Name, start, fade,
                                from.SourceIn / rate.Value, fromPath, null, 1, false,
                                null, null, SuppressEmbeddedAudio: ReferenceEquals(track, video) ? true : null,
                                UnresolvedTimecode: true, RequireFullSourceRange: true));
                            warnings.Add("Dissolve " + entry.Number + " used its explicit outgoing source rather than extending an unmatched preceding clip.");
                        }
                    }
                    else
                    {
                        warnings.Add("Dissolve " + entry.Number + " has an unresolved or incompatible outgoing handle; retained the incoming cut without the transition.");
                        incoming = incoming with { VideoTransition = VideoTransitionKind.None, VideoFadeIn = 0,
                            AudioTransition = AudioTransitionKind.None, AudioFadeIn = 0 };
                    }
                }
                Append(track, incoming);
            }
        }
        foreach (var track in new[] { video, audio, audio2 })
            track.Duration = track.Items.Select(x => x.Start + x.Duration)
                .DefaultIfEmpty(0).Max();
        if (ignored > 0)
            warnings.Add($"{ignored} event(s) without usable SOURCE FILE/" +
                "FROM FILE paths were omitted; reel names alone are not file paths.");
        if (bad > 0)
            warnings.Add($"{bad} event(s) had unsupported or invalid CMX timecode/syntax.");
        var stack = new StackPlan { Name = name };
        if (video.Items.Count > 0) stack.Video.Add(video);
        if (audio.Items.Count > 0) stack.Audio.Add(audio);
        if (audio2.Items.Count > 0) stack.Audio.Add(audio2);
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
