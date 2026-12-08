using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Share equal detached snapshot values by unique clip identity.
/// No process-global cache holds old projects or native resources.</summary>
internal static class RenderSnapshotReuse
{
    internal static string[] Keys(RenderSequence sequence)
    {
        var counts = sequence.Clips.Where(c => !string.IsNullOrEmpty(c.ClipId))
            .GroupBy(c => c.ClipId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        return sequence.Clips.Select((c, i) =>
            !string.IsNullOrEmpty(c.ClipId) && counts[c.ClipId] == 1
                ? "id-" + Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(c.ClipId))
                : "c" + i).ToArray();
    }

    private static bool Same<T>(IReadOnlyList<T>? a, IReadOnlyList<T>? b) =>
        a is null ? b is null : b is not null && a.SequenceEqual(b);

    private static bool EffectsEqual(ClipEffects a, ClipEffects b) =>
        (a with { EffectStack = null, Masks = null, DialogueCleanup = null }) ==
        (b with { EffectStack = null, Masks = null, DialogueCleanup = null }) &&
        Same(a.EffectStack, b.EffectStack) && Same(a.Masks, b.Masks) &&
        (a.DialogueCleanup is null ? b.DialogueCleanup is null :
            b.DialogueCleanup is not null &&
            (a.DialogueCleanup with { NoiseBands = null }) ==
            (b.DialogueCleanup with { NoiseBands = null }) &&
            Same(a.DialogueCleanup.NoiseBands, b.DialogueCleanup.NoiseBands));

    private static bool RemapEqual(ClipTimeRemap? a, ClipTimeRemap? b) =>
        a is null ? b is null : b is not null &&
        (a with { Points = null }) == (b with { Points = null }) &&
        Same(a.Points, b.Points);

    private static bool ClipEqual(RenderClip a, RenderClip b) =>
        ReferenceEquals(a.NestedSequence, b.NestedSequence) &&
        (a with { Effects = b.Effects, Keyframes = b.Keyframes, Remap = b.Remap,
            Vst3Effects = b.Vst3Effects, SoftwareEffectStack = b.SoftwareEffectStack,
            SourceEffects = b.SourceEffects, NestedSequence = b.NestedSequence }) == b &&
        EffectsEqual(a.Effects, b.Effects) && Same(a.Keyframes, b.Keyframes) &&
        RemapEqual(a.Remap, b.Remap) && Same(a.Vst3Effects, b.Vst3Effects) &&
        Same(a.SoftwareEffectStack, b.SoftwareEffectStack) && Same(a.SourceEffects, b.SourceEffects);

    internal static bool SameSequenceMetadata(RenderSequence a, RenderSequence b) =>
        (a with { Clips = b.Clips, Tracks = b.Tracks, AudioTracks = b.AudioTracks }) == b &&
        Same(a.Tracks, b.Tracks) && Same(a.AudioTracks, b.AudioTracks);

    internal static RenderSequence Share(RenderSequence before, RenderSequence after)
    {
        if (ReferenceEquals(before, after)) return before;
        var keys = Keys(before);
        var old = before.Clips.Select((clip, i) => (clip, key: keys[i]))
            .Where(x => x.key.StartsWith("id-", StringComparison.Ordinal))
            .ToDictionary(x => x.key, x => x.clip, StringComparer.Ordinal);
        var nextKeys = Keys(after);
        var clips = after.Clips.Select((clip, i) =>
        {
            if (!old.TryGetValue(nextKeys[i], out var prior)) return clip;
            if (prior.NestedSequence is { } child && clip.NestedSequence is { } next)
                clip = clip with { NestedSequence = Share(child, next) };
            return ClipEqual(prior, clip) ? prior : clip;
        }).ToArray();
        if (SameSequenceMetadata(before, after) && clips.Length == before.Clips.Count &&
            !clips.Where((c, i) => !ReferenceEquals(c, before.Clips[i])).Any())
            return before;
        return after with { Clips = Array.AsReadOnly(clips) };
    }
}

/// <summary>Topological dirty propagation, independent of node object reuse.
/// A reused instruction can still require execution if its upstream changed.
/// Removed nodes are reported separately for resource owners.</summary>
internal sealed record RenderGraphDelta(
    int ReusedNodes, IReadOnlyList<string> DirtyNodes, IReadOnlyList<string> RemovedNodes)
{
    internal static bool SamePayload(RenderOperation a, RenderOperation b) => (a, b) switch
    {
        (RenderSourceOperation x, RenderSourceOperation y) =>
            ReferenceEquals(x.Clip, y.Clip) && x.PhysicalInput == y.PhysicalInput && x.Nested == y.Nested,
        (RenderClipOperation x, RenderClipOperation y) => ReferenceEquals(x.Clip, y.Clip),
        (RenderCompositeOperation x, RenderCompositeOperation y) =>
            ReferenceEquals(x.Clip, y.Clip) && x.Track == y.Track,
        (RenderAdjustmentOperation x, RenderAdjustmentOperation y) =>
            ReferenceEquals(x.Clip, y.Clip) && x.Track == y.Track,
        (RenderSequenceOperation x, RenderSequenceOperation y) => ReferenceEquals(x.Sequence, y.Sequence),
        (RenderTrackOperation x, RenderTrackOperation y) => x == y,
        (RenderOutputOperation x, RenderOutputOperation y) => x == y,
        _ => false
    };

    private static bool SameLocal(RenderGraphNode a, RenderGraphNode b) =>
        a.Stage == b.Stage && a.Format == b.Format && a.Context == b.Context &&
        a.Inputs.SequenceEqual(b.Inputs) &&
        (SamePayload(a.Operation, b.Operation) ||
            ((a.Stage is RenderStage.VideoCanvas or RenderStage.AudioSilence) &&
                a.Operation is RenderSequenceOperation x && b.Operation is RenderSequenceOperation y &&
                RenderSnapshotReuse.SameSequenceMetadata(x.Sequence, y.Sequence)));

    internal static RenderGraphDelta Between(RenderExecutionGraph? before, RenderExecutionGraph after)
    {
        var old = before is not null && before.Request == after.Request
            ? before.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal)
            : new Dictionary<string, RenderGraphNode>(StringComparer.Ordinal);
        var dirty = new HashSet<string>(StringComparer.Ordinal);
        var reused = 0;
        foreach (var node in after.Nodes)
        {
            if (old.Remove(node.Id, out var prior))
            {
                if (ReferenceEquals(prior, node)) reused++;
                if (!SameLocal(prior, node) || node.Inputs.Any(dirty.Contains))
                    dirty.Add(node.Id);
            }
            else dirty.Add(node.Id);
        }
        return new(reused, Array.AsReadOnly(after.Nodes.Where(n => dirty.Contains(n.Id))
            .Select(n => n.Id).ToArray()), Array.AsReadOnly(old.Keys.ToArray()));
    }
}
