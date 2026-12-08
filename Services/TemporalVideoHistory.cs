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
