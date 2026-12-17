using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Text written by a timeline interchange export, the number of
/// clip events it contains and anything that could not be represented.</summary>
internal sealed record InterchangeExport(string Text, int EventCount,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Editorial interchange with other NLE, grading and audio tools.
///
/// Supports OpenTimelineIO JSON (OTIO clips, tracks, nested stacks and
/// standard dissolve transitions), Final Cut Pro 7 XML (xmeml v5) and
/// CMX3600 EDL (single picture track). The three formats share one
/// normalized, frame-based import plan and media-relinking workflow.
/// Advanced effects, keyframes and graphics cannot be faithfully represented
/// and are explicitly reported to the operator.
///
/// All positions are whole frames of the sequence timebase. Exported record
/// timecode begins at 00:00:00:00; EDL import rebases nonzero record starts.
/// </summary>
internal static partial class TimelineInterchangeService
{
    public const string MetadataKey = "crypticvideo";
    public const string TitleGeneratorKind = "CrypticVideo.Title";
    public const string AdjustmentGeneratorKind = "CrypticVideo.AdjustmentLayer";
    private const int MaxNestingDepth = 16;
    private const long MaxImportBytes = 64L * 1024 * 1024;

    // ------------------------------------------------------------------
    // Shared helpers
    // ------------------------------------------------------------------

    /// <summary>
    /// Mirrors the renderer's rule for a video clip contributing its source's
    /// embedded audio: not detached, not a multicam angle, not overridden by
    /// a linked audio clip, and not muted by a speed change.
    /// </summary>
    internal static bool PlaysEmbeddedAudio(EditorSequence sequence,
        TimelineClip clip, MediaAsset? asset) =>
        !clip.IsAudio && asset is { HasAudio: true, IsStillImage: false } &&
        string.IsNullOrEmpty(clip.SourceSequenceId) && clip.Title is null &&
        !clip.IsAdjustmentLayer && !clip.SuppressEmbeddedAudio &&
        string.IsNullOrEmpty(clip.MulticamGroupId) && !clip.TimeRemap.MutesAudio &&
        (string.IsNullOrEmpty(clip.LinkGroupId) ||
         !sequence.Clips.Any(other => other.IsAudio &&
             other.LinkGroupId == clip.LinkGroupId));

    /// <summary>Start timecode of a source file in frames of the sequence
    /// timebase, or 0 when the file carries no readable timecode.</summary>
    internal static long SourceTimecodeFrames(MediaAsset asset, SequenceSettings settings)
    {
        return SourceTimecodeSeconds(asset, settings.FrameRate) is { } seconds
            ? SequenceTimecode.FrameAt(seconds, settings.FrameRate) : 0;
    }

    internal static double? SourceTimecodeSeconds(MediaAsset asset, SequenceFrameRate fallback)
    {
        var text = asset.SourceTimecode?.Trim() ?? "";
        if (text.Length == 0) return null;
        var native = SequenceFrameRate.Nearest(asset.NominalFramesPerSecond) ??
            SequenceFrameRate.Nearest(asset.FramesPerSecond) ?? fallback;
        var parse = SequenceSettings.Default with
        {
            FrameRate = native,
            DropFrame = text.Contains(';') && native.SupportsDropFrame
        };
        return SequenceTimecode.TryParseFrame(text, parse, out var frame)
            ? SequenceTimecode.SecondsAt(frame, native) : null;
    }

    /// <summary>
    /// OTIO and EDL tracks cannot overlap, but this editor allows clips on
    /// one track to overlap. Each track is split into as few overlap-free
    /// lanes as possible; the first lane keeps the track's name.
    /// </summary>
    private static List<List<Placed>> Lanes(IEnumerable<TimelineClip> clips,
        SequenceFrameRate rate, Warnings warnings, bool preserveDissolves = false)
    {
        var lanes = new List<List<Placed>>();
        foreach (var clip in clips.OrderBy(c => c.Start)
            .ThenBy(c => c.Id, StringComparer.Ordinal))
        {
            var start = SequenceTimecode.FrameAt(clip.Start, rate);
            var end = SequenceTimecode.FrameAt(clip.Start + clip.Duration, rate);
            if (end <= start)
            {
                warnings.Add("{0} clip(s) shorter than one frame were left out.");
                continue;
            }
            var lane = lanes.FirstOrDefault(l => l[^1].End <= start);
            if (lane is null && preserveDissolves)
            {
                var fade = clip.IsAudio
                    ? clip.AudioTransition == AudioTransitionKind.Crossfade
                        ? clip.AudioFadeIn : 0
                    : clip.VideoTransition == VideoTransitionKind.Dissolve
                        ? clip.VideoFadeIn : 0;
                var fadeFrames = SequenceTimecode.FrameAt(fade, rate);
                // An eligible dissolve is the ONLY overlap which OTIO can
                // express on a single serial Track; unrelated overlaps still
                // become separate, explicitly reported layers.
                if (fadeFrames > 0)
                    lane = lanes.FirstOrDefault(l =>
                        l[^1].Start < start && l[^1].End > start &&
                        l[^1].End - start <= fadeFrames &&
                        l[^1].End - start < end - start);
            }
            if (lane is null)
            {
                lane = new List<Placed>();
                lanes.Add(lane);
            }
            lane.Add(new Placed(clip, start, end));
        }
        return lanes;
    }

    private readonly record struct Placed(TimelineClip Clip, long Start, long End);

    /// <summary>Source position and constant speed of one clip.
    /// Variable speed ramps are approximated by their average speed.</summary>
    private readonly record struct Timing(long SourceStart, long SourceFrames,
        double Speed, bool Freeze);

    private static Timing ClipTiming(TimelineClip clip, long durationFrames,
        SequenceFrameRate rate, Warnings warnings)
    {
        var remap = clip.TimeRemap;
        if (!remap.Enabled)
            return new(SequenceTimecode.FrameAt(clip.SourceIn, rate), durationFrames, 1, false);
        if (remap.Freeze)
            return new(SequenceTimecode.FrameAt(clip.SourceIn, rate), 1, 0, true);
        var (minimum, maximum) = clip.SourceRange();
        var speed = remap.SpeedPoints[0].Speed;
        if (remap.IsVariable)
        {
            speed = (maximum - minimum) / Math.Max(1e-9, clip.Duration);
            warnings.Add("{0} speed ramp(s) were exported as their average constant speed.");
        }
        return new(SequenceTimecode.FrameAt(minimum, rate),
            Math.Max(1, SequenceTimecode.FrameAt(maximum - minimum, rate)),
            remap.Reverse ? -speed : speed, false);
    }

    private static bool HasTransitionOrFade(TimelineClip clip) =>
        clip.VideoFadeIn > 0 || clip.VideoFadeOut > 0 ||
        clip.AudioFadeIn > 0 || clip.AudioFadeOut > 0;

    /// <summary>Counts repeated problems so a long timeline produces one
    /// readable line per kind of limitation instead of one per clip.</summary>
    private sealed class Warnings
    {
        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
        private readonly List<string> _order = new();

        public void Add(string format)
        {
            if (_counts.TryGetValue(format, out var count)) _counts[format] = count + 1;
            else
            {
                _counts[format] = 1;
                _order.Add(format);
            }
        }

        public IReadOnlyList<string> ToList() => _order.Select(format =>
            string.Format(CultureInfo.InvariantCulture, format, _counts[format])).ToArray();
    }

    /// <summary>An RFC 8089 file URL with each path segment percent-encoded,
    /// so spaces, '#' and non-ASCII names survive other tools' URL parsers.</summary>
    internal static string FileUrl(string path)
    {
        var full = Path.GetFullPath(path).Replace('\\', '/');
        if (full.StartsWith("//", StringComparison.Ordinal))
            return "file://" + string.Join('/', full[2..].Split('/').Select(Uri.EscapeDataString));
        if (full.StartsWith('/'))
            return "file://" + string.Join('/', full.Split('/').Select(Uri.EscapeDataString));
        var segments = full.Split('/');
        return "file:///" + segments[0] + "/" +
            string.Join('/', segments.Skip(1).Select(Uri.EscapeDataString));
    }

    /// <summary>Local path for an OTIO target_url: a file URL, an absolute
    /// path or a path relative to the .otio file. Null for other schemes.</summary>
    internal static string? LocalPathFromUrl(string url, string? baseDirectory)
    {
        url = url.Trim();
        if (url.Length == 0) return null;
        try
        {
            if (url.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                return Path.GetFullPath(new Uri(url).LocalPath);
            // "C:/..." would otherwise parse as a URL with scheme "c".
            var looksLikeScheme = url.IndexOf("://", StringComparison.Ordinal) > 1;
            if (looksLikeScheme) return null;
            if (Path.IsPathRooted(url)) return Path.GetFullPath(url);
            return baseDirectory is null ? null :
                Path.GetFullPath(Path.Combine(baseDirectory, url));
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException or
            NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------
    // OpenTimelineIO export
    // ------------------------------------------------------------------

    public static InterchangeExport ExportOtio(EditorProject project, EditorSequence sequence)
    {
        ValidateExportSourceOrigins(project, sequence);
        var context = new OtioWriter(project, sequence.Settings);
        var stack = context.Stack(sequence, "tracks", null, 0,
            new HashSet<string>(StringComparer.Ordinal));
        var settings = sequence.Settings;
        var timeline = new JsonObject
        {
            ["OTIO_SCHEMA"] = "Timeline.1",
            ["name"] = sequence.Name,
            ["global_start_time"] = context.Rt(0),
            ["metadata"] = new JsonObject
            {
                [MetadataKey] = new JsonObject
                {
                    ["version"] = 1,
                    ["sequence_id"] = sequence.Id,
                    ["width"] = settings.Width,
                    ["height"] = settings.Height,
                    ["frame_rate_numerator"] = settings.FrameRate.Numerator,
                    ["frame_rate_denominator"] = settings.FrameRate.Denominator,
                    ["drop_frame"] = settings.UsesDropFrame
                }
            },
            ["tracks"] = stack
        };
        var text = timeline.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        AddUnsupportedFeatureWarnings(sequence, context.Warnings, "OTIO");
        return new InterchangeExport(text, context.Events, context.Warnings.ToList());
    }

    private sealed class OtioWriter
    {
        private readonly EditorProject _project;
        private readonly SequenceSettings _settings;
        private readonly Dictionary<string, MediaAsset> _media;
        private readonly Dictionary<string, bool> _nestedAudio = new(StringComparer.Ordinal);
        public Warnings Warnings { get; } = new();
        public int Events { get; private set; }

        public OtioWriter(EditorProject project, SequenceSettings settings)
        {
            _project = project;
            _settings = settings;
            _media = project.Media.GroupBy(m => m.Id, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        }

        private SequenceFrameRate Rate => _settings.FrameRate;

        public JsonObject Rt(long frames) => new()
        {
            ["OTIO_SCHEMA"] = "RationalTime.1",
            ["rate"] = Rate.Value,
            ["value"] = (double)frames
        };

        private JsonObject Range(long start, long duration) => new()
        {
            ["OTIO_SCHEMA"] = "TimeRange.1",
            ["duration"] = Rt(duration),
            ["start_time"] = Rt(start)
        };

        private static JsonObject Composable(string schema, string name,
            JsonNode? sourceRange, JsonObject? metadata = null) => new()
        {
            ["OTIO_SCHEMA"] = schema,
            ["name"] = name,
            ["source_range"] = sourceRange,
            ["effects"] = new JsonArray(),
            ["markers"] = new JsonArray(),
            ["enabled"] = true,
            ["metadata"] = metadata ?? new JsonObject()
        };

        public JsonObject Stack(EditorSequence sequence, string name,
            JsonObject? sourceRange, int depth, HashSet<string> ancestors)
        {
            ancestors.Add(sequence.Id);
            var children = new JsonArray();
            var tracks = sequence.Tracks;
            var videoCount = sequence.VideoTrackCount;
            // OTIO stacks list tracks bottom-up: V1, V2…, then A1, A2….
            for (var index = videoCount - 1; index >= 0; index--)
                AddTrackLanes(children, sequence, index, "Video", tracks[index].Name,
                    tracks[index].Visible, c => true, depth, ancestors);
            for (var index = tracks.Count - 1; index >= videoCount; index--)
            {
                var mute = index < sequence.AudioTracks.Length && sequence.AudioTracks[index].Mute;
                AddTrackLanes(children, sequence, index, "Audio", tracks[index].Name,
                    !mute, c => true, depth, ancestors);
            }
            // A video clip's own soundtrack has no audio-track clip of its
            // own here; give it explicit audio tracks so it is not lost.
            for (var index = videoCount - 1; index >= 0; index--)
            {
                var source = index;
                if (!sequence.Clips.Any(c => c.TrackIndex == source &&
                        PlaysAudio(sequence, c)))
                    continue;
                AddTrackLanes(children, sequence, index, "Audio",
                    tracks[index].Name + " · embedded audio", true,
                    c => PlaysAudio(sequence, c), depth, ancestors);
            }
            ancestors.Remove(sequence.Id);

            var stack = Composable("Stack.1", name, sourceRange, new JsonObject
            {
                [MetadataKey] = new JsonObject { ["sequence_id"] = sequence.Id }
            });
            stack["children"] = children;
            var markers = (JsonArray)stack["markers"]!;
            foreach (var marker in sequence.Markers.OrderBy(m => m.Time))
                markers.Add(new JsonObject
                {
                    ["OTIO_SCHEMA"] = "Marker.2",
                    ["name"] = marker.Name,
                    ["color"] = "RED",
                    ["marked_range"] = Range(SequenceTimecode.FrameAt(marker.Time, Rate), 0),
                    ["metadata"] = new JsonObject()
                });
            return stack;
        }

        private bool PlaysAudio(EditorSequence sequence, TimelineClip clip)
        {
            if (string.IsNullOrEmpty(clip.SourceSequenceId))
                return PlaysEmbeddedAudio(sequence, clip, Asset(clip));
            if (clip.IsAudio || clip.SuppressEmbeddedAudio ||
                (!string.IsNullOrEmpty(clip.LinkGroupId) && sequence.Clips.Any(c => c.IsAudio && c.LinkGroupId == clip.LinkGroupId)))
                return false;
            if (!_nestedAudio.TryGetValue(clip.SourceSequenceId, out var hasAudio))
            {
                var child = _project.Sequences.FirstOrDefault(s => s.Id == clip.SourceSequenceId);
                _nestedAudio[clip.SourceSequenceId] = hasAudio = child is not null && _project.SequenceHasAudio(child);
            }
            return hasAudio;
        }

        private MediaAsset? Asset(TimelineClip clip) =>
            _media.TryGetValue(clip.MediaId, out var asset) ? asset : null;

        private void AddTrackLanes(JsonArray children, EditorSequence sequence,
            int trackIndex, string kind, string name, bool enabled,
            Func<TimelineClip, bool> include, int depth, HashSet<string> ancestors)
        {
            var embeddedAudio = kind == "Audio" && sequence.Tracks[trackIndex].Kind ==
                TimelineTrackKind.Video;
            var lanes = Lanes(sequence.Clips.Where(c => c.TrackIndex == trackIndex && include(c)),
                Rate, Warnings, preserveDissolves: true);
            if (lanes.Count == 0) lanes.Add(new List<Placed>());
            if (lanes.Count > 1)
                Warnings.Add("{0} track(s) had overlapping clips; the overlaps were " +
                    "placed on extra tracks named “(overlap n)”.");
            for (var lane = 0; lane < lanes.Count; lane++)
            {
                var track = Composable("Track.1",
                    lane == 0 ? name : $"{name} (overlap {lane + 1})", null);
                track["kind"] = kind;
                track["enabled"] = enabled;
                var items = new JsonArray();
                // Standard OTIO puts clips end to end and lets a Transition
                // borrow handle frames either side of the cut. An in-app
                // dissolve overlaps two clips instead, so place the cut
                // mid-overlap: the outgoing clip is trimmed back to the cut
                // (out_offset of its tail becomes a handle) and the incoming
                // clip starts at the cut (in_offset of its head becomes a
                // handle). Track time then matches the editor exactly.
                var placedClips = lanes[lane];
                var headTrim = new long[placedClips.Count];
                var tailTrim = new long[placedClips.Count];
                for (var i = 1; i < placedClips.Count; i++)
                {
                    var overlap = placedClips[i - 1].End - placedClips[i].Start;
                    if (overlap <= 0) continue;
                    headTrim[i] = overlap / 2;
                    tailTrim[i - 1] = overlap - headTrim[i];
                }
                long cursor = 0;
                for (var i = 0; i < placedClips.Count; i++)
                {
                    var placed = placedClips[i];
                    var start = placed.Start + headTrim[i];
                    var end = placed.End - tailTrim[i];
                    if (start > cursor)
                        items.Add(Composable("Gap.1", "", Range(0, start - cursor)));
                    var transferred = headTrim[i] > 0 || (i > 0 &&
                        placedClips[i - 1].End > placed.Start);
                    if (transferred)
                    {
                        items.Add(new JsonObject
                        {
                            ["OTIO_SCHEMA"] = "Transition.1",
                            ["name"] = "Cross Dissolve",
                            ["transition_type"] = "SMPTE_Dissolve",
                            ["in_offset"] = Rt(headTrim[i]),
                            ["out_offset"] = Rt(tailTrim[i - 1]),
                            ["metadata"] = new JsonObject(),
                            ["enabled"] = true
                        });
                    }
                    items.Add(Item(sequence, placed.Clip, end - start, headTrim[i],
                        embeddedAudio, depth, ancestors, transferred));
                    cursor = end;
                }
                track["children"] = items;
                children.Add(track);
            }
        }

        /// <param name="headTrim">Timeline frames removed from the clip's
        /// head because a transition before it uses them as a handle.</param>
        private JsonObject Item(EditorSequence sequence, TimelineClip clip,
            long duration, long headTrim, bool embeddedAudio, int depth,
            HashSet<string> ancestors, bool transferredDissolve)
        {
            Events++;
            if (HasTransitionOrFade(clip) && !embeddedAudio &&
                (!transferredDissolve || clip.VideoFadeOut > 0 ||
                 clip.AudioFadeIn > 0 || clip.AudioFadeOut > 0))
                Warnings.Add("{0} clip(s) have fades or transitions not fully " +
                    "represented as standard OTIO dissolves.");
            var metadata = new JsonObject
            {
                [MetadataKey] = new JsonObject
                {
                    ["clip_id"] = clip.Id,
                    ["link_group_id"] = clip.LinkGroupId
                }
            };

            if (!string.IsNullOrEmpty(clip.SourceSequenceId))
            {
                var nested = _project.Sequences.FirstOrDefault(s => s.Id == clip.SourceSequenceId);
                if (nested is null || depth >= MaxNestingDepth || ancestors.Contains(nested.Id))
                {
                    Warnings.Add("{0} nested clip(s) referenced a missing sequence and became gaps.");
                    return Composable("Gap.1", clip.Name, Range(0, duration));
                }
                if (clip.TimeRemap.Enabled)
                    Warnings.Add("{0} speed change(s) on nested clips were not exported.");
                var instance = Stack(nested, clip.Name,
                    Range(SequenceTimecode.FrameAt(clip.SourceIn, Rate) + headTrim,
                        duration), depth + 1, ancestors);
                // Audio is exported separately for both explicit and embedded
                // nested sound. Mark the picture instance as picture-only.
                ((JsonObject)((JsonObject)instance["metadata"]!)[MetadataKey]!)["suppress_embedded_audio"] =
                    !clip.IsAudio && !embeddedAudio;
                return instance;
            }

            if (clip.Title is not null || clip.IsAdjustmentLayer)
            {
                Warnings.Add(clip.Title is not null
                    ? "{0} title clip(s) were exported as placeholders without their graphics."
                    : "{0} adjustment layer(s) were exported as placeholders without their effects.");
                var generated = Composable("Clip.1", clip.Name, Range(0, duration), metadata);
                generated["media_reference"] = new JsonObject
                {
                    ["OTIO_SCHEMA"] = "GeneratorReference.1",
                    ["name"] = clip.Name,
                    ["generator_kind"] = clip.Title is not null
                        ? TitleGeneratorKind : AdjustmentGeneratorKind,
                    ["parameters"] = new JsonObject(),
                    ["available_range"] = null,
                    ["metadata"] = new JsonObject()
                };
                return generated;
            }

            var asset = Asset(clip);
            var timing = ClipTiming(clip, duration, Rate, Warnings);
            var offset = asset is null ? 0 : SourceTimecodeFrames(asset, _settings);
            // A reversed clip's exported start is already its lowest source
            // frame, so trimming its head never moves that start.
            var sourceShift = timing.Freeze || timing.Speed <= 0 ? 0 :
                (long)Math.Round(headTrim * timing.Speed);
            var item = Composable("Clip.1", clip.Name,
                Range(offset + timing.SourceStart + sourceShift, duration), metadata);
            if (asset is null)
            {
                Warnings.Add("{0} clip(s) referenced media missing from the project.");
                item["media_reference"] = new JsonObject
                {
                    ["OTIO_SCHEMA"] = "MissingReference.1",
                    ["name"] = clip.Name,
                    ["available_range"] = null,
                    ["metadata"] = new JsonObject()
                };
            }
            else
            {
                item["media_reference"] = new JsonObject
                {
                    ["OTIO_SCHEMA"] = "ExternalReference.1",
                    ["name"] = asset.Name,
                    ["target_url"] = FileUrl(asset.FilePath),
                    ["available_range"] = asset.IsStillImage ? null : Range(offset,
                        Math.Max(1, SequenceTimecode.FrameAt(asset.DurationSeconds, Rate))),
                    ["metadata"] = new JsonObject()
                };
            }
            if (timing.Freeze)
                ((JsonArray)item["effects"]!).Add(new JsonObject
                {
                    ["OTIO_SCHEMA"] = "FreezeFrame.1",
                    ["name"] = "",
                    ["effect_name"] = "FreezeFrame",
                    ["time_scalar"] = 0.0,
                    ["metadata"] = new JsonObject()
                });
            else if (Math.Abs(timing.Speed - 1) > 1e-6)
                ((JsonArray)item["effects"]!).Add(new JsonObject
                {
                    ["OTIO_SCHEMA"] = "LinearTimeWarp.1",
                    ["name"] = "",
                    ["effect_name"] = "LinearTimeWarp",
                    ["time_scalar"] = Math.Round(timing.Speed, 6),
                    ["metadata"] = new JsonObject()
                });
            return item;
        }
    }

    // ------------------------------------------------------------------
    // CMX3600 EDL export
    // ------------------------------------------------------------------

    /// <summary>
    /// CMX3600 has one picture track, so the EDL holds the lowest video track
    /// (V1). Clips that play their own soundtrack are marked "B" (picture and
    /// audio). Use OTIO for multi-track timelines.
    /// </summary>
    public static InterchangeExport ExportEdl(EditorProject project, EditorSequence sequence)
    {
        ValidateExportSourceOrigins(project, sequence);
        var warnings = new Warnings();
        var settings = sequence.Settings;
        var rate = settings.FrameRate;
        var media = project.Media.GroupBy(m => m.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var primary = sequence.VideoTrackCount - 1;
        var output = new StringBuilder();
        var title = new string(sequence.Name.Where(ch => !char.IsControl(ch)).ToArray());
        output.Append("TITLE: ").Append(title.Length == 0 ? "Sequence" : title).Append("\r\n");
        output.Append("FCM: ").Append(settings.UsesDropFrame ? "DROP FRAME" : "NON-DROP FRAME")
            .Append("\r\n");
        output.Append(CultureInfo.InvariantCulture, $"* CRYPTICVIDEO RATE: {rate.Numerator}/{rate.Denominator}\r\n\r\n");

        var lanes = primary < 0 ? new List<List<Placed>>() :
            Lanes(sequence.Clips.Where(c => c.TrackIndex == primary), rate,
                warnings, preserveDissolves: true);
        var overlapping = lanes.Skip(1).Sum(lane => lane.Count);
        if (overlapping > 0)
            warnings.Add($"{overlapping} overlapping clip(s) on V1 were left out.");
        var omitted = sequence.Clips.Count(c => c.TrackIndex != primary);
        var events = 0;
        var reels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long previousEnd = 0;
        string Tc(long frame) => SequenceTimecode.FormatFrame(frame, settings);

        foreach (var placed in lanes.FirstOrDefault() ?? new List<Placed>())
        {
            var clip = placed.Clip;
            var duration = placed.End - placed.Start;
            string name;
            string? file = null;
            Timing timing;
            long offset = 0;
            var channel = "V";
            if (!string.IsNullOrEmpty(clip.SourceSequenceId))
            {
                var nested = project.Sequences.FirstOrDefault(s => s.Id == clip.SourceSequenceId);
                name = nested?.Name ?? clip.Name;
                timing = new(SequenceTimecode.FrameAt(clip.SourceIn, rate), duration, 1, false);
                warnings.Add("{0} nested sequence clip(s) are listed by sequence name only.");
            }
            else if (clip.Title is not null || clip.IsAdjustmentLayer)
            {
                warnings.Add("{0} title or adjustment clip(s) on V1 were left out.");
                continue;
            }
            else
            {
                media.TryGetValue(clip.MediaId, out var asset);
                if (asset is null)
                    warnings.Add("{0} clip(s) referenced media missing from the project.");
                name = asset?.Name ?? clip.Name;
                file = asset is null ? null : Path.GetFullPath(asset.FilePath);
                timing = ClipTiming(clip, duration, rate, warnings);
                offset = asset is null ? 0 : SourceTimecodeFrames(asset, settings);
                if (PlaysEmbeddedAudio(sequence, clip, asset)) channel = "B";
            }
            var overlap = Math.Max(0, previousEnd - placed.Start);
            var fadeFrames = SequenceTimecode.FrameAt(clip.VideoFadeIn, rate);
            var dissolve = overlap > 0 && fadeFrames >= overlap &&
                clip.VideoTransition == VideoTransitionKind.Dissolve &&
                overlap <= 999;
            if (HasTransitionOrFade(clip) && (!dissolve ||
                clip.VideoFadeOut > 0 || clip.AudioFadeIn > 0 ||
                clip.AudioFadeOut > 0))
                warnings.Add("{0} clip(s) have fades/transitions that " +
                    "cannot be fully represented by CMX3600.");
            var transition = dissolve
                ? "D " + overlap.ToString("000", CultureInfo.InvariantCulture)
                : "C";
            events++;
            string reel = "AX";
            if (file is not null && !reels.TryGetValue(file, out reel!))
                reels.Add(file, reel = FormattableString.Invariant($"R{reels.Count + 1:0000000}"));
            var sourceIn = offset + timing.SourceStart;
            var sourceOut = sourceIn + (timing.Freeze ? 0 : timing.SourceFrames);
            output.Append(CultureInfo.InvariantCulture,
                $"{events:000}  {reel,-8} {channel,-5} {transition,-8} " +
                $"{Tc(sourceIn)} {Tc(sourceOut)} " +
                $"{Tc(placed.Start)} {Tc(placed.End)}\r\n");
            previousEnd = placed.End;
            if (timing.Freeze || Math.Abs(timing.Speed - 1) > 1e-6)
            {
                // M2 lines carry the playback rate in source frames per second.
                var fps = timing.Speed * rate.Value;
                output.Append(CultureInfo.InvariantCulture,
                    $"M2   {reel,-8} {fps.ToString("000.0", CultureInfo.InvariantCulture)}" +
                    $"                {Tc(sourceIn)}\r\n");
            }
            output.Append("* FROM CLIP NAME: ").Append(Comment(name)).Append("\r\n");
            if (file is not null)
                output.Append("* SOURCE FILE: ").Append(Comment(file)).Append("\r\n");
            output.Append("\r\n");
        }

        if (omitted > 0)
            warnings.Add($"{omitted} clip(s) on other tracks are not in the EDL " +
                "(CMX3600 holds one picture track); export OTIO or XML for every track.");
        AddUnsupportedFeatureWarnings(sequence, warnings, "EDL");
        return new InterchangeExport(output.ToString(), events, warnings.ToList());

        static string Comment(string text) =>
            new(text.Where(ch => ch is not ('\r' or '\n')).ToArray());
    }

    // ------------------------------------------------------------------
    // OpenTimelineIO import
    // ------------------------------------------------------------------

    internal sealed class ImportPlan
    {
        public string Name { get; init; } = "";
        public SequenceFrameRate? FrameRate { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public bool DropFrame { get; init; }
        public StackPlan Root { get; init; } = new();
        public List<string> Warnings { get; } = new();
    }

    internal sealed class StackPlan
    {
        public string Name { get; set; } = "";
        public string Key { get; set; } = "";
        public List<TrackPlan> Video { get; } = new(); // bottom (V1) first
        public List<TrackPlan> Audio { get; } = new(); // A1 first
        public List<(double Time, string Name)> Markers { get; } = new();
        public double Duration => Video.Concat(Audio)
            .Select(t => t.Duration).DefaultIfEmpty(0).Max();
    }

    internal sealed class TrackPlan
    {
        public string Name { get; set; } = "";
        public bool Enabled { get; set; } = true;
        public List<ItemPlan> Items { get; } = new();
        public double Duration { get; set; }
    }

    /// <summary>One clip: Start/Duration in sequence seconds, SourceStart in
    /// the media's own time space (which may begin at its timecode).</summary>
    internal sealed record ItemPlan(string Name, double Start, double Duration,
        double SourceStart, string? MediaPath, StackPlan? Nested,
        double Speed, bool Freeze, double? AvailableStart, double? AvailableDuration,
        VideoTransitionKind VideoTransition = VideoTransitionKind.None,
        double VideoFadeIn = 0,
        AudioTransitionKind AudioTransition = AudioTransitionKind.None,
        double AudioFadeIn = 0, double Opacity = 1, double VolumeDb = 0,
        bool? SuppressEmbeddedAudio = null, double Zoom = 1, double Rotation = 0,
        double XHeightFraction = 0, double YHeightFraction = 0, string? OfflineIdentity = null,
        bool UnresolvedTimecode = false, bool SingleAudioStreamRequired = false,
        int? RequiredAudioChannels = null, bool RequireFullSourceRange = false);

    internal sealed record SourceRequirement(double SourceStart, double Duration, double Speed,
        bool Freeze, double? AvailableStart, SequenceFrameRate? FrameRate, bool UnresolvedTimecode = false,
        bool SingleAudioStreamRequired = false, int? RequiredAudioChannels = null);

    internal sealed record MediaNeed(string Path, bool OnVideo, bool OnAudio,
        double RequiredSeconds, double? SourceTimecodeSeconds = null, string? OfflineIdentity = null,
        IReadOnlyList<SourceRequirement>? Requirements = null);

    public static ImportPlan ParseOtio(string json, string? baseDirectory)
    {
        var plans = ParseOtioCompositions(json, baseDirectory);
        if (plans.Count > 1)
            plans[0].Warnings.Add($"OTIO contains {plans.Count} compositions; this single-plan caller selected the first.");
        return plans[0];
    }

    public static IReadOnlyList<ImportPlan> ParseOtioCompositions(string json, string? baseDirectory,
        bool preserveAafOffline = false, string? sourceDocument = null)
    {
        if (Encoding.UTF8.GetByteCount(json) > MaxImportBytes)
            throw new InvalidDataException("The OTIO file is larger than 64 MB.");
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions
            {
                MaxDepth = 1024, AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The file is not valid OTIO JSON: " + ex.Message);
        }
        var timelines = FindTimelines(root as JsonObject).Take(129).ToArray();
        if (timelines.Length == 0 || timelines.Length > 128)
            throw new InvalidDataException("The file must contain between 1 and 128 OTIO compositions.");
        var reader = new OtioReader(baseDirectory, preserveAafOffline, sourceDocument);
        var plans = new List<ImportPlan>();
        foreach (var timeline in timelines)
        {
            reader.BeginComposition();
            plans.Add(ParseComposition(timeline, reader));
        }
        return plans;
    }

    private static ImportPlan ParseComposition(JsonObject timeline, OtioReader reader)
    {
        JsonObject? tracks;
        string name;
        if (Schema(timeline) == "Stack")
        {
            tracks = timeline;
            name = Text(timeline, "name");
        }
        else
        {
            tracks = timeline["tracks"] as JsonObject ??
                throw new InvalidDataException("The OTIO timeline has no tracks.");
            name = Text(timeline, "name");
        }
        var stack = reader.Stack(tracks, 0);
        var meta = (timeline["metadata"] as JsonObject)?[MetadataKey] as JsonObject;
        SequenceFrameRate? rate = null;
        if (meta is not null && Int(meta, "frame_rate_numerator") is { } n &&
            Int(meta, "frame_rate_denominator") is { } d && d > 0)
        {
            var exact = new SequenceFrameRate(n, d);
            if (exact.IsValid) rate = exact;
        }
        // Prefer the timeline's own rate; media ranges may use their source rate.
        var timelineRate = Number(timeline["global_start_time"], "rate") ?? reader.FirstRate;
        rate ??= timelineRate is { } r ? SequenceFrameRate.Nearest(r) : null;
        var plan = new ImportPlan
        {
            Name = name,
            FrameRate = rate,
            Width = meta is null ? 0 : Int(meta, "width") ?? 0,
            Height = meta is null ? 0 : Int(meta, "height") ?? 0,
            DropFrame = meta?["drop_frame"] is JsonValue df && df.TryGetValue<bool>(out var b) && b,
            Root = stack
        };
        plan.Warnings.AddRange(reader.Warnings.ToList());
        if (timelineRate is { } first && rate is null)
            plan.Warnings.Add($"The OTIO frame rate ({first:0.###} fps) is not a standard " +
                "sequence rate; the current sequence frame rate was used.");
        return plan;
    }

    private static IEnumerable<JsonObject> FindTimelines(JsonObject? node, int depth = 0)
    {
        if (depth > MaxNestingDepth) throw new InvalidDataException("OTIO collection is nested too deeply.");
        if (node is null) yield break;
        var schema = Schema(node);
        if (schema is "Timeline" or "Stack") { yield return node; yield break; }
        if (schema == "SerializableCollection" && node["children"] is JsonArray children)
            foreach (var child in children)
                foreach (var timeline in FindTimelines(child as JsonObject, depth + 1))
                    yield return timeline;
    }

    private static string Schema(JsonObject? node)
    {
        var text = node?["OTIO_SCHEMA"] is JsonValue value &&
            value.TryGetValue<string>(out var s) ? s : "";
        var dot = text.IndexOf('.');
        return dot < 0 ? text : text[..dot];
    }

    private static string Text(JsonObject? node, string key) =>
        node?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    private static int? Int(JsonObject node, string key) =>
        node[key] is JsonValue value && value.TryGetValue<double>(out var number) &&
        double.IsFinite(number) && number is >= int.MinValue and <= int.MaxValue
            ? (int)Math.Round(number) : null;

    private static double? Number(JsonNode? node, string key) =>
        node is JsonObject owner && owner[key] is JsonValue value && value.TryGetValue<double>(out var number) &&
        double.IsFinite(number) ? number : null;

    private sealed class OtioReader
    {
        private readonly string? _baseDirectory;
        public Warnings Warnings { get; private set; } = new();
        public double? FirstRate { get; private set; }
        private int _stacks;
        private int _events;

        private readonly bool _preserveAafOffline;
        private readonly string _sourceDocument;
        private readonly string _offlineSession = Guid.NewGuid().ToString("N");
        private int _offlineSerial;
        private readonly Dictionary<string, string> _offlinePaths = new(StringComparer.Ordinal);
        public OtioReader(string? baseDirectory, bool preserveAafOffline, string? sourceDocument)
        {
            _baseDirectory = baseDirectory;
            _preserveAafOffline = preserveAafOffline;
            _sourceDocument = sourceDocument ?? Guid.NewGuid().ToString("N");
        }

        public void BeginComposition()
        {
            Warnings = new Warnings();
            FirstRate = null;
        }

        private (string Path, string Identity) OfflineReference(JsonObject clip, JsonObject? reference)
        {
            var metadata = (reference?["metadata"] as JsonObject)?["AAF"] as JsonObject;
            var clipMetadata = (clip["metadata"] as JsonObject)?["AAF"] as JsonObject;
            string Identity(JsonObject? m) => new[] { "MobID", "MobId", "SourceID", "SourceMobID" }
                .Select(key => Text(m, key)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";
            var identity = Identity(metadata);
            if (identity.Length == 0) identity = Identity(clipMetadata);
            var name = Text(reference, "name");
            if (name.Length == 0) name = Text(clip, "name");
            var key = identity.Length > 0 ? identity : "unidentified-" + _offlineSession + "-" + (++_offlineSerial);
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                Encoding.UTF8.GetBytes(_sourceDocument + "|" + key)));
            var safeName = new string(name.Where(ch => !char.IsControl(ch) &&
                !Path.GetInvalidFileNameChars().Contains(ch)).Take(100).ToArray()).Trim(' ', '.');
            if (safeName.Length == 0) safeName = "AAF source";
            if (!_offlinePaths.TryGetValue(key, out var path))
            {
                path = Path.Combine(_baseDirectory ?? Path.GetTempPath(), ".cryptic-aaf-offline",
                    digest, safeName + ".offline");
                _offlinePaths.Add(key, path);
            }
            return (path, "AAF source: " + name + "; MobID: " + key);
        }

        private double? Seconds(JsonNode? time)
        {
            var rate = Number(time, "rate");
            var value = Number(time, "value");
            if (rate is not > 0 || value is null) return null;
            FirstRate ??= rate;
            var seconds = value.Value / rate.Value;
            if (!double.IsFinite(seconds) || Math.Abs(seconds) > 172800)
                throw new InvalidDataException("OTIO time is outside the supported range.");
            return seconds;
        }

        private (double Start, double Duration)? Range(JsonNode? range)
        {
            if (range is not JsonObject) return null;
            var start = Seconds(range["start_time"]);
            var duration = Seconds(range["duration"]);
            return start is null || duration is null ? null : (start.Value, Math.Max(0, duration.Value));
        }

        public StackPlan Stack(JsonObject node, int depth)
        {
            if (depth > MaxNestingDepth)
                throw new InvalidDataException("OTIO stacks are nested too deeply.");
            if (++_stacks > 1024)
                throw new InvalidDataException("The OTIO file has more than 1024 nested stacks.");
            var stack = new StackPlan
            {
                Name = Text(node, "name"),
                Key = Text((node["metadata"] as JsonObject)?[MetadataKey] as JsonObject, "sequence_id")
            };
            foreach (var child in node["children"] as JsonArray ?? new JsonArray())
            {
                if (child is not JsonObject track || Schema(track) != "Track")
                {
                    Warnings.Add("{0} item(s) directly inside a stack (not in a track) were skipped.");
                    continue;
                }
                var kind = Text(track, "kind");
                var plan = Track(track, depth);
                if (string.Equals(kind, "Audio", StringComparison.OrdinalIgnoreCase))
                    stack.Audio.Add(plan);
                else stack.Video.Add(plan);
            }
            foreach (var marker in node["markers"] as JsonArray ?? new JsonArray())
                if (Range((marker as JsonObject)?["marked_range"]) is { } range)
                    stack.Markers.Add((range.Start, Text(marker as JsonObject, "name")));
            return stack;
        }

        private TrackPlan Track(JsonObject node, int depth)
        {
            var track = new TrackPlan
            {
                Name = Text(node, "name"),
                Enabled = node["enabled"] is not JsonValue e || !e.TryGetValue<bool>(out var on) || on
            };
            double cursor = 0;
            double pendingHead = 0;
            double pendingOverlap = 0;
            bool pendingDissolve = false;
            // Index of the item ending exactly at the cursor, if any; a
            // following transition extends it into its tail handle.
            var lastAdjacent = -1;
            foreach (var child in node["children"] as JsonArray ?? new JsonArray())
            {
                if (child is not JsonObject item) continue;
                if (++_events > 100000) throw new InvalidDataException("OTIO contains more than 100,000 events.");
                var schema = Schema(item);
                if (schema == "Transition")
                {
                    // Standard OTIO: items stay end to end and the transition
                    // spans [cut - in_offset, cut + out_offset]. The incoming
                    // item starts in_offset early (head handle) and the
                    // outgoing item runs out_offset late (tail handle). The
                    // editor models that as an overlap of in + out.
                    var head = Seconds(item["in_offset"]) ?? 0;
                    var tail = Seconds(item["out_offset"]) ?? 0;
                    if (head < 0 || tail < 0 || !double.IsFinite(head + tail) ||
                        head + tail > 3600 || head > cursor + 1e-6)
                    {
                        Warnings.Add("{0} invalid OTIO transition(s) were ignored.");
                        continue;
                    }
                    if (lastAdjacent >= 0)
                    {
                        var previous = track.Items[lastAdjacent];
                        var room = TailHandle(previous);
                        if (tail > room + 1e-6)
                        {
                            Warnings.Add("{0} OTIO transition(s) needed more source " +
                                "media after the outgoing clip than exists; they were shortened.");
                            tail = room;
                        }
                        track.Items[lastAdjacent] = previous with
                        {
                            Duration = previous.Duration + tail
                        };
                    }
                    else tail = 0;
                    pendingHead = head;
                    pendingOverlap = head + tail;
                    var transitionType = Text(item, "transition_type");
                    pendingDissolve = transitionType is "SMPTE_Dissolve" or
                        "SMPTE_DISSOLVE" or "Dissolve";
                    if (!pendingDissolve)
                        Warnings.Add("{0} unsupported OTIO transition(s) " +
                            "kept their edit timing but need manual effects.");
                    continue;
                }
                var range = Range(item["source_range"]);
                var reference = schema == "Clip" ? MediaReference(item) : null;
                var available = Range(reference?["available_range"]);
                double duration;
                if (range is { } r) duration = r.Duration;
                else if (schema == "Stack")
                    duration = -1; // measured after parsing
                else duration = available?.Duration ?? 0;

                var enabled = item["enabled"] is not JsonValue ev ||
                    !ev.TryGetValue<bool>(out var isOn) || isOn;
                var countBefore = track.Items.Count;
                switch (schema)
                {
                    case "Gap":
                        break;
                    case "Stack":
                    {
                        var nested = Stack(item, depth + 1);
                        if (duration < 0) duration = nested.Duration;
                        if (nested.Name.Length == 0) nested.Name = Text(item, "name");
                        if (enabled && duration > 0)
                        {
                            var nestedStart = range?.Start ?? 0;
                            var lead = HeadHandle(nestedStart, 0, 1, false);
                            var instanceMeta = (item["metadata"] as JsonObject)?[MetadataKey] as JsonObject;
                            bool? suppress = instanceMeta?["suppress_embedded_audio"] is JsonValue flag &&
                                flag.TryGetValue<bool>(out var value) ? value : null;
                            track.Items.Add(new ItemPlan(Name(item, "Nested sequence"),
                                cursor - lead, duration + lead, nestedStart - lead, null,
                                nested, 1, false, null, null,
                                VideoTransition: pendingDissolve && pendingOverlap > 0
                                    ? VideoTransitionKind.Dissolve : VideoTransitionKind.None,
                                VideoFadeIn: pendingDissolve ? pendingOverlap : 0,
                                SuppressEmbeddedAudio: suppress));
                        }
                        break;
                    }
                    case "Clip":
                    {
                        if (!enabled)
                        {
                            Warnings.Add("{0} disabled clip(s) were skipped.");
                            break;
                        }
                        var path = ReferencePath(reference);
                        string? offlineIdentity = null;
                        if (path is null && _preserveAafOffline && Schema(reference) != "GeneratorReference")
                        {
                            (path, offlineIdentity) = OfflineReference(item, reference);
                            Warnings.Add("{0} AAF clip(s) without usable media locators retained as offline edits.");
                        }
                        if (path is null)
                        {
                            Warnings.Add(Schema(reference) == "GeneratorReference"
                                ? "{0} generated clip(s) (titles, solids, adjustment layers) were left as gaps."
                                : "{0} clip(s) without a local media file were left as gaps.");
                            break;
                        }
                        var (speed, freeze) = Speed(item);
                        var sourceStart = range?.Start ?? available?.Start ?? 0;
                        var lead = HeadHandle(sourceStart, available?.Start ?? 0,
                            speed, freeze);
                        track.Items.Add(new ItemPlan(Name(item, Path.GetFileName(path)),
                            cursor - lead, duration + lead,
                            sourceStart - (freeze ? 0 : lead * speed), path, null,
                            speed, freeze, available?.Start, available?.Duration,
                            VideoTransition: pendingDissolve && pendingOverlap > 0
                                ? VideoTransitionKind.Dissolve : VideoTransitionKind.None,
                            VideoFadeIn: pendingDissolve ? pendingOverlap : 0,
                            AudioTransition: pendingDissolve && pendingOverlap > 0
                                ? AudioTransitionKind.Crossfade : AudioTransitionKind.None,
                            AudioFadeIn: pendingDissolve ? pendingOverlap : 0, OfflineIdentity: offlineIdentity));
                        break;
                    }
                    default:
                        Warnings.Add("{0} unsupported OTIO item(s) were left as gaps.");
                        break;
                }
                lastAdjacent = track.Items.Count > countBefore ? track.Items.Count - 1 : -1;
                cursor += Math.Max(0, duration);
                if (!double.IsFinite(cursor) || cursor > 86400)
                    throw new InvalidDataException("OTIO track exceeds 24 hours.");
                pendingHead = 0;
                pendingOverlap = 0;
                pendingDissolve = false;
            }
            track.Duration = cursor;
            return track;

            // Seconds the incoming item can start early, limited by the
            // media before its in point when the available range is known.
            double HeadHandle(double sourceStart, double availableStart,
                double speed, bool freeze)
            {
                if (pendingHead <= 0) return 0;
                var lead = pendingHead;
                if (!freeze && speed > 0)
                {
                    var room = Math.Max(0, (sourceStart - availableStart) / speed);
                    if (lead > room + 1e-6)
                    {
                        Warnings.Add("{0} OTIO transition(s) needed more source " +
                            "media before the incoming clip than exists; they were shortened.");
                        pendingOverlap -= lead - room;
                        lead = room;
                    }
                }
                return lead;
            }
        }

        /// <summary>Seconds an outgoing item can run past its out point.</summary>
        private static double TailHandle(ItemPlan item)
        {
            if (item.Freeze || item.Nested is not null ||
                item.AvailableDuration is not { } length || item.Speed <= 0)
                return double.PositiveInfinity;
            var end = item.SourceStart + item.Duration * item.Speed;
            var limit = (item.AvailableStart ?? 0) + length;
            return Math.Max(0, (limit - end) / item.Speed);
        }

        private static string Name(JsonObject item, string fallback)
        {
            var name = Text(item, "name").Trim();
            return name.Length == 0 ? fallback : name;
        }

        private static JsonObject? MediaReference(JsonObject clip)
        {
            if (clip["media_references"] is JsonObject references)
            {
                // Explicit identity is authoritative, including when it is
                // malformed. Never substitute a proxy or another recording.
                if (clip.ContainsKey("active_media_reference_key"))
                {
                    var key = Text(clip, "active_media_reference_key");
                    if (key.Length == 0 || references[key] is not JsonObject selected)
                        throw new InvalidDataException("OTIO clip '" + Name(clip, "Unnamed") +
                            "' has an invalid active media reference key.");
                    return selected;
                }
                if (references["DEFAULT_MEDIA"] is JsonObject standard) return standard;
                if (references.Count == 1 && references.First().Value is JsonObject only) return only;
                if (references.Count == 0) return null;
                throw new InvalidDataException("OTIO clip '" + Name(clip, "Unnamed") +
                    "' has multiple media references but no unambiguous active reference.");
            }
            return clip["media_reference"] as JsonObject;
        }

        private string? ReferencePath(JsonObject? reference)
        {
            if (Schema(reference) != "ExternalReference") return null;
            return LocalPathFromUrl(Text(reference, "target_url"), _baseDirectory);
        }

        private (double Speed, bool Freeze) Speed(JsonObject item)
        {
            var speed = 1.0;
            foreach (var effect in item["effects"] as JsonArray ?? new JsonArray())
            {
                var schema = Schema(effect as JsonObject);
                if (schema == "FreezeFrame") return (0, true);
                if (schema == "LinearTimeWarp" && Number(effect, "time_scalar") is { } scalar)
                    speed *= scalar;
                else Warnings.Add("{0} clip effect(s) other than speed changes were ignored.");
            }
            if (!double.IsFinite(speed) || Math.Abs(speed) > 1000)
                throw new InvalidDataException("Invalid OTIO speed multiplier.");
            if (Math.Abs(speed) < 1e-9) return (0, true);
            return (speed, false);
        }
    }

    /// <summary>Every media file the plan references, with the stream kinds
    /// and minimum length a placeholder needs if the file is offline.</summary>
    public static IReadOnlyList<MediaNeed> MediaNeeds(ImportPlan plan)
    {
        ValidateStackGraph(plan.Root);
        var visited = new HashSet<StackPlan>(ReferenceEqualityComparer.Instance);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var needs = new Dictionary<string, MediaNeed>(StringComparer.OrdinalIgnoreCase);
        var ranges = new Dictionary<string, List<SourceRequirement>>(StringComparer.OrdinalIgnoreCase);
        void Visit(StackPlan stack)
        {
            if (!visited.Add(stack) || (stack.Key.Length > 0 && !keys.Add(stack.Key))) return;
            foreach (var (track, video) in stack.Video.Select(t => (t, true))
                .Concat(stack.Audio.Select(t => (t, false))))
                foreach (var item in track.Items)
                {
                    if (item.Nested is not null)
                    {
                        Visit(item.Nested);
                        continue;
                    }
                    if (item.MediaPath is null) continue;
                    if (!ranges.TryGetValue(item.MediaPath, out var sourceRanges))
                        ranges.Add(item.MediaPath, sourceRanges = new List<SourceRequirement>());
                    sourceRanges.Add(new SourceRequirement(item.SourceStart, item.Duration, item.Speed,
                        item.Freeze, item.AvailableStart, plan.FrameRate, item.UnresolvedTimecode, item.SingleAudioStreamRequired, item.RequiredAudioChannels));
                    var end = item.SourceStart - (item.AvailableStart ?? 0) +
                        (item.Freeze ? 1 / (plan.FrameRate ?? SequenceFrameRate.Fps25).Value : item.Duration * Math.Abs(item.Speed));
                    var required = Math.Max(end, item.AvailableDuration ?? 0);
                    needs[item.MediaPath] = needs.TryGetValue(item.MediaPath, out var old)
                        ? old with
                        {
                            OnVideo = old.OnVideo || video,
                            OnAudio = old.OnAudio || !video,
                            RequiredSeconds = Math.Max(old.RequiredSeconds, required),
                            SourceTimecodeSeconds = old.SourceTimecodeSeconds == item.AvailableStart
                                ? old.SourceTimecodeSeconds : null
                        }
                        : new MediaNeed(item.MediaPath, video, !video, required, item.AvailableStart, item.OfflineIdentity);
                }
        }
        Visit(plan.Root);
        return needs.Values.Select(n => n with { Requirements = ranges[n.Path] }).ToArray();
    }

    /// <summary>
    /// Adds the imported timeline to the project as a new sequence (plus one
    /// sequence per distinct nested stack) and returns it. Media must already
    /// be resolved: <paramref name="media"/> maps each plan path to an asset
    /// in the project. Nothing is added if the sequence limit would be hit.
    /// </summary>
    public static EditorSequence BuildSequences(EditorProject project, ImportPlan plan,
        IReadOnlyDictionary<string, MediaAsset> media, SequenceSettings fallback,
        List<string> warnings)
    {
        var stacks = ValidateStackGraph(plan.Root);
        if (project.Sequences.Count + stacks > 128)
            throw new InvalidOperationException(
                $"Importing needs {stacks} new sequence(s); a project supports at most 128.");
        var settings = fallback with
        {
            FrameRate = plan.FrameRate ?? fallback.FrameRate,
            DropFrame = plan.FrameRate is null ? fallback.DropFrame : plan.DropFrame,
            Width = plan.Width > 0 ? plan.Width : fallback.Width,
            Height = plan.Height > 0 ? plan.Height : fallback.Height
        };
        if (!SequenceSettings.IsValid(settings))
            settings = fallback with { FrameRate = settings.FrameRate, DropFrame = settings.DropFrame };
        if (!SequenceSettings.IsValid(settings)) settings = fallback;
        var builder = new SequenceBuilder(project, media, settings);
        try
        {
            var root = builder.Build(plan.Root, SequenceName(plan.Name, "Imported timeline"));
            warnings.AddRange(builder.Warnings.ToList());
            return root;
        }
        catch
        {
            // Direct service callers also get transaction semantics.
            foreach (var created in builder.Created.AsEnumerable().Reverse())
                project.Sequences.Remove(created);
            throw;
        }
    }

    // Validate all occurrences, not just the first use of a sequence_id.
    // A stack's own display name/source_range describe its instance, not
    // its definition. The parent ItemPlan carries that instance geometry.
    internal static int ValidateStackGraph(StackPlan root)
    {
        var active = new HashSet<StackPlan>(ReferenceEqualityComparer.Instance);
        var activeKeys = new HashSet<string>(StringComparer.Ordinal);
        var fingerprints = new Dictionary<StackPlan, (string Hash, int Height)>(ReferenceEqualityComparer.Instance);
        var definitions = new Dictionary<string, string>(StringComparer.Ordinal);
        int count = 0, events = 0;
        string Visit(StackPlan stack, int depth)
        {
            if (depth > MaxNestingDepth || active.Contains(stack) ||
                (stack.Key.Length > 0 && activeKeys.Contains(stack.Key)))
                throw new InvalidDataException("Imported nested sequences contain a cycle or exceed the nesting limit.");
            if (fingerprints.TryGetValue(stack, out var cached))
            {
                if (depth + cached.Height > MaxNestingDepth)
                    throw new InvalidDataException("Imported nested sequences exceed the nesting limit.");
                return cached.Hash;
            }
            int height = 0;
            active.Add(stack);
            if (stack.Key.Length > 0) activeKeys.Add(stack.Key);
            object TrackDefinition(TrackPlan track)
            {
                var items = new List<object>(track.Items.Count);
                foreach (var item in track.Items)
                {
                    if (++events > 100000)
                        throw new InvalidDataException("Import contains more than 100,000 timeline edits.");
                    var child = item.Nested is null ? null : Visit(item.Nested, depth + 1);
                    if (item.Nested is not null)
                        height = Math.Max(height, 1 + fingerprints[item.Nested].Height);
                    items.Add(new { Edit = item with { Nested = null },
                        ChildKey = item.Nested?.Key, Child = child });
                }
                return new { track.Name, track.Enabled, track.Duration, Items = items };
            }
            // Hash local normalized definitions and child hashes, not the
            // full recursive subtrees at every level.
            var definition = new {
                Video = stack.Video.Select(TrackDefinition).ToArray(),
                Audio = stack.Audio.Select(TrackDefinition).ToArray(),
                Markers = stack.Markers.Select(m => new { m.Time, m.Name }).ToArray()
            };
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(definition)));
            active.Remove(stack);
            if (stack.Key.Length > 0)
            {
                activeKeys.Remove(stack.Key);
                if (definitions.TryGetValue(stack.Key, out var existing))
                {
                    if (existing != hash)
                        throw new InvalidDataException("Conflicting definitions of imported nested sequence: " + stack.Key);
                }
                else { definitions.Add(stack.Key, hash); count++; }
            }
            else count++;
            if (count > 128) throw new InvalidDataException("Import exceeds the 128-sequence limit.");
            fingerprints.Add(stack, (hash, height));
            return hash;
        }
        Visit(root, 0);
        return count;
    }

    // Absolute source coordinates from unresolved EDL placeholders cannot
    // be passed as file-relative positions (or synthetic media durations).
    // Conservatively require relink before any interchange export, including
    // AAF via OTIO and sources reached through nested sequences.
    internal static void ValidateExportSourceOrigins(EditorProject project, EditorSequence sequence)
    {
        var unresolved = project.Media.Where(m => m.InterchangeUnresolvedTimecode)
            .ToDictionary(m => m.Id, m => m.Name, StringComparer.Ordinal);
        if (unresolved.Count == 0) return;
        var sequences = project.Sequences.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<EditorSequence>();
        pending.Push(sequence);
        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current.Id)) continue;
            foreach (var clip in current.Clips)
            {
                if (unresolved.TryGetValue(clip.MediaId, out var name))
                    throw new InvalidDataException("Relink media with unresolved source timecode before exporting: " + name);
                if (!string.IsNullOrEmpty(clip.SourceSequenceId) &&
                    sequences.TryGetValue(clip.SourceSequenceId, out var child))
                    pending.Push(child);
            }
        }
    }

    private static string SequenceName(string name, string fallback)
    {
        name = new string(name.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        if (name.Length == 0) name = fallback;
        return name.Length > 128 ? name[..128] : name;
    }

    private sealed class SequenceBuilder
    {
        private readonly EditorProject _project;
        private readonly IReadOnlyDictionary<string, MediaAsset> _media;
        private readonly SequenceSettings _settings;
        private readonly Dictionary<string, EditorSequence> _byKey = new(StringComparer.Ordinal);
        private readonly Dictionary<StackPlan, EditorSequence> _byStack = new(ReferenceEqualityComparer.Instance);
        public List<EditorSequence> Created { get; } = new();
        private readonly Dictionary<string, double> _sequenceDurations = new(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> _sequenceAudio = new(StringComparer.Ordinal);
        private readonly HashSet<TimelineClip> _implicitNestedOwnership = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, MediaAsset> _assetsById;
        public Warnings Warnings { get; } = new();

        public SequenceBuilder(EditorProject project, IReadOnlyDictionary<string, MediaAsset> media,
            SequenceSettings settings)
        {
            _project = project;
            _media = media;
            _settings = settings;
            _assetsById = media.Values.GroupBy(a => a.Id, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        }

        private SequenceFrameRate Rate => _settings.FrameRate;
        private double Snap(double seconds) => SequenceTimecode.SnapSeconds(seconds, Rate);

        public EditorSequence Build(StackPlan stack, string name)
        {
            if (_byStack.TryGetValue(stack, out var same)) return same;
            if (stack.Key.Length > 0 && _byKey.TryGetValue(stack.Key, out var existing))
                return existing;
            var sequence = _project.CreateSequence(name, _settings);
            Created.Add(sequence);
            _byStack.Add(stack, sequence);
            if (stack.Key.Length > 0) _byKey[stack.Key] = sequence;

            var video = stack.Video.ToList();
            var audio = stack.Audio.ToList();
            if (video.Count == 0) video.Add(new TrackPlan { Name = "V1" });
            if (audio.Count == 0) audio.Add(new TrackPlan { Name = "A1" });
            while (video.Count + audio.Count > EditorProject.MaxTracks)
            {
                if (audio.Count > 1 && audio.Count >= video.Count) audio.RemoveAt(audio.Count - 1);
                else video.RemoveAt(video.Count - 1);
                Warnings.Add($"{{0}} track(s) beyond the {EditorProject.MaxTracks}-track limit were left out.");
            }

            // Editor order: video top-first (Vn…V1), then audio An…A1.
            var ordered = Enumerable.Range(0, video.Count).Reverse()
                .Select(i => (Plan: video[i], Kind: TimelineTrackKind.Video, Number: i + 1))
                .Concat(Enumerable.Range(0, audio.Count).Reverse()
                    .Select(i => (Plan: audio[i], Kind: TimelineTrackKind.Audio, Number: i + 1)))
                .ToArray();
            sequence.Tracks = ordered.Select(t => new TimelineTrack(
                Guid.NewGuid().ToString("N"), TrackName(t.Plan.Name, t.Kind, t.Number), t.Kind,
                Visible: t.Kind != TimelineTrackKind.Video || t.Plan.Enabled)).ToList();
            sequence.LockedTracks = new bool[ordered.Length];
            sequence.AudioTracks = ordered.Select(t => new AudioTrackSettings(
                Mute: t.Kind == TimelineTrackKind.Audio && !t.Plan.Enabled)).ToArray();

            var hasAudioClips = audio.Any(t => t.Items.Count > 0);
            for (var index = 0; index < ordered.Length; index++)
                foreach (var item in ordered[index].Plan.Items)
                    AddClip(sequence, item, index,
                        ordered[index].Kind == TimelineTrackKind.Audio, hasAudioClips);
            // Separate audio owns an overlapping use of the same nested
            // soundtrack, including J/L cuts. Unrelated later uses remain
            // audible. Explicit per-instance metadata takes precedence.
            var audioChildren = sequence.Clips.Where(c => c.IsAudio && !string.IsNullOrEmpty(c.SourceSequenceId))
                .GroupBy(c => c.SourceSequenceId!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g =>
                {
                    var intervals = new List<(double Start, double End)>();
                    foreach (var clip in g.OrderBy(c => c.Start))
                    {
                        var end = clip.Start + clip.Duration;
                        if (intervals.Count > 0 && clip.Start <= intervals[^1].End)
                            intervals[^1] = (intervals[^1].Start, Math.Max(intervals[^1].End, end));
                        else intervals.Add((clip.Start, end));
                    }
                    return intervals;
                }, StringComparer.Ordinal);
            foreach (var picture in sequence.Clips.Where(c => !c.IsAudio && _implicitNestedOwnership.Contains(c)))
            {
                if (!audioChildren.TryGetValue(picture.SourceSequenceId!, out var intervals)) continue;
                int lo = 0, hi = intervals.Count;
                while (lo < hi)
                {
                    int mid = lo + (hi - lo) / 2;
                    if (intervals[mid].End <= picture.Start + 1e-7) lo = mid + 1;
                    else hi = mid;
                }
                picture.SuppressEmbeddedAudio = lo < intervals.Count &&
                    intervals[lo].Start < picture.Start + picture.Duration - 1e-7;
            }
            LinkPairs(sequence);
            _sequenceDurations.Add(sequence.Id, sequence.DurationSeconds);
            // Match the renderer's stream capability test, including audio
            // supplied by a nested child or by an unlinked picture clip.
            // Mute state does not remove the underlying audio stream.
            var linkedAudio = sequence.Clips.Where(c => c.IsAudio && !string.IsNullOrEmpty(c.LinkGroupId))
                .Select(c => c.LinkGroupId).ToHashSet(StringComparer.Ordinal);
            _sequenceAudio.Add(sequence.Id, sequence.Clips.Any(c =>
            {
                if (!c.IsAudio && (c.SuppressEmbeddedAudio ||
                    (!string.IsNullOrEmpty(c.LinkGroupId) && linkedAudio.Contains(c.LinkGroupId))))
                    return false;
                if (!string.IsNullOrEmpty(c.SourceSequenceId))
                    return _sequenceAudio.TryGetValue(c.SourceSequenceId, out var childAudio) && childAudio;
                return (c.IsAudio || !c.SuppressEmbeddedAudio) &&
                    _assetsById.TryGetValue(c.MediaId, out var asset) && asset.HasAudio;
            }));

            foreach (var (time, markerName) in stack.Markers.Take(10000))
            {
                var label = new string(markerName.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
                if (label.Length == 0) label = "Marker";
                if (label.Length > 128) label = label[..128];
                if (double.IsFinite(time) && time is >= 0 and <= 24 * 3600)
                    sequence.Markers.Add(new TimelineMarker(Guid.NewGuid().ToString("N"),
                        Snap(time), label));
            }
            return sequence;
        }

        private static string TrackName(string name, TimelineTrackKind kind, int number)
        {
            name = new string(name.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
            if (name.Length == 0) name = (kind == TimelineTrackKind.Video ? "V" : "A") + number;
            return name.Length > 80 ? name[..80] : name;
        }

        private static string ClipName(string name) =>
            name.Length > 256 ? name[..256] : name;

        private void AddClip(EditorSequence sequence, ItemPlan item, int track,
            bool audioTrack, bool hasAudioClips)
        {
            var start = Snap(Math.Max(0, item.Start));
            var duration = Snap(item.Duration);
            if (duration <= 0) return;

            if (item.Nested is not null)
            {
                var nested = Build(item.Nested, SequenceName(
                    item.Nested.Name.Length > 0 ? item.Nested.Name : item.Name, "Nested sequence"));
                if (audioTrack && !_sequenceAudio[nested.Id])
                {
                    Warnings.Add("{0} nested audio edit(s) referenced silent sequences and were left as gaps.");
                    return;
                }
                var sourceStart = Math.Max(0, item.SourceStart);
                if (!_sequenceDurations.TryGetValue(nested.Id, out var childDuration) ||
                    childDuration <= 0 || sourceStart + duration > childDuration + .05)
                    throw new InvalidDataException($"Nested edit '{item.Name}' exceeds the representable duration of '{nested.Name}'. Trailing gaps or unsupported edits need manual conform before import.");
                var nestedClip = new TimelineClip
                {
                    Name = ClipName(item.Name), SourceSequenceId = nested.Id,
                    TrackIndex = track, Start = start, Duration = duration,
                    SourceIn = sourceStart, IsAudio = audioTrack,
                    SuppressEmbeddedAudio = !audioTrack && item.SuppressEmbeddedAudio == true,
                    VideoTransition = audioTrack ? VideoTransitionKind.None :
                        item.VideoTransition,
                    VideoFadeIn = audioTrack ? 0 :
                        Math.Clamp(item.VideoFadeIn, 0, duration),
                    AudioTransition = audioTrack ? item.AudioTransition :
                        AudioTransitionKind.None,
                    AudioFadeIn = audioTrack ?
                        Math.Clamp(item.AudioFadeIn, 0, duration) : 0
                };
                if (!audioTrack && item.SuppressEmbeddedAudio is null) _implicitNestedOwnership.Add(nestedClip);
                sequence.Clips.Add(nestedClip);
                return;
            }

            if (item.MediaPath is null || !_media.TryGetValue(item.MediaPath, out var asset))
            {
                Warnings.Add("{0} clip(s) whose media could not be added were skipped.");
                return;
            }
            if (audioTrack ? !asset.HasAudio : !asset.HasVideo)
            {
                Warnings.Add("{0} clip(s) on a track that does not match their media " +
                    "(e.g. a silent file on an audio track) were skipped.");
                return;
            }

            if (audioTrack && item.SingleAudioStreamRequired && asset.AudioStreamCount != 1)
            {
                Warnings.Add("{0} FCPXML audio edit(s) require a verified single audio stream; left muted for manual conform.");
                return;
            }
            if (audioTrack && item.RequiredAudioChannels is { } expected && asset.AudioChannelCount != expected)
            {
                Warnings.Add("{0} FCPXML audio edit(s) have incompatible or unverified channel counts; left muted for manual conform.");
                return;
            }
            var remap = new ClipTimeRemap();
            double sourceIn = 0;
            if (!asset.IsStillImage)
            {
                var offset = ResolveSourceOffset(asset, Rate, item.SourceStart, item.AvailableStart, item.UnresolvedTimecode);
                if (!double.IsFinite(offset))
                    throw new InvalidDataException("Could not resolve source timecode for " + item.Name);
                var first = Math.Max(0, item.SourceStart - offset);
                var speed = Math.Abs(item.Speed);
                if (item.Freeze)
                {
                    remap = new ClipTimeRemap(Enabled: true, Freeze: true);
                    sourceIn = Math.Min(first, Math.Max(0, asset.DurationSeconds - 1 / Rate.Value));
                }
                else
                {
                    if (Math.Abs(speed - 1) > 1e-6 || item.Speed < 0)
                    {
                        var clamped = Math.Clamp(speed, ClipTimeRemap.MinimumSpeed,
                            ClipTimeRemap.MaximumSpeed);
                        if (Math.Abs(clamped - speed) > 1e-6)
                            Warnings.Add($"{{0}} speed change(s) outside " +
                                $"{ClipTimeRemap.MinimumSpeed:0.#}×–{ClipTimeRemap.MaximumSpeed:0}× were clamped.");
                        speed = clamped;
                        remap = new ClipTimeRemap(Enabled: true, Reverse: item.Speed < 0,
                            Interpolation: SpeedRampInterpolation.Linear,
                            Points: new[] { new SpeedRampPoint(0, speed) });
                    }
                    // Keep the source range inside the file so the clip renders.
                    var available = asset.DurationSeconds - first;
                    if (item.RequireFullSourceRange && (item.SourceStart - offset < -.5 / Rate.Value ||
                        duration * speed > available + .5 / Rate.Value))
                        throw new InvalidDataException("Insufficient source handles for EDL dissolve: " + item.Name);
                    if (duration * speed > available + .05)
                    {
                        duration = Snap(Math.Max(0, available) / speed);
                        if (duration <= 0)
                        {
                            Warnings.Add("{0} clip(s) beyond the end of their media were skipped.");
                            return;
                        }
                        Warnings.Add("{0} clip(s) longer than their media were shortened.");
                    }
                    sourceIn = item.Speed < 0 && remap.Enabled ? first + duration * speed : first;
                }
            }

            var space = _settings.FitWithin(FfmpegMediaService.PreviewWidth, FfmpegMediaService.PreviewHeight);
            var clip = new TimelineClip
            {
                Name = ClipName(item.Name), MediaId = asset.Id, TrackIndex = track,
                Start = start, Duration = duration, SourceIn = sourceIn,
                TimeRemap = remap, IsAudio = audioTrack,
                VideoTransition = audioTrack ? VideoTransitionKind.None : item.VideoTransition,
                VideoFadeIn = audioTrack ? 0 : Math.Clamp(item.VideoFadeIn, 0, duration),
                AudioTransition = audioTrack ? item.AudioTransition : AudioTransitionKind.None,
                AudioFadeIn = audioTrack ? Math.Clamp(item.AudioFadeIn, 0, duration) : 0,
                // Explicit audio tracks carry the sound in OTIO; a video
                // clip's own soundtrack would otherwise play twice.
                SuppressEmbeddedAudio = !audioTrack && ((item.SuppressEmbeddedAudio ?? hasAudioClips) ||
                    (asset.InterchangeOffline && !asset.HasAudio)),
                Opacity = audioTrack ? 1 : item.Opacity,
                Zoom = audioTrack ? 1 : item.Zoom,
                RotationDegrees = audioTrack ? 0 : item.Rotation,
                PositionX = audioTrack ? 0 : item.XHeightFraction * space.Height,
                PositionY = audioTrack ? 0 : item.YHeightFraction * space.Height,
                VolumeDb = audioTrack ? item.VolumeDb : 0,
                Fit = audioTrack ? CanvasFit.Fit : EditorProject.DefaultCanvasFit(asset, _settings)
            };
            sequence.Clips.Add(clip);
        }

        /// <summary>Ordered source positions with a successor index for consumed
        /// candidates. Each search is O(log n); consumed runs are skipped by
        /// path compression rather than repeatedly scanning matching clips.</summary>
        private sealed class PairCandidates
        {
            public List<(double Source, int Index)> Items { get; } = new();
            private int[] _next = Array.Empty<int>();

            public void Prepare()
            {
                Items.Sort();
                _next = Enumerable.Range(0, Items.Count + 1).ToArray();
            }

            private int Next(int i)
            {
                int root = i;
                while (_next[root] != root) root = _next[root];
                while (_next[i] != i)
                {
                    int previous = _next[i];
                    _next[i] = root;
                    i = previous;
                }
                return root;
            }

            public int Take(double source, double tolerance)
            {
                int lo = 0, hi = Items.Count;
                while (lo < hi)
                {
                    int mid = lo + (hi - lo) / 2;
                    if (Items[mid].Source - source <= -tolerance) lo = mid + 1;
                    else hi = mid;
                }
                int index = Next(lo);
                if (index == Items.Count || Math.Abs(Items[index].Source - source) >= tolerance)
                    return -1;
                _next[index] = Next(index + 1);
                return Items[index].Index;
            }
        }

        private void LinkPairs(EditorSequence sequence)
        {
            var tolerance = .5 / Rate.Value;
            // Start/duration were snapped by AddClip. Partition on exact
            // frames, source identity and retime mode; then search by source
            // position, retaining distinct audio clips at identical times.
            (string Media, string? Nested, long Start, long Duration, bool Reverse, double Speed) Key(TimelineClip c) =>
                (c.MediaId, c.SourceSequenceId, SequenceTimecode.FrameAt(c.Start, Rate),
                    SequenceTimecode.FrameAt(c.Duration, Rate),
                    c.TimeRemap.Enabled && c.TimeRemap.Reverse, c.TimeRemap.SpeedAt(0));
            var audio = new Dictionary<(string, string?, long, long, bool, double), PairCandidates>();
            var clips = sequence.Clips;
            for (int i = 0; i < clips.Count; i++)
            {
                var clip = clips[i];
                if (!clip.IsAudio || !string.IsNullOrEmpty(clip.LinkGroupId)) continue;
                var key = Key(clip);
                if (!audio.TryGetValue(key, out var candidates))
                    audio.Add(key, candidates = new PairCandidates());
                candidates.Items.Add((clip.SourceIn, i));
            }
            foreach (var candidates in audio.Values) candidates.Prepare();
            foreach (var picture in clips)
            {
                if (picture.IsAudio || !string.IsNullOrEmpty(picture.LinkGroupId) ||
                    !audio.TryGetValue(Key(picture), out var candidates)) continue;
                int index = candidates.Take(picture.SourceIn, tolerance);
                if (index < 0) continue;
                var group = Guid.NewGuid().ToString("N");
                picture.LinkGroupId = group;
                clips[index].LinkGroupId = group;
            }
        }
    }
}
