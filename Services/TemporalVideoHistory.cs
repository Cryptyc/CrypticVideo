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
                StackEffectKind.OpticalFlowMotionBlur => 2,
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
            ((c.SoftwareEffectStack ?? c.Effects.EffectStack)?.Any(e => e.Enabled && (e.Kind!=StackEffectKind.OpticalFlowMotionBlur || GpuOpticalFlowTiming.IsActiveShutter(e)) &&
                (StackEffectRules.IsTemporal(e.Kind) || StackEffectRules.HasParameterKeys(e) ||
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
        var temporal = inherited || NeedsClock(sequence);
        var changed = false;
        var clips = sequence.Clips.Select(c =>
        {
            var nested = c.NestedSequence is { } child ? PrepareClock(child, temporal, depth + 1) : null;
            // The actual proxy stream is generated at a fixed cadence.
            // Do not assume it retains the original's source frame rate.
            var proxyClock = !string.IsNullOrEmpty(c.PreviewVideoPath) &&
                Math.Abs(sequence.FramesPerSecond - ProxyMediaService.ProxyFramesPerSecond) > .001;
            var nestedClock = nested is not null && nested.FrameRate != sequence.FrameRate;
            var stable = !c.PreparedOpticalReverse && (c.StableVideoClock || ((temporal || proxyClock || nestedClock) &&
                !c.IsAudio && !c.IsStillImage && !c.IsAdjustmentLayer && !c.TimeRemap.Enabled));
            if (ReferenceEquals(nested, c.NestedSequence) && stable == c.StableVideoClock) return c;
            changed = true;
            return c with { NestedSequence = nested, StableVideoClock = stable };
        }).ToArray();
        return changed ? sequence with { Clips = clips } : sequence;
    }

    // Estimate retained tmix history plus its split/framesync buffers.
    // Distinct nonzero animation endpoints each instantiate their own
    // temporal filter; count those separately. FFmpeg constructs the
    // entire filter graph before rendering, including sequential clips.
    internal static long EstimateBufferBytes(RenderSequence sequence, int width, int height)
    {
        var (w, h) = sequence.Settings.FitWithin(width, height);
        var bytesPerPixel = VideoColourManagement.Hdr(sequence.ColourSettings?.WorkingSpace ??
            VideoColourSpace.Rec709) ? 8L : 4L;
        long total = 0;
        foreach (var clip in sequence.Clips.Where(c => Visible(sequence, c)))
        {
            if (clip.NestedSequence is { } child)
                total = checked(total + EstimateBufferBytes(child, width, height));
            foreach (var effect in (clip.SoftwareEffectStack ?? clip.Effects.EffectStack) ??
                Array.Empty<StackEffect>())
            {
                if (!effect.Enabled)continue;
                if(StackEffectRules.HasParameterKeys(effect))
                    total=checked(total+(long)w*h*bytesPerPixel*3*StackEffectRules.EndpointBranches(effect));
                if (!StackEffectRules.IsTemporal(effect.Kind)) continue;
                var slots = effect.Kind == StackEffectKind.MotionTrails ? 7 :
                    effect.Kind==StackEffectKind.OpticalFlowMotionBlur ? 24 : 5;
                var branches = 0;
                if (effect.AmountKeys is { Count: > 0 } keys)
                {
                    var basis=StackEffectRules.Endpoints(effect,0)!;
                    var low = basis.Low;
                    var high = basis.High;
                    if (high > 1e-6) branches++;
                    if (low > 1e-6 && high - low >= 1e-6) branches++;
                }
                else if (effect.Amount > 1e-6) branches++;
                total = checked(total + (long)w * h * bytesPerPixel * slots * branches);
            }
        }
        return total;
    }

    internal static void ValidateBufferBudget(RenderSequence sequence, int width, int height)
    {
        var available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        var budget = available > 0
            ? Math.Clamp(available / 3, 256L * 1024 * 1024, 2L * 1024 * 1024 * 1024)
            : 1024L * 1024 * 1024;
        var estimate = EstimateBufferBytes(sequence, width, height);
        if (estimate > budget)
            throw new InvalidOperationException(
                $"Temporal/animated effects need approximately {estimate / (1024 * 1024)} MiB of frame history. " +
                $"The safe per-render budget is {budget / (1024 * 1024)} MiB. " +
                "Reduce the number of active temporal filters or render at a lower resolution.");
    }

    internal static bool HasClockEffects(RenderSequence sequence) => NeedsClock(sequence) ||
        sequence.Clips.Any(c => c.StableVideoClock ||
            c.NestedSequence is { } child && HasClockEffects(child));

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
