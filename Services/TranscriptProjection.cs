using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Maps audible source windows into root sequence time. Nested
/// instances carry distinct paths; deleting a row edits only the parent
/// sequence, never the shared child. The audio renderer mutes nonconstant,
/// reversed and frozen remaps, so those must not yield spoken transcript rows.</summary>
internal static class TranscriptProjection
{
    internal sealed record Window(string RootClipId, string Path, MediaAsset Media,
        double SourceStart, double SourceEnd, double TimelineStart, double Speed)
    {
        internal double At(double source) => TimelineStart + (source - SourceStart) / Speed;
    }

    internal static bool Audible(EditorSequence sequence, TimelineClip clip)
    {
        if (clip.Title is not null || clip.IsAdjustmentLayer || clip.TimeRemap.MutesAudio)
            return false;
        if (clip.TrackIndex < 0 || clip.TrackIndex >= sequence.Tracks.Count) return false;
        if (clip.TrackIndex < sequence.AudioTracks.Length)
        {
            var strip = sequence.AudioTracks[clip.TrackIndex];
            if (strip.Mute || sequence.AudioTracks.Any(s => s.Solo) && !strip.Solo) return false;
        }
        if (clip.IsAudio) return true;
        if (clip.SuppressEmbeddedAudio || !string.IsNullOrEmpty(clip.MulticamGroupId)) return false;
        return string.IsNullOrEmpty(clip.LinkGroupId) ||
            !sequence.Clips.Any(c => c.IsAudio && c.LinkGroupId == clip.LinkGroupId);
    }

    internal static Window[] Windows(EditorProject project, string? rootFilter = null)
    {
        var result = new List<Window>();
        var sources = project.Media.ToDictionary(m => m.Id);
        var sequences = project.Sequences.ToDictionary(s => s.Id);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var nodes = 0;
        void Walk(EditorSequence sequence, double lower, double upper, double origin,
            string root, string path, int depth)
        {
            if (depth >= 32 || !visiting.Add(sequence.Id))
                throw new InvalidOperationException("Transcript nesting is too deep or cyclic.");
            try
            {
                foreach (var clip in sequence.Clips)
                {
                    if (++nodes > 200000) throw new InvalidOperationException("Transcript projection exceeds the sequence complexity limit.");
                    if (depth == 0 && rootFilter is not null && clip.Id != rootFilter) continue;
                    if (!Audible(sequence, clip)) continue;
                    var a = Math.Max(lower, clip.Start);
                    var b = Math.Min(upper, clip.Start + clip.Duration);
                    if (!double.IsFinite(a) || !double.IsFinite(b) || b <= a) continue;
                    var rootId = depth == 0 ? clip.Id : root;
                    var instance = path + "/" + sequence.Id + "/" + clip.Id;
                    if (!string.IsNullOrEmpty(clip.SourceSequenceId))
                    {
                        if (clip.TimeRemap.Enabled) continue; // renderer rejects remapped references
                        if (!sequences.TryGetValue(clip.SourceSequenceId, out var child))
                            throw new InvalidOperationException("Missing nested sequence.");
                        Walk(child, clip.SourceIn + a - clip.Start,
                            clip.SourceIn + b - clip.Start, origin + clip.Start - clip.SourceIn,
                            rootId, instance, depth + 1);
                    }
                    else if (sources.TryGetValue(clip.MediaId, out var media) && media.HasAudio)
                    {
                        var speed = clip.TimeRemap.Enabled ? clip.TimeRemap.SpeedAt(0) : 1;
                        var sourceA = clip.SourceAt(a - clip.Start);
                        var sourceB = clip.SourceAt(b - clip.Start);
                        if (!double.IsFinite(speed) || speed <= 0 || sourceB <= sourceA) continue;
                        var start = Math.Max(0, sourceA);
                        var end = Math.Min(media.DurationSeconds, sourceB);
                        if (end > start)
                            result.Add(new(rootId, instance, media, start, end,
                                origin + a + (start - sourceA) / speed, speed));
                    }
                    else if (!string.IsNullOrEmpty(clip.MediaId) && !sources.ContainsKey(clip.MediaId))
                        throw new InvalidOperationException("Missing timeline source.");
                }
            }
            finally { visiting.Remove(sequence.Id); }
        }
        Walk(project.ActiveSequence, 0, project.ActiveSequence.DurationSeconds, 0, "", "", 0);
        return result.ToArray();
    }

