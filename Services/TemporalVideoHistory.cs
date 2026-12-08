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

    internal static int Frames(RenderSequence sequence)
    {
        var longest = 0;
        long adjustments = 0;
        foreach (var clip in sequence.Clips)
        {
            if (clip.IsAudio || sequence.Tracks is { } tracks &&
                clip.TrackIndex >= 0 && clip.TrackIndex < tracks.Count &&
                !tracks[clip.TrackIndex].Visible) continue;
            var frames = Frames(clip.SoftwareEffectStack ?? clip.Effects.EffectStack);
            if (clip.IsAdjustmentLayer) adjustments += frames;
            else longest = Math.Max(longest, frames);
        }
        return (int)Math.Min(int.MaxValue, longest + adjustments);
    }
}
