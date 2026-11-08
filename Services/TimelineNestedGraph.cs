using System.Text.RegularExpressions;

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
        @"\[(base\d+|video\d+|audio\d+|track\d+|vout|aout)\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static IReadOnlyList<RenderClip> LeafInputs(RenderSequence sequence)
    {
        var leaves = new List<RenderClip>();
        void Visit(RenderSequence current)
        {
            foreach (var clip in current.Clips)
            {
                if (clip.NestedSequence is not null) Visit(clip.NestedSequence);
                else leaves.Add(clip);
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
                entries.Add(new PlannedClip(clip, nextInput, null));
                nextInput++;
            }
        }
        return new PlannedSequence(sequence, prefix, entries);
    }

    public static string Build(RenderSequence sequence, ExportSettings settings,
        bool includeVideo, bool includeAudio, bool padAudio, bool hardwareVideo)
    {
        var nextInput = 0;
        var root = Plan(sequence, "", ref nextInput);
        var parts = new List<string>();
        Emit(root, settings, includeVideo, includeAudio, padAudio,
            hardwareVideo, parts);
        return string.Join(";", parts.Where(part => part.Length > 0));
    }

    private static void Emit(PlannedSequence node, ExportSettings settings,
        bool includeVideo, bool includeAudio, bool padAudio, bool hardwareVideo,
        List<string> parts)
    {
        var sequence = node.Sequence;
        var usesAudio = AudioUses(sequence);
        for (var i = 0; i < node.Clips.Count; i++)
        {
            var clip = node.Clips[i];
            if (clip.Child is null) continue;

            var needsVideo = includeVideo && !clip.Clip.IsAudio;
            var needsAudio = includeAudio && usesAudio[i];
            if (!needsVideo && !needsAudio) continue;

            // A nested video and its linked audio can be separate clip
            // instances. Emit exactly the output pads consumed by each.
            Emit(clip.Child, settings, needsVideo, needsAudio,
                padAudio: needsAudio, hardwareVideo, parts);
        }

        var local = TimelineRenderService.BuildPlainFilterGraph(sequence,
            settings, includeVideo, includeAudio, padAudio, hardwareVideo);
        // All internally-generated graph labels are private to this
        // sequence, except the root [vout] / [aout] pads used by callers.
        if (node.Prefix.Length > 0)
            local = OutputLabels.Replace(local,
                match => "[" + node.Prefix + match.Groups[1].Value + "]");

        for (var i = 0; i < node.Clips.Count; i++)
        {
            var planned = node.Clips[i];
            var source = planned.Clip;
            if (planned.Child is null)
            {
                local = local.Replace($"[{i}:v:0]",
                    $"[{planned.InputIndex}:v:0]", StringComparison.Ordinal);
                local = local.Replace($"[{i}:a:0]",
                    $"[{planned.InputIndex}:a:0]", StringComparison.Ordinal);
                continue;
            }

            var childPrefix = planned.Child.Prefix;
            // Nested pads begin at the sequence's original t=0. SourceIn
            // belongs to the reference clip; unlike a file source, it is
            // applied as a trim INSIDE the graph instead of -ss on the input.
            var seek = ClipEffectFilterBuilder.Number(source.SourceIn);
            local = local.Replace($"[{i}:v:0]trim=duration=",
                $"[{childPrefix}vout]trim=start={seek}:duration=",
                StringComparison.Ordinal);
            local = local.Replace($"[{i}:a:0]atrim=duration=",
                $"[{childPrefix}aout]atrim=start={seek}:duration=",
                StringComparison.Ordinal);
        }
        parts.Add(local);
    }

    private static bool[] AudioUses(RenderSequence sequence)
    {
        var used = new bool[sequence.Clips.Count];
        AudioTrackSettings Strip(int track) => sequence.AudioTracks is { } tracks &&
            track >= 0 && track < tracks.Count ? tracks[track] : new AudioTrackSettings();
        var solo = Enumerable.Range(0, 5).Any(track => Strip(track).Solo);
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