    internal static SourceTranscript? Transcript(Window window) =>
        window.Media.SourceSettings.Transcript is { } transcript &&
        transcript.Generation == window.Media.SourceGeneration ? transcript : null;

    /// <summary>Conservative union of all audible source speech. Unknown
    /// coverage blocks suggestions instead of treating unknown audio as silence.
    /// Only intervals inside an analyzed audio window are proposed; empty
    /// stretches of the video timeline are not automatically cut.</summary>
    internal static SmartEditRange[] NonSpeech(EditorProject project, double minimum, double handles)
    {
        if (!double.IsFinite(minimum) || minimum < .1 || minimum > 10 ||
            !double.IsFinite(handles) || handles < 0 || handles > 2)
            throw new ArgumentException("Invalid speech gap settings.");
        var windows = Windows(project);
        var coverage = new List<(double Start, double End)>();
        var speech = new List<(double Start, double End)>();
        var work = 0;
        var trustedSources = new Dictionary<string, bool>();
        foreach (var window in windows)
        {
            var transcript = Transcript(window);
            if (transcript?.SpeechRegions is not { } regions || transcript.AnalyzedThroughSeconds is not { } through ||
                through + .00001 < window.SourceEnd || window.Media.SourceSettings.AudioMapping != SourceAudioMapping.Original ||
                !(trustedSources.TryGetValue(window.Media.Id, out var trusted) ? trusted :
                    trustedSources[window.Media.Id] = TranscriptEditingService.RecordingCurrent(window.Media, transcript)))
                throw new InvalidOperationException($"Run aligned speech analysis on the current recording '{window.Media.Name}' with complete audio coverage and original channel mapping before reviewing sequence speech gaps.");
            coverage.Add((window.At(window.SourceStart), window.At(window.SourceEnd)));
            void Protect(double start, double end)
            {
                var a = Math.Max(window.SourceStart, start);
                var b = Math.Min(window.SourceEnd, end);
                if (b > a) speech.Add((window.At(a) - handles, window.At(b) + handles));
            }
            foreach (var region in regions)
            {
                if (++work > 2000000) throw new InvalidOperationException("Speech gap analysis is too complex; use a shorter sequence.");
                if (region.Start >= window.SourceEnd) break;
                Protect(region.Start, region.End);
            }
            // ASR evidence also protects speech that the neural VAD missed.
            foreach (var p in transcript.Passages)
            {
                if (++work > 2000000) throw new InvalidOperationException("Speech gap analysis is too complex; use a shorter sequence.");
                if (p.Start >= window.SourceEnd) break;
                Protect(p.Start, p.End);
            }
        }
        static List<(double Start, double End)> Union(IEnumerable<(double Start, double End)> input)
        {
            var merged = new List<(double Start, double End)>();
            foreach (var item in input.OrderBy(x => x.Start))
                if (merged.Count == 0 || item.Start > merged[^1].End)
                    merged.Add(item);
                else merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, item.End));
            return merged;
        }
        var voiced = Union(speech);
        var result = new List<SmartEditRange>();
        var first = 0;
        foreach (var span in Union(coverage))
        {
            var cursor = span.Start;
            while (first < voiced.Count && voiced[first].End <= cursor) first++;
            for (var i = first; i < voiced.Count && voiced[i].Start < span.End; i++)
            {
                var region = voiced[i];
                if (region.Start - cursor >= minimum)
                    result.Add(new(cursor, Math.Min(region.Start, span.End), "No speech detected"));
                cursor = Math.Max(cursor, region.End);
                if (cursor >= span.End) break;
            }
            if (span.End - cursor >= minimum) result.Add(new(cursor, span.End, "No speech detected"));
        }
        return result.ToArray();
    }
}
