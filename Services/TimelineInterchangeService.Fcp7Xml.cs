using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Final Cut Pro 7 XML Interchange Format (xmeml version 5). This is NOT the
/// unrelated modern FCPXML/Final Cut Pro X format. Supports native media
/// clipitems, separate video/audio tracks, source ranges, markers and
/// cross-dissolve transitionitems. Effect loss is explicitly reported.
/// </summary>
internal static partial class TimelineInterchangeService
{
    public static InterchangeExport ExportFcp7Xml(
        EditorProject project, EditorSequence sequence)
    {
        ValidateExportSourceOrigins(project, sequence);
        var warnings = new Warnings();
        var rate = sequence.Settings.FrameRate;
        var media = project.Media.GroupBy(m => m.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        int Frames(double seconds) => checked((int)Math.Min(int.MaxValue,
            SequenceTimecode.FrameAt(seconds, rate)));
        string Number(int frames) => frames.ToString(CultureInfo.InvariantCulture);
        XElement Rate() => new("rate",
            new XElement("timebase", rate.TimecodeBase),
            new XElement("ntsc", rate.Denominator == 1001 ? "TRUE" : "FALSE"));
        var events = 0;
        var fileNumber = 0;
        var referencedFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        var definedFiles = new HashSet<string>(StringComparer.Ordinal);
        var videos = new XElement("video",
            new XElement("format", new XElement("samplecharacteristics",
                new XElement("width", sequence.Settings.Width),
                new XElement("height", sequence.Settings.Height))));
        var audios = new XElement("audio");

        void AddTrack(XElement parent, int index, bool isAudio,
            IEnumerable<TimelineClip> clips, string trackName, bool enabled)
        {
            var lanes = Lanes(clips, rate, warnings, preserveDissolves: true);
            if (lanes.Count == 0) lanes.Add(new List<Placed>());
            if (lanes.Count > 1)
                warnings.Add("{0} track(s) contain unrelated overlapping clips; " +
                    "exported on additional numbered XML tracks.");
            for (var lane = 0; lane < lanes.Count; lane++)
            {
                var output = new XElement("track",
                    new XElement("name", lane == 0
                        ? trackName : $"{trackName} (overlap {lane + 1})"),
                    new XElement("enabled", enabled ? "TRUE" : "FALSE"),
                    new XElement("locked", "FALSE"));
                long previousEnd = 0;
                foreach (var placed in lanes[lane])
                {
                    var clip = placed.Clip;
                    if (!string.IsNullOrEmpty(clip.SourceSequenceId) ||
                        clip.Title is not null || clip.IsAdjustmentLayer)
                    {
                        warnings.Add("{0} nested/generated clip(s) require a " +
                            "rendered intermediate when exported to FCP7 XML.");
                        continue;
                    }
                    if (!media.TryGetValue(clip.MediaId, out var asset) ||
                        string.IsNullOrWhiteSpace(asset.FilePath))
                    {
                        warnings.Add("{0} clip(s) with missing media were " +
                            "omitted from FCP7 XML.");
                        continue;
                    }
                    var duration = placed.End - placed.Start;
                    var timing = ClipTiming(clip, duration, rate, warnings);
                    if (timing.Speed < 0 || timing.Freeze)
                        warnings.Add("{0} reverse/freeze clip(s) need manual " +
                            "retiming after XML import.");
                    var sourceIn = Math.Max(0L, timing.SourceStart);
                    var sourceOut = sourceIn +
                        Math.Max(1, timing.Freeze ? duration : timing.SourceFrames);
                    if (sourceIn > int.MaxValue || sourceOut > int.MaxValue ||
                        placed.Start > int.MaxValue || placed.End > int.MaxValue)
                    {
                        warnings.Add("{0} clip(s) exceed FCP7 XML frame limits.");
                        continue;
                    }
                    if (placed.Start < previousEnd && clip.VideoTransition ==
                        VideoTransitionKind.Dissolve && !isAudio)
                    {
                        var finish = Math.Min(previousEnd, placed.End);
                        output.Add(new XElement("transitionitem",
                            new XElement("start", Number((int)placed.Start)),
                            new XElement("end", Number((int)finish)),
                            new XElement("alignment", "start"),
                            new XElement("effect",
                                new XElement("name", "Cross Dissolve"),
                                new XElement("effectid", "Cross Dissolve"),
                                new XElement("effectcategory", "transition"),
                                new XElement("effecttype", "transition"),
                                new XElement("mediatype", "video"))));
                    }
                    else if (placed.Start < previousEnd && isAudio &&
                             clip.AudioTransition == AudioTransitionKind.Crossfade)
                    {
                        var finish = Math.Min(previousEnd, placed.End);
                        output.Add(new XElement("transitionitem",
                            new XElement("start", Number((int)placed.Start)),
                            new XElement("end", Number((int)finish)),
                            new XElement("alignment", "start"),
                            new XElement("effect",
                                new XElement("name", "Cross Fade"),
                                new XElement("effectid", "Cross Fade"),
                                new XElement("effectcategory", "transition"),
                                new XElement("effecttype", "transition"),
                                new XElement("mediatype", "audio"))));
                    }
                    else if ((isAudio ? clip.AudioFadeIn : clip.VideoFadeIn) > 0)
                        warnings.Add("{0} clip fade(s) without overlapping media " +
                            "need manual recreation in FCP7 XML.");

                    var fileKey = asset.Id;
                    if (!referencedFiles.TryGetValue(fileKey, out var fileId))
                    {
                        fileId = "cv-file-" + (++fileNumber).ToString(
                            CultureInfo.InvariantCulture);
                        referencedFiles[fileKey] = fileId;
                    }
                    var file = new XElement("file", new XAttribute("id", fileId));
                    // FCP7 permits later <file id="..."/> references.
                    if (definedFiles.Add(fileId))
                    {
                        file.Add(new XElement("name", asset.Name),
                            new XElement("pathurl", FileUrl(asset.FilePath)),
                            new XElement("duration", Number(Frames(asset.DurationSeconds))),
                            Rate());
                    }
                    var clipXml = new XElement("clipitem",
                        new XAttribute("id", "cv-clip-" + (++events).ToString(
                            CultureInfo.InvariantCulture)),
                        new XElement("name", clip.Name),
                        new XElement("enabled", "TRUE"),
                        new XElement("duration", Number((int)duration)),
                        Rate(),
                        new XElement("start", Number((int)placed.Start)),
                        new XElement("end", Number((int)placed.End)),
                        new XElement("in", Number((int)sourceIn)),
                        new XElement("out", Number((int)sourceOut)),
                        file,
                        new XElement("sourcetrack",
                            new XElement("mediatype", isAudio ? "audio" : "video"),
                            new XElement("trackindex", 1)));
                    output.Add(clipXml);
                    previousEnd = placed.End;
                }
                parent.Add(output);
            }
        }

        for (var i = sequence.VideoTrackCount - 1; i >= 0; i--)
        {
            var index = i;
            AddTrack(videos, i, false,
                sequence.Clips.Where(c => c.TrackIndex == index &&
                    !c.IsAudio),
                sequence.Tracks[i].Name, sequence.Tracks[i].Visible);
        }
        for (var i = sequence.Tracks.Count - 1; i >= sequence.VideoTrackCount; i--)
        {
            var index = i;
            AddTrack(audios, i, true,
                sequence.Clips.Where(c => c.TrackIndex == index &&
                    c.IsAudio), sequence.Tracks[i].Name,
                i >= sequence.AudioTracks.Length || !sequence.AudioTracks[i].Mute);
        }
        // FCP expects embedded audio to be represented on a real audio
        // track. A source already detached/linked never appears here again.
        for (var i = sequence.VideoTrackCount - 1; i >= 0; i--)
        {
            var index = i;
            var embedded = sequence.Clips.Where(c => c.TrackIndex == index &&
                PlaysEmbeddedAudio(sequence, c,
                    media.TryGetValue(c.MediaId, out var asset) ? asset : null)).ToArray();
            if (embedded.Length > 0)
                AddTrack(audios, i, true, embedded,
                    sequence.Tracks[i].Name + " · embedded audio", true);
        }

        var sequenceXml = new XElement("sequence",
            new XAttribute("id", "cv-sequence"),
            new XElement("name", sequence.Name),
            new XElement("duration", Frames(sequence.DurationSeconds)),
            Rate(),
            new XElement("timecode", new XElement("displayformat",
                sequence.Settings.UsesDropFrame ? "DF" : "NDF")),
            new XElement("media", videos, audios));
        foreach (var marker in sequence.Markers)
            sequenceXml.Add(new XElement("marker",
                new XElement("name", marker.Name),
                new XElement("in", Frames(marker.Time)),
                new XElement("out", Frames(marker.Time))));
        var document = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement("xmeml", new XAttribute("version", "5"), sequenceXml));
        AddUnsupportedFeatureWarnings(sequence, warnings, "FCP7 XML");
        return new InterchangeExport(
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
            document.Root!.ToString(), events, warnings.ToList());
    }

