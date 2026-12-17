using System.Text.RegularExpressions;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Recursive FFmpeg composition for nested timelines. Each referenced
/// sequence is an independent video/audio subgraph with its own layer order,
/// mute/solo, track effects and master bus. The parent sees its composited
/// output as a single clip input, so sibling layers cannot interleave with
/// the nested sequence's layers.
///
/// FFmpeg still receives only ordinary media inputs: every nested leaf is
/// assigned a stable global input index. Source labels are rewritten to
/// connect the corresponding sequence-level output pads.
/// </summary>
internal static class TimelineNestedGraph
{
    private sealed record PlannedClip(RenderClip Clip, int InputIndex,
        PlannedSequence? Child);

    private sealed record PlannedSequence(RenderSequence Sequence, string Prefix,
        IReadOnlyList<PlannedClip> Clips);

    private static readonly Regex OutputLabels = new(
        @"\[(base\d+|video\d+|adjOriginal\d+|adjWork\d+|fx(?:Low|High|LowReady|HighReady|Mixed)(?:source)?\d+_\d+|expanded(?:source)?\d+_\d+(?:lo|hi)?(?:original|work|processed|result)|flowshutter(?:source)?\d+_\d+(?:lo|hi)?(?:color|original|base|ref|mix|det|blur|mask|fullmask|filtered)|mask(?:original|input|filtered|result|coverage|weight|base)\d+|maskraster(?:fx|clip|adj)\d+_[A-Za-z0-9]+|blend(?:canvas|top|alpha|mask|under|below|belowrgb|toprgb|mixed|layer|backalpha|backmask|original|corrected)\d+|audio\d+|track\d+(?:programme|send|detector|ducked)?|route(?:Raw|Pre|FaderIn|PreSend|Post|DetectorProgramme|DetectorTap|Detector|Ducked|Main|PostSend|Send|Bus|SpeakerTrack|SpeakerBus)\d+(?:_\d+)*|vout|aout)\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex InputLabels = new(
        @"\[(?<index>\d+):(?<media>[va]):0\](?<trim>a?trim=duration=)?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static IReadOnlyList<RenderClip> LeafInputs(RenderSequence sequence)
    {
        var leaves = new List<RenderClip>();
        void Visit(RenderSequence current)
        {
            foreach (var clip in current.Clips)
            {
                if (clip.NestedSequence is not null) Visit(clip.NestedSequence);
                else if (!clip.IsAdjustmentLayer) leaves.Add(clip);
            }
        }
        Visit(sequence);
        return leaves;
    }

    private static PlannedSequence Plan(RenderSequence sequence, string prefix,
        ref int nextInput)
    {
        var entries = new List<PlannedClip>(sequence.Clips.Count);
        for (var i = 0; i < sequence.Clips.Count; i++)
        {
            var clip = sequence.Clips[i];
            if (clip.NestedSequence is { } child)
            {
                var planned = Plan(child, prefix + "n" + i + "_", ref nextInput);
                entries.Add(new PlannedClip(clip, -1, planned));
            }
            else
            {
                entries.Add(new PlannedClip(clip,
                    clip.IsAdjustmentLayer ? -1 : nextInput, null));
                if (!clip.IsAdjustmentLayer) nextInput++;
            }
        }
        return new PlannedSequence(sequence, prefix, entries);
    }

    public static string Build(RenderSequence sequence, ExportSettings settings,
        bool includeVideo, bool includeAudio, bool padAudio, bool hardwareVideo,
        bool cudaCompositing = false)
    {
        bool HasComposition(RenderSequence value) => value.TransparentComposition ||
            value.Clips.Any(c => c.NestedSequence is { } child && HasComposition(child));
        if ((hardwareVideo || cudaCompositing) && HasComposition(sequence))
            throw new NotSupportedException("Grouped graphics require the alpha-capable software composition path.");
        var nextInput = 0;
        var root = Plan(sequence, "", ref nextInput);
        var parts = new List<string>();
        Emit(root, settings, includeVideo, includeAudio, padAudio,
            hardwareVideo, cudaCompositing, parts);
        return string.Join(";", parts.Where(part => part.Length > 0));
    }

    private static void Emit(PlannedSequence node, ExportSettings settings,
        bool includeVideo, bool includeAudio, bool padAudio, bool hardwareVideo,
        bool cudaCompositing, List<string> parts)
    {
        var sequence = node.Sequence;
        var usesAudio = AudioUses(sequence);
        for (var i = 0; i < node.Clips.Count; i++)
        {
            var clip = node.Clips[i];
            if (clip.Child is null) continue;

            var needsVideo = includeVideo && TimelineRenderService.ConsumesVideo(sequence, clip.Clip);
            var needsAudio = includeAudio && usesAudio[i];
            if (!needsVideo && !needsAudio) continue;

            // A nested video and its linked audio can be separate clip
            // instances. Emit exactly the output pads consumed by each.
            var childSettings = settings with { AudioLayout = settings.AudioLayout == AudioDeliveryLayout.Surround51 &&
                NativeSurroundRouting.IsTrack(sequence, clip.Clip.TrackIndex) ? AudioDeliveryLayout.Surround51 : AudioDeliveryLayout.Stereo };
            Emit(clip.Child, childSettings, needsVideo, needsAudio,
                needsAudio, hardwareVideo, cudaCompositing, parts);
        }

        // A nested sequence feeds its parent in the project's WORKING
        // colour space. Only the root graph is allowed to tone-map or
        // convert to the requested SDR/HDR delivery profile. Otherwise
        // preview/export of a nested HDR sequence would tone-map twice.
        var localSettings = node.Prefix.Length > 0
            ? settings with
            {
                OutputColour = sequence.ColourSettings?.WorkingSpace ??
                    VideoColourSpace.Rec709,
                SdrPreview = false
            }
            : settings;
        var local = TimelineRenderService.BuildPlainFilterGraph(sequence,
            localSettings, includeVideo, includeAudio, padAudio, hardwareVideo,
            cudaCompositing, letterbox: node.Prefix.Length == 0,
            transparent: sequence.TransparentComposition && includeVideo);
        // All internally-generated graph labels are private to this
        // sequence, except the root [vout] / [aout] pads used by callers.
        if (node.Prefix.Length > 0)
            local = OutputLabels.Replace(local,
                match => "[" + node.Prefix + match.Groups[1].Value + "]");

        // Map numeric input tags atomically. Sequential Replace would
        // accidentally re-map an index newly generated by an earlier item.
        var sources = node.Clips.Where(c => !c.Clip.IsAdjustmentLayer).ToArray();
        local = InputLabels.Replace(local, match =>
        {
            var i = int.Parse(match.Groups["index"].Value,
                System.Globalization.CultureInfo.InvariantCulture);
            var planned = sources[i];
            var media = match.Groups["media"].Value;
            var trim = match.Groups["trim"].Success ?
                match.Groups["trim"].Value : "";
            if (planned.Child is null)
                return $"[{planned.InputIndex}:{media}:0]" + trim;

            var label = media == "v" ? "vout" : "aout";
            var source = $"[{planned.Child.Prefix}{label}]";
            if (trim.Length == 0) return source;
            var seek = ClipEffectFilterBuilder.Number(planned.Clip.SourceIn);
            return source + (media == "v" ? "trim=start=" : "atrim=start=") +
                seek + ":duration=";
        });
        parts.Add(local);
    }

    private static bool[] AudioUses(RenderSequence sequence)
    {
        var used = new bool[sequence.Clips.Count];
        AudioTrackSettings Strip(int track) => sequence.AudioTracks is { } tracks &&
            track >= 0 && track < tracks.Count ? tracks[track] : new AudioTrackSettings();
        var solo = Enumerable.Range(0, sequence.AudioTracks?.Count ?? 5)
            .Any(track => Strip(track).Solo);
        for (var i = 0; i < sequence.Clips.Count; i++)
        {
            var clip = sequence.Clips[i];
            if (!clip.HasAudio || Strip(clip.TrackIndex).Mute ||
                (solo && !Strip(clip.TrackIndex).Solo))
                continue;

            used[i] = clip.IsAudio || string.IsNullOrEmpty(clip.LinkGroupId) ||
                !sequence.Clips.Any(other => other.IsAudio &&
                    other.LinkGroupId == clip.LinkGroupId);
        }
        return used;
    }
}
