using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal static partial class TimelineInterchangeService
{
    // FCPXML is not xmeml. Keep its magnetic-timeline coordinate conversion
    // at the adapter boundary; the existing plan owns native sequence creation.
    public static InterchangeExport ExportFcpxml(EditorProject project, EditorSequence sequence)
    {
        ValidateExportSourceOrigins(project, sequence);
        var warnings = new Warnings();
        var settings = sequence.Settings;
        var rate = settings.FrameRate;
        var space = settings.FitWithin(FfmpegMediaService.PreviewWidth, FfmpegMediaService.PreviewHeight);
        string Time(long frames) => FormattableString.Invariant(
            $"{checked(frames * (long)rate.Denominator)}/{rate.Numerator}s");
        long Frame(double seconds) => SequenceTimecode.FrameAt(seconds, rate);
        var assets = project.Media.GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.First());
        var resources = new XElement("resources", new XElement("format",
            new XAttribute("id", "r1"), new XAttribute("frameDuration", Time(1)),
            new XAttribute("width", settings.Width), new XAttribute("height", settings.Height)));
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var gap = new XElement("gap", new XAttribute("name", "Timeline"),
            new XAttribute("offset", "0s"), new XAttribute("start", "0s"));
        long end = 0;
        int count = 0, nextVideo = 1, nextAudio = -1;

        string Resource(MediaAsset asset)
        {
            if (ids.TryGetValue(asset.Id, out var id)) return id;
            id = "r" + (ids.Count + 2).ToString(CultureInfo.InvariantCulture);
            ids.Add(asset.Id, id);
            var element = new XElement("asset", new XAttribute("id", id),
                new XAttribute("name", asset.Name ?? Path.GetFileName(asset.FilePath)),
                new XAttribute("start", Time(SourceTimecodeFrames(asset, settings))),
                new XAttribute("duration", Time(Math.Max(1, Frame(asset.DurationSeconds)))),
                new XAttribute("hasVideo", asset.HasVideo ? "1" : "0"),
                new XAttribute("hasAudio", asset.HasAudio ? "1" : "0"),
                new XElement("media-rep", new XAttribute("kind", "original-media"),
                    new XAttribute("src", FileUrl(asset.FilePath))));
            if (asset.HasAudio && asset.AudioStreamCount is > 0)
                element.SetAttributeValue("audioSources", asset.AudioStreamCount.Value);
            if (asset.AudioStreamCount == 1 && asset.AudioChannelCount is > 0)
                element.SetAttributeValue("audioChannels", asset.AudioChannelCount.Value);
            resources.Add(element);
            return id;
        }

        void WriteTrack(int track, bool audio, bool embedded)
        {
            var clips = sequence.Clips.Where(c => c.TrackIndex == track &&
                (embedded ? assets.TryGetValue(c.MediaId, out var a) &&
                    PlaysEmbeddedAudio(sequence, c, a) : c.IsAudio == audio));
            foreach (var lane in Lanes(clips, rate, warnings))
            {
                int number = audio ? nextAudio-- : nextVideo++;
                foreach (var placed in lane)
                {
                    var clip = placed.Clip;
                    if (clip.Title is not null || clip.IsAdjustmentLayer ||
                        !string.IsNullOrEmpty(clip.SourceSequenceId) ||
                        !assets.TryGetValue(clip.MediaId, out var asset) ||
                        string.IsNullOrWhiteSpace(asset.FilePath))
                    {
                        warnings.Add("{0} generated, nested or unreferenced clip(s) omitted from FCPXML.");
                        continue;
                    }
                    end = Math.Max(end, placed.End);
                    if (audio && asset.AudioStreamCount != 1)
                    {
                        warnings.Add("{0} FCPXML audio edit(s) omitted because the asset has multiple or unverified audio streams.");
                        continue;
                    }
                    var frames = placed.End - placed.Start;
                    var timing = ClipTiming(clip, frames, rate, warnings);

                    if (HasTransitionOrFade(clip))
                        warnings.Add("{0} clip(s) with fades or dissolves require manual transition recreation in FCPXML.");
                    // Absolute source time includes the asset's declared timecode.
                    var source = SourceTimecodeFrames(asset, settings) + timing.SourceStart;
                    var outputClip = new XElement("asset-clip",
                        new XAttribute("name", clip.Name ?? ""),
                        new XAttribute("ref", Resource(asset)),
                        new XAttribute("lane", number),
                        new XAttribute("offset", Time(placed.Start)),
                        new XAttribute("start", Time(source)),
                        new XAttribute("duration", Time(frames)),
                        new XAttribute("srcEnable", audio ? "audio" : "video"));
                    if (timing.Freeze || Math.Abs(timing.Speed - 1) > 1e-6)
                    {
                        // Map local output time to source time with exactly two
                        // linear control points. Variable ramps were already
                        // reported/averaged by ClipTiming.
                        var first = timing.Speed < 0 ? source + timing.SourceFrames : source;
                        var last = timing.Freeze ? first : timing.Speed < 0 ? source : source + timing.SourceFrames;
                        outputClip.Add(new XElement("timeMap",
                            new XElement("timept", new XAttribute("time", Time(source)), new XAttribute("value", Time(first)), new XAttribute("interp", "linear")),
                            new XElement("timept", new XAttribute("time", Time(source + frames)), new XAttribute("value", Time(last)), new XAttribute("interp", "linear"))));
                    }
                    if (!audio && (Math.Abs(clip.Zoom - 1) > 1e-6 || Math.Abs(clip.RotationDegrees) > 1e-6 ||
                        Math.Abs(clip.PositionX) > 1e-6 || Math.Abs(clip.PositionY) > 1e-6))
                        outputClip.Add(new XElement("adjust-transform",
                            new XAttribute("position", FormattableString.Invariant($"{100 * clip.PositionX / space.Height:R} {-100 * clip.PositionY / space.Height:R}")),
                            new XAttribute("scale", FormattableString.Invariant($"{clip.Zoom:R} {clip.Zoom:R}")),
                            new XAttribute("rotation", (-clip.RotationDegrees).ToString("R", CultureInfo.InvariantCulture))));
                    if (!audio && clip.BlendMode == ClipBlendMode.Normal && Math.Abs(clip.Opacity - 1) > 1e-6)
                        outputClip.Add(new XElement("adjust-blend", new XAttribute("amount", Math.Clamp(clip.Opacity, 0, 1).ToString("R", CultureInfo.InvariantCulture))));
                    if (audio && Math.Abs(clip.VolumeDb) > 1e-6)
                        outputClip.Add(new XElement("adjust-volume", new XAttribute("amount", clip.VolumeDb.ToString("R", CultureInfo.InvariantCulture) + "dB")));
                    gap.Add(outputClip);
                    end = Math.Max(end, placed.End);
                    count++;
                }
            }
        }

        for (int i = sequence.VideoTrackCount - 1; i >= 0; i--)
        {
            if (!sequence.Tracks[i].Visible)
            {
                warnings.Add("{0} hidden picture track(s) omitted from FCPXML.");
                // Hidden video does not necessarily mute its embedded audio.
            }
            else WriteTrack(i, false, false);
        }
        for (int i = sequence.Tracks.Count - 1; i >= sequence.VideoTrackCount; i--)
        {
            if (i < sequence.AudioTracks.Length && sequence.AudioTracks[i].Mute)
                warnings.Add("{0} muted audio track(s) omitted from FCPXML.");
            else WriteTrack(i, true, false);
        }
        for (int i = sequence.VideoTrackCount - 1; i >= 0; i--)
            WriteTrack(i, true, true);

        foreach (var marker in sequence.Markers.OrderBy(m => m.Time))
        {
            var frame = Frame(marker.Time);
            end = Math.Max(end, frame + 1);
            gap.Add(new XElement("marker", new XAttribute("start", Time(frame)),
                new XAttribute("duration", Time(1)), new XAttribute("value", marker.Name)));
        }
        if (count == 0) throw new InvalidDataException("No portable FCPXML clip events to export. " +
            string.Join(" ", warnings.ToList()));
        gap.SetAttributeValue("duration", Time(end));
        var document = new XElement("fcpxml", new XAttribute("version", "1.10"), resources,
            new XElement("event", new XAttribute("name", "CrypticVideo"),
                new XElement("project", new XAttribute("name", sequence.Name),
                    new XElement("sequence", new XAttribute("format", "r1"),
                        new XAttribute("duration", Time(end)), new XAttribute("tcStart", "0s"),
                        new XAttribute("tcFormat", settings.UsesDropFrame ? "DF" : "NDF"),
                        new XElement("spine", gap)))));
        AddUnsupportedFeatureWarnings(sequence, warnings, "FCPXML");
        warnings.Add("FCPXML uses a gap-based spine with connected media lanes; verify lane layout and source formats in the receiving editor.");
        return new InterchangeExport("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<!DOCTYPE fcpxml>\n" +
            document.ToString(), count, warnings.ToList());
    }

    public static ImportPlan ParseFcpxml(string xml, string? baseDirectory, SequenceSettings fallback)
    {
        if (Encoding.UTF8.GetByteCount(xml) > MaxImportBytes)
            throw new InvalidDataException("FCPXML timeline is larger than 64 MB.");
        XDocument document;
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore, XmlResolver = null,
                MaxCharactersInDocument = MaxImportBytes
            });
            document = XDocument.Load(reader, LoadOptions.None);
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException("Invalid FCPXML document.", ex);
        }

        var doc = document.Root;
        if (doc?.Name != "fcpxml")
            throw new InvalidDataException("Expected a modern FCPXML document.");
        var projects = doc.Descendants("project").Take(2).ToArray();
        var sequence = projects.FirstOrDefault()?.Element("sequence");
        var spine = sequence?.Element("spine");
        if (spine is null)
            throw new InvalidDataException("FCPXML contains no readable project sequence.");
        var warnings = new Warnings();
        if (projects.Length > 1)
            warnings.Add("FCPXML contains multiple projects; only the first is imported.");
        var resources = doc.Element("resources")?.Elements()
            .Where(e => e.Attribute("id") is not null).ToArray() ?? Array.Empty<XElement>();
        var byId = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var element in resources)
            if (!byId.TryAdd((string)element.Attribute("id")!, element))
                throw new InvalidDataException("Duplicate FCPXML resource identifier.");
        XElement? Resource(string? id) =>
            id is not null && byId.TryGetValue(id, out var element) ? element : null;
        var format = Resource((string?)sequence!.Attribute("format"));
        var frameDuration = FcpSeconds((string?)format?.Attribute("frameDuration"));
        var rate = frameDuration is > 0 ? SequenceFrameRate.Nearest(1 / frameDuration.Value) : null;
        if (rate is null)
            warnings.Add("FCPXML frame duration is missing or unsupported; active sequence rate is used.");
        int Dimension(string key) => int.TryParse((string?)format?.Attribute(key),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : 0;
        var root = new StackPlan { Name = (string?)projects[0].Attribute("name") ?? "FCPXML timeline" };
        var video = new SortedDictionary<int, TrackPlan>();
        // Keep embedded sound in dedicated lanes even when independent audio
        // exists: the shared sequence builder suppresses implicit audio then.
        var audio = new SortedDictionary<(int Lane, bool Embedded), TrackPlan>();
        int events = 0;
        double maximumRecordEnd = 0;
        double origin = FcpSeconds((string?)sequence.Attribute("tcStart")) ?? 0;

        void Add(ItemPlan item, int lane, bool sound, bool embedded)
        {
            TrackPlan track;
            if (sound)
            {
                var key = (Math.Abs(lane), embedded);
                if (!audio.TryGetValue(key, out track!))
                    audio.Add(key, track = new TrackPlan { Name = embedded ?
                        "Embedded audio " + lane : "Audio " + key.Item1 });
            }
            else
            {
                if (!video.TryGetValue(lane, out track!))
                    video.Add(lane, track = new TrackPlan { Name = "Video " + lane });
            }
            track.Items.Add(item);
            track.Duration = Math.Max(track.Duration, item.Start + item.Duration);
        }

        void Read(XElement container, double parentPosition, double parentSource, int depth,
            int parentLane)
        {
            if (depth > MaxNestingDepth)
                throw new InvalidDataException("FCPXML connected clip nesting exceeds the limit.");
            double cursor = parentSource;
            foreach (var node in container.Elements())
            {
                string kind = node.Name.LocalName;
                if (kind == "marker")
                {
                    var marker = FcpSeconds((string?)node.Attribute("start"));
                    if (marker.HasValue && root.Markers.Count < 10000)
                    {
                        var at = parentPosition + marker.Value - parentSource;
                        if (at is >= 0 and <= 86400)
                            root.Markers.Add((at, (string?)node.Attribute("value") ?? "Marker"));
                    }
                    continue;
                }
                if (kind is "note" or "metadata" or "adjust-blend" or "adjust-volume" or
                    "timeMap" or "adjust-transform" or "audio-channel-source" or "audio-role-source") continue;
                bool transition = kind == "transition";
                bool portable = kind is "asset-clip" or "gap";
                if (!portable)
                    warnings.Add("{0} unsupported FCPXML element(s), including transitions/effects or compound clips, require manual conform.");
                if (!portable && !transition && node.Attribute("duration") is null &&
                    node.Attribute("ref") is null) continue;
                if (++events > 100000)
                    throw new InvalidDataException("FCPXML contains more than 100,000 events.");
                var offset = FcpSeconds((string?)node.Attribute("offset")) ?? cursor;
                var duration = FcpSeconds((string?)node.Attribute("duration"));
                var resource = Resource((string?)node.Attribute("ref"));
                var assetStart = FcpSeconds((string?)resource?.Attribute("start")) ?? 0;
                var source = FcpSeconds((string?)node.Attribute("start")) ??
                    (kind == "gap" ? 0 : assetStart);
                var availableDuration = FcpSeconds((string?)resource?.Attribute("duration"));
                if (duration is null && node.Attribute("duration") is null &&
                    availableDuration.HasValue)
                    duration = availableDuration.Value - Math.Max(0, source - assetStart);
                if (transition && node.Attribute("offset") is null && duration is > 0)
                    offset = cursor - duration.Value;
                var position = parentPosition + offset - parentSource;
                if (!duration.HasValue || duration.Value <= 0 ||
                    position < -1e-6 || position + duration.Value > 86400 ||
                    source < 0 || source > 86400)
                {
                    warnings.Add("{0} invalid or out-of-range FCPXML event(s) omitted.");
                    continue;
                }
                position = Math.Max(0, position);
                if (node.Attribute("lane") is null || (string?)node.Attribute("lane") == "0")
                {
                    if (transition)
                    {
                        // DTD: an implicit transition overlaps the final duration
                        // of the previous clip and the first duration of the next.
                        cursor = offset;
                    }
                    else cursor = Math.Max(cursor, offset + duration.Value);
                }
                maximumRecordEnd = Math.Max(maximumRecordEnd, position + duration.Value);
                if (transition) continue;
                int.TryParse((string?)node.Attribute("lane"), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var relativeLane);
                if (relativeLane is < -1024 or > 1024)
                    throw new InvalidDataException("FCPXML lane is outside the supported range.");
                var lane = parentLane + relativeLane;
                if (kind == "asset-clip")
                {
                    var representation = resource?.Elements("media-rep")
                        .FirstOrDefault(e => (string?)e.Attribute("kind") == "original-media");
                    var url = (string?)representation?.Attribute("src") ??
                        (string?)resource?.Attribute("src") ?? "";
                    var path = LocalPathFromUrl(url, baseDirectory);
                    if (resource?.Name != "asset" || path is null)
                        warnings.Add("{0} FCPXML clip(s) without a usable original media path omitted.");
                    else if ((string?)node.Attribute("enabled") == "0")
                        warnings.Add("{0} disabled FCPXML clip(s) omitted.");
                    else if (source + 1e-6 < assetStart && node.Element("timeMap") is null)
                        warnings.Add("{0} FCPXML clip(s) start before the available source range and were omitted.");
                    else
                    {
                        var (mappedStart, speed, freeze) = ReadFcpTimeMap(node.Element("timeMap"), source,
                            duration.Value, assetStart, warnings);
                        var transform = ReadFcpTransform(node.Element("adjust-transform"), warnings);
                        var item = new ItemPlan((string?)node.Attribute("name") ?? Path.GetFileName(path),
                            position, duration.Value, mappedStart, path, null, speed, freeze,
                            assetStart, availableDuration,
                            Opacity: StaticAdjustment(node.Element("adjust-blend"), 1, 0, 1, warnings),
                            VolumeDb: StaticAdjustment(node.Element("adjust-volume"), 0, -96, 24, warnings),
                            SuppressEmbeddedAudio: true, Zoom: transform.Zoom, Rotation: transform.Rotation,
                            XHeightFraction: transform.X, YHeightFraction: transform.Y);
                        var enable = (string?)node.Attribute("srcEnable") ?? "all";
                        bool picture = (enable is "all" or "video") && (string?)resource.Attribute("hasVideo") != "0";
                        bool sound = (enable is "all" or "audio") && (string?)resource.Attribute("hasAudio") == "1";
                        if (picture) Add(item, lane, false, false);
                        if (sound)
                        {
                            var sources = (string?)resource.Attribute("audioSources");
                            // FCPXML describes independent source streams separately
                            // from channels. Native media playback selects one stream.
                            bool unsupportedSources = (sources is not null &&
                                (!int.TryParse(sources, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sourceCount) || sourceCount != 1)) ||
                                node.Attribute("srcID") is not null || node.Attribute("srcCh") is not null ||
                                node.Elements("audio-role-source").Any();
                            if (unsupportedSources)
                            {
                                sound = false;
                                warnings.Add("{0} FCPXML multi-source or unsupported audio stream selection(s) left muted for manual conform.");
                            }
                            var declaration = (string?)resource.Attribute("audioChannels");
                            int? declaredChannels = null;
                            if (declaration is not null)
                            {
                                if (int.TryParse(declaration, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCount) &&
                                    parsedCount is > 0 and <= 128)
                                    declaredChannels = parsedCount;
                                else
                                {
                                    sound = false;
                                    warnings.Add("{0} FCPXML audio edit(s) have invalid declared channel counts; left muted.");
                                }
                            }
                            var channels = node.Elements("audio-channel-source").ToArray();
                            if (sound && channels.Length > 0)
                            {
                                // A partial channel selection cannot be reproduced by the whole-source audio model.
                                bool disabled = channels.Any(ch => (string?)ch.Attribute("enabled") == "0" ||
                                    (string?)ch.Attribute("active") == "0");
                                var channelCount = declaredChannels ?? 0;
                                var selected = channels.SelectMany(ch => ((string?)ch.Attribute("srcCh") ?? "")
                                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                                    .Select(s => int.TryParse(s, out var n) ? n : 0).ToArray();
                                // Reordered channels or separately routed components
                                // are not equivalent to the native first stream.
                                bool wholeSource = channels.Length == 1 && channelCount is > 0 and <= 128 &&
                                    selected.Length == channelCount &&
                                    selected.SequenceEqual(Enumerable.Range(1, channelCount));
                                bool custom = !wholeSource || channels.Any(ch =>
                                    ch.Attribute("outCh") is not null || ch.Attribute("srcID") is not null || ch.Attribute("start") is not null ||
                                    ch.Attribute("duration") is not null || ch.HasElements);
                                if (disabled || custom)
                                {
                                    sound = false;
                                    warnings.Add("{0} FCPXML audio component selection(s) cannot be represented; audio left muted for manual conform.");
                                }
                            }
                            if (sound)
                            {
                                var audioStart = FcpSeconds((string?)node.Attribute("audioStart")) ?? source;
                                var audioDuration = FcpSeconds((string?)node.Attribute("audioDuration")) ?? duration.Value;
                                var audioPosition = position + audioStart - source;
                                var trim = Math.Max(0, -audioPosition);
                                if (trim > 1e-6) warnings.Add("{0} split audio edit(s) crossed sequence zero and were trimmed.");
                                audioPosition += trim;
                                audioStart += trim;
                                audioDuration -= trim;
                                var (audioSource, audioSpeed, audioFreeze) = ReadFcpTimeMap(
                                    node.Element("timeMap"), audioStart, audioDuration, assetStart, warnings,
                                    allowFallback: audioStart == source && audioDuration == duration.Value);
                                if (audioFreeze || audioSpeed < 0)
                                    warnings.Add("{0} reverse or freeze audio edit(s) will be muted by native playback.");
                                if (double.IsFinite(audioSource) && audioDuration > 0 && audioPosition + audioDuration <= 86400 &&
                                    audioSource >= assetStart - 1e-6 &&
                                    (availableDuration is null || audioSource - assetStart +
                                        (audioFreeze ? 0 : audioDuration * Math.Abs(audioSpeed)) <= availableDuration + 1e-6))
                                    Add(item with { Start = audioPosition, Duration = audioDuration,
                                        SourceStart = audioSource, Speed = audioSpeed, Freeze = audioFreeze,
                                        SingleAudioStreamRequired = true, RequiredAudioChannels = declaredChannels },
                                        lane, true, picture);
                                else warnings.Add("{0} FCPXML split audio range(s) were outside the source and left muted.");
                            }
                        }
                        if (!picture && !sound)
                            warnings.Add("{0} FCPXML clip(s) have no enabled media component.");
                    }
                }
                if (portable)
                    Read(node, position, source, depth + 1, lane);
                else if (node.Elements().Any(e => e.Attribute("lane") is not null))
                    warnings.Add("{0} connected edit group(s) attached to unsupported elements need manual conform.");
            }
        }
        Read(spine, 0, origin, 0, 0);
        // A lane is a stacking relationship, not necessarily an overlap-free track.
        root.Video.AddRange(video.Values);
        root.Audio.AddRange(audio.Values);
        foreach (var track in root.Video.Concat(root.Audio))
            track.Duration = Math.Max(track.Duration, maximumRecordEnd);
        if (root.Video.Count + root.Audio.Count == 0)
            throw new InvalidDataException("FCPXML contains no portable media edits.");
        var plan = new ImportPlan
        {
            Name = root.Name, FrameRate = rate, Width = Dimension("width"),
            Height = Dimension("height"), Root = root,
            DropFrame = rate?.SupportsDropFrame == true && (string?)sequence.Attribute("tcFormat") == "DF"
        };
        plan.Warnings.AddRange(warnings.ToList());
        return plan;
    }

    private static (double Start, double Speed, bool Freeze) ReadFcpTimeMap(
        XElement? map, double start, double duration, double assetStart, Warnings warnings,
        bool allowFallback = true)
    {
        if (map is null) return (start, 1, false);
        var points = map.Elements("timept").Take(3).ToArray();
        if (points.Length == 2 && points.All(p => (string?)p.Attribute("interp") is null or "linear") &&
            FcpSeconds((string?)points[0].Attribute("time")) is { } t0 &&
            FcpSeconds((string?)points[1].Attribute("time")) is { } t1 &&
            FcpSeconds((string?)points[0].Attribute("value")) is { } v0 &&
            FcpSeconds((string?)points[1].Attribute("value")) is { } v1 &&
            t1 > t0 && start >= t0 - 1e-6 && start + duration <= t1 + 1e-6)
        {
            var speed = (v1 - v0) / (t1 - t0);
            var first = v0 + (start - t0) * speed;
            var last = first + duration * speed;
            if (Math.Abs(speed) <= 1000 && Math.Min(first, last) >= assetStart - 1e-6)
                return (Math.Max(assetStart, Math.Min(first, last)), speed, Math.Abs(speed) < 1e-9);
        }
        warnings.Add("{0} nonlinear or invalid FCPXML retime(s) imported as unretimed reference edits.");
        return (allowFallback ? start : double.NaN, 1, false);
    }

    private static (double Zoom, double Rotation, double X, double Y) ReadFcpTransform(
        XElement? element, Warnings warnings)
    {
        if (element is null) return (1, 0, 0, 0);
        static double? Scalar(string? value) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) &&
            double.IsFinite(n) ? n : null;
        static (double X, double Y)? Pair(string value)
        {
            var fields = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return fields.Length == 2 && Scalar(fields[0]) is { } x &&
                Scalar(fields[1]) is { } y ? (x, y) : null;
        }
        var scale = Pair((string?)element.Attribute("scale") ?? "1 1");
        var position = Pair((string?)element.Attribute("position") ?? "0 0");
        var anchor = Pair((string?)element.Attribute("anchor") ?? "0 0");
        var rotation = Scalar((string?)element.Attribute("rotation") ?? "0");
        if (element.HasElements || scale is not { } s || position is not { } p ||
            anchor is not { } a || rotation is not { } r || Math.Abs(s.X - s.Y) > 1e-6 ||
            Math.Abs(a.X) > 1e-6 || Math.Abs(a.Y) > 1e-6 || s.X is < .25 or > 4 ||
            Math.Abs(p.X) > 400 || Math.Abs(p.Y) > 400 || Math.Abs(r) > 360)
        {
            warnings.Add("{0} animated, asymmetric or unsupported FCPXML transform(s) need recreation.");
            return (1, 0, 0, 0);
        }
        return (s.X, -r, p.X / 100, -p.Y / 100);
    }

    private static double StaticAdjustment(XElement? element, double fallback, double min,
        double max, Warnings warnings)
    {
        if (element is null) return fallback;
        var text = ((string?)element.Attribute("amount") ?? "").Trim();
        if (text.EndsWith("dB", StringComparison.OrdinalIgnoreCase)) text = text[..^2];
        var mode = ((string?)element.Attribute("mode") ?? "0").Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (mode is not ("0" or "normal" or "Normal"))
            warnings.Add("{0} unsupported FCPXML blend mode(s) were replaced with normal; static opacity retained.");
        if (element.HasElements)
        {
            warnings.Add("{0} animated or nonstandard FCPXML adjustment(s) require manual recreation.");
            return fallback;
        }
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
        {
            warnings.Add("{0} invalid FCPXML adjustment(s) were reset.");
            return fallback;
        }
        if (value < min || value > max) warnings.Add("{0} FCPXML adjustment(s) were clamped.");
        return Math.Clamp(value, min, max);
    }

    // FCPXML time values are rational seconds, not locale-sensitive decimals.
    private static double? FcpSeconds(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.EndsWith("s", StringComparison.Ordinal))
            return null;
        var parts = text[..^1].Split('/');
        if (parts.Length is < 1 or > 2 ||
            !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
            return null;
        int d = 1;
        if (parts.Length == 2 && (!int.TryParse(parts[1], NumberStyles.Integer,
                CultureInfo.InvariantCulture, out d) || d <= 0))
            return null;
        var seconds = n / (double)d;
        return Math.Abs(seconds) <= 172800 ? seconds : null;
    }
}