    public static ImportPlan ParseFcp7Xml(string xml, string? baseDirectory,
        SequenceSettings fallback)
    {
        var plans = ParseFcp7Compositions(xml, baseDirectory, fallback);
        if (plans.Count > 1)
            plans[0].Warnings.Add($"FCP7 XML contains {plans.Count} compositions; this single-plan caller selected only the first.");
        return plans[0];
    }

    public static IReadOnlyList<ImportPlan> ParseFcp7Compositions(string xml, string? baseDirectory,
        SequenceSettings fallback)
    {
        if (Encoding.UTF8.GetByteCount(xml) > MaxImportBytes)
            throw new InvalidDataException("XML timeline is larger than 64 MB.");
        XDocument document;
        try
        {
            using var input = new StringReader(xml);
            using var reader = XmlReader.Create(input, new XmlReaderSettings
            {
                // FCP7 commonly emits <!DOCTYPE xmeml>. Ignore the
                // declaration without allowing entity expansion or URLs.
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null,
                MaxCharactersInDocument = MaxImportBytes
            });
            document = XDocument.Load(reader, LoadOptions.None);
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException("Invalid or unsafe FCP7 XML: " + ex.Message, ex);
        }
        if (document.Root?.Name.LocalName != "xmeml" ||
            !int.TryParse((string?)document.Root.Attribute("version"), out var version) ||
            version is < 1 or > 5)
            throw new InvalidDataException(
                "Expected Final Cut Pro 7 xmeml version 1–5, not FCPXML or another XML format.");
        // Nested clip definitions are not independent compositions. Import
        // top-level sequences (including project/bin children) in document order.
        var sequences = document.Root.Descendants("sequence")
            .Where(s => !s.Ancestors("sequence").Any() && s.Element("media") is not null)
            .Take(129).ToArray();
        if (sequences.Length == 0 || sequences.Length > 128)
            throw new InvalidDataException("FCP7 XML must contain between 1 and 128 readable top-level sequences.");
        if (document.Descendants().Where(e => e.Name.LocalName is "clipitem" or "transitionitem").Take(100001).Count() > 100000)
            throw new InvalidDataException("FCP7 XML contains more than 100,000 clip/transition events across compositions.");
        var filesById = document.Descendants("file")
            .Where(f => f.Attribute("id") is not null && f.Element("pathurl") is not null)
            .GroupBy(f => (string)f.Attribute("id")!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g =>
            {
                var first = g.First();
                if (g.Any(f => !string.Equals(XmlText(first, "pathurl"), XmlText(f, "pathurl"), StringComparison.Ordinal)))
                    throw new InvalidDataException("Conflicting FCP7 XML file definitions for " + g.Key);
                return first;
            }, StringComparer.Ordinal);
        return sequences.Select(sequence => ParseFcp7Composition(sequence, filesById, baseDirectory, fallback)).ToArray();
    }

