using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Required finite causal frame history. The serial effects on a
/// media branch add their histories; parallel media branches take a maximum.
/// Adjustment layers can consume a preceding composite so their histories
/// add conservatively. Nested windows perform their own bounded pre-roll.
/// </summary>
internal static class TemporalVideoHistory
{
    private static int Frames(IEnumerable<StackEffect>? effects) =>
        (effects ?? Array.Empty<StackEffect>())
            .Where(e => e.Enabled && (e.AmountKeys is { Count: > 0 } keys
                ? keys.Any(k => k.Amount > 1e-6) : e.Amount > 1e-6))
            .Sum(e => e.Kind switch
            {
                StackEffectKind.MotionTrails => 4,
                StackEffectKind.TemporalShutterBlur => 2,
                _ => 0
            });

    private static bool Visible(RenderSequence sequence, RenderClip clip) =>
        !clip.IsAudio && (sequence.Tracks is not { } tracks ||
            clip.TrackIndex < 0 || clip.TrackIndex >= tracks.Count ||
            tracks[clip.TrackIndex].Visible);

    private static bool NeedsClock(RenderSequence sequence, int depth = 0)
    {
        if (depth > 32)
            throw new InvalidOperationException("Nested temporal render graph exceeds its depth limit.");
        return sequence.Clips.Any(c => Visible(sequence, c) &&
            ((c.SoftwareEffectStack ?? c.Effects.EffectStack)?.Any(e => e.Enabled &&
                (StackEffectRules.IsTemporal(e.Kind) ||
                 e.Kind == StackEffectKind.AnimatedFilmGrain)) == true ||
             c.NestedSequence is { } nested && NeedsClock(nested, depth + 1)));
    }

    // A temporal adjustment consumes earlier frames of the underlying
    // composite, including media with no local effects. Mark all ordinary
    // video leaves consistently in both export and preview; do not alter
    // projects without clock-dependent effects.
    internal static RenderSequence PrepareClock(RenderSequence sequence, bool inherited = false, int depth = 0)
    {
        if (depth > 32)
            throw new InvalidOperationException("Nested temporal render graph exceeds its depth limit.");
        if (!inherited && !NeedsClock(sequence)) return sequence;
        var changed = false;
        var clips = sequence.Clips.Select(c =>
        {
            var nested = c.NestedSequence is { } child ? PrepareClock(child, true, depth + 1) : null;
            var stable = c.StableVideoClock || (!c.IsAudio && !c.IsStillImage &&
                !c.IsAdjustmentLayer && nested is null && !c.TimeRemap.Enabled);
            if (ReferenceEquals(nested, c.NestedSequence) && stable == c.StableVideoClock) return c;
            changed = true;
            return c with { NestedSequence = nested, StableVideoClock = stable };
        }).ToArray();
        return changed ? sequence with { Clips = clips } : sequence;
    }

    internal static bool HasEffects(RenderSequence sequence) =>
        sequence.Clips.Any(c => Visible(sequence, c) &&
            Frames(c.SoftwareEffectStack ?? c.Effects.EffectStack) > 0);

    internal static int Frames(RenderSequence sequence, double start, double duration)
    {
        var longest = 0;
        long adjustments = 0;
        // Visit latest-ending branches first. Once a branch is wholly
        // earlier than the required interval, no earlier branch can affect
        // this window. This avoids decoding unrelated historical edits.
        var candidates = sequence.Clips.Where(c => Visible(sequence, c) &&
                c.Start < start + duration)
            .Select(c => (Clip: c,
                History: Frames(c.SoftwareEffectStack ?? c.Effects.EffectStack)))
            .Where(c => c.History > 0)
            .OrderByDescending(c => c.Clip.Start + c.Clip.Duration);
        foreach (var item in candidates)
        {
            var clip = item.Clip;
            if (clip.Start + clip.Duration <=
                start - (longest + adjustments) / sequence.FramesPerSecond)
                break;
            if (clip.IsAdjustmentLayer) adjustments += item.History;
            else longest = Math.Max(longest, item.History);
        }
        return (int)Math.Min(int.MaxValue, longest + adjustments);
    }
}