    private static ImportPlan ParseFcp7Composition(XElement sequence,
        IReadOnlyDictionary<string, XElement> filesById, string? baseDirectory, SequenceSettings fallback)
    {
        var settingsNode = sequence.Element("rate");
        var baseRate = ParseXmlInt(settingsNode, "timebase", fallback.FrameRate.TimecodeBase);
        var ntsc = string.Equals(XmlText(settingsNode, "ntsc"), "TRUE",
            StringComparison.OrdinalIgnoreCase);
        var rate = SequenceFrameRate.Nearest(ntsc ?
            baseRate * 1000.0 / 1001.0 : baseRate) ?? fallback.FrameRate;
        var video = sequence.Element("media")?.Element("video");
        var audio = sequence.Element("media")?.Element("audio");
        var properties = video?.Element("format")?.Element("samplecharacteristics");
        var root = new StackPlan { Name = XmlText(sequence, "name") };
        var warnings = new List<string>();
        var dropped = 0;
        var unlinked = 0;
        var unsupported = 0;
        var unknownTransitions = 0;
        var extraTracks = 0;
        var clipEvents = 0;
        const int MaxEvents = 100000;

        void ReadTracks(XElement? parent, List<TrackPlan> destination, bool isAudio)
        {
            foreach (var track in parent?.Elements("track") ?? Enumerable.Empty<XElement>())
            {
                var plan = new TrackPlan
                {
                    Name = XmlText(track, "name"),
                    Enabled = !string.Equals(XmlText(track, "enabled"), "FALSE",
                        StringComparison.OrdinalIgnoreCase)
                };
                var transitions = new List<(long Start, long End, string Kind)>();
                var cursor = 0L;
                foreach (var child in track.Elements())
                {
                    if (child.Name.LocalName == "transitionitem")
                    {
                        var start = ParseXmlLong(child, "start", -1);
                        var end = ParseXmlLong(child, "end", -1);
                        if (start >= 0 && end > start)
                            transitions.Add((start, end,
                                XmlText(child.Element("effect"), "effectid")));
                        else unknownTransitions++;
                        continue;
                    }
                    if (child.Name.LocalName != "clipitem") continue;
                    if (++clipEvents > MaxEvents)
                        throw new InvalidDataException(
                            "FCP7 XML contains more than 100,000 clip events.");
                    var startFrame = ParseXmlLong(child, "start", -1);
                    var endFrame = ParseXmlLong(child, "end", -1);
                    var durationFrame = ParseXmlLong(child, "duration", 0);
                    if (startFrame < 0)
                    {
                        // FCP7 represents a clip touching a transition using
                        // start=-1 (and sometimes end=-1). Anchor it to the
                        // transition's record start, not the previous clip end.
                        startFrame = transitions.Count > 0 &&
                            transitions[^1].End > cursor - 1
                            ? transitions[^1].Start : cursor;
                    }
                    if (endFrame <= startFrame)
                        endFrame = startFrame + Math.Max(0, durationFrame);
                    cursor = Math.Max(cursor, endFrame);
                    if (startFrame < 0 || endFrame <= startFrame ||
                        endFrame > 24L * 3600 * 60)
                    {
                        dropped++;
                        continue;
                    }
                    if (string.Equals(XmlText(child, "enabled"), "FALSE",
                        StringComparison.OrdinalIgnoreCase))
                    {
                        dropped++;
                        continue;
                    }
                    var file = child.Element("file");
                    if (XmlText(file, "pathurl").Length == 0 &&
                        (string?)file?.Attribute("id") is { } fileId && filesById.TryGetValue(fileId, out var definition))
                        file = definition;
                    var path = LocalPathFromUrl(XmlText(file, "pathurl"), baseDirectory);
                    if (path is null)
                    {
                        unlinked++;
                        continue;
                    }
                    if (child.Element("filter") is not null ||
                        child.Elements("filter").Any())
                        unsupported++;
                    var sourceIn = ParseXmlLong(child, "in", 0);
                    var frames = endFrame - startFrame;
                    // Source in/out use the clipitem timebase, not necessarily
                    // the record timebase (e.g. 50 fps source in a 25 fps edit).
                    var sourceRateNode = child.Element("rate") ?? file?.Element("rate");
                    var sourceBase = ParseXmlInt(sourceRateNode, "timebase", rate.TimecodeBase);
                    var sourceNtsc = string.Equals(XmlText(sourceRateNode, "ntsc"), "TRUE", StringComparison.OrdinalIgnoreCase);
                    var sourceRate = sourceRateNode is null ? rate :
                        SequenceFrameRate.Nearest(sourceNtsc ? sourceBase * 1000.0 / 1001.0 : sourceBase) ?? rate;
                    // Infer a unity-speed source out in SOURCE frames only
                    // when it is absent, never when explicitly malformed.
                    var sourceOut = child.Element("out") is null
                        ? sourceIn + SequenceTimecode.FrameAt(frames / rate.Value, sourceRate)
                        : ParseXmlLong(child, "out", -1);
                    if (sourceIn < 0 || sourceOut < 0 ||
                        sourceIn > 24L * 3600 * 60 || sourceOut > 24L * 3600 * 60)
                    {
                        dropped++;
                        continue;
                    }
                    var speed = ((sourceOut - sourceIn) / sourceRate.Value) / (frames / rate.Value);
                    var freeze = Math.Abs(speed) < 1e-9;
                    // The shared builder's reverse contract expects the
                    // lower source boundary plus a negative rate, not the
                    // outgoing (higher) source time.
                    var lowerSource = Math.Min(sourceIn, sourceOut);
                    plan.Items.Add(new ItemPlan(
                        XmlText(child, "name") is { Length: > 0 } name
                            ? name : Path.GetFileName(path),
                        startFrame / rate.Value, frames / rate.Value,
                        lowerSource / sourceRate.Value, path, null, speed, freeze,
                        // xmeml <in>/<out> already count from the first
                        // frame of the file, never from its start timecode.
                        AvailableStart: 0, AvailableDuration: null));
                }
                // Sort once, then locate each transition's incoming edit
                // with a binary search. Do not rescan the complete track.
                var byStart = plan.Items.Select((item, index) =>
                    (Frame: SequenceTimecode.FrameAt(item.Start, rate), Index: index))
                    .OrderBy(p => p.Frame).ThenBy(p => p.Index).ToArray();
                foreach (var (start, end, kind) in transitions)
                {
                    int lo = 0, hi = byStart.Length;
                    long minimum = Math.Max(0, start - 1);
                    while (lo < hi)
                    {
                        int mid = lo + (hi - lo) / 2;
                        if (byStart[mid].Frame < minimum) lo = mid + 1;
                        else hi = mid;
                    }
                    if (lo >= byStart.Length || byStart[lo].Frame > end)
                    { unknownTransitions++; continue; }
                    var incoming = byStart[lo].Index;
                    var clip = plan.Items[incoming];
                    var fade = Math.Min(clip.Duration, (end - start) / rate.Value);
                    var dissolve = kind.Contains("Dissolve",
                        StringComparison.OrdinalIgnoreCase) ||
                        kind.Contains("Cross Fade", StringComparison.OrdinalIgnoreCase);
                    if (!dissolve)
                    {
                        unknownTransitions++;
                        continue;
                    }
                    plan.Items[incoming] = isAudio
                        ? clip with { AudioTransition = AudioTransitionKind.Crossfade,
                            AudioFadeIn = fade }
                        : clip with { VideoTransition = VideoTransitionKind.Dissolve,
                            VideoFadeIn = fade };
                }
                plan.Duration = Math.Max(cursor / rate.Value, plan.Items
                    .Select(item => item.Start + item.Duration)
                    .DefaultIfEmpty(0).Max());
                if (destination.Count >= EditorProject.MaxTracks) extraTracks++;
                else destination.Add(plan);
            }
        }

        ReadTracks(video, root.Video, false);
        ReadTracks(audio, root.Audio, true);
        foreach (var marker in sequence.Elements("marker"))
        {
            var time = ParseXmlLong(marker, "in", -1);
            if (time >= 0 && time / rate.Value <= 24 * 3600 &&
                root.Markers.Count < 10000)
                root.Markers.Add((time / rate.Value,
                    XmlText(marker, "name") is { Length: > 0 } n ? n : "Marker"));
        }
        if (dropped > 0) warnings.Add($"{dropped} invalid or disabled XML clip(s) were left out.");
        if (unlinked > 0) warnings.Add($"{unlinked} XML clip(s) with no usable media path were left out.");
        if (unsupported > 0)
            warnings.Add($"{unsupported} XML clip(s) use non-portable filters/effects; " +
                "cuts were retained but those effects require manual recreation.");
        if (unknownTransitions > 0)
            warnings.Add($"{unknownTransitions} unsupported or unpaired XML transition(s) " +
                "need manual recreation.");
        if (extraTracks > 0)
            warnings.Add($"{extraTracks} XML track(s) exceed the editor's " +
                "track capacity; those were left out.");
        if (root.Video.Count == 0 && root.Audio.Count == 0)
            throw new InvalidDataException("FCP7 XML contains no readable video or audio tracks.");
        var plan = new ImportPlan
        {
            Name = root.Name, FrameRate = rate,
            Width = ParseXmlInt(properties, "width", 0),
            Height = ParseXmlInt(properties, "height", 0),
            DropFrame = string.Equals(XmlText(sequence.Element("timecode"),
                "displayformat"), "DF", StringComparison.OrdinalIgnoreCase),
            Root = root
        };
        plan.Warnings.AddRange(warnings);
        return plan;
    }

    private static string XmlText(XElement? node, string child) =>
        (string?)node?.Element(child) is { } value ? value.Trim() : "";

    private static int ParseXmlInt(XElement? node, string child, int fallback) =>
        int.TryParse(XmlText(node, child), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;

    private static long ParseXmlLong(XElement? node, string child, long fallback) =>
        long.TryParse(XmlText(node, child), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;
}
