using System.Text.Json;
using System.Runtime.CompilerServices;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Preview-only render policy. Final export and disk FFV1 render-cache segments
/// always use their existing high-quality resolution settings.
/// </summary>
internal enum PreviewResolutionMode { Adaptive, Full, Performance, Balanced }

internal static class PreviewEngine2Settings
{
    private static string PathName => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "preview-engine2.json");

    internal static PreviewResolutionMode Load()
    {
        try
        {
            if (!File.Exists(PathName)) return PreviewResolutionMode.Adaptive;
            using var document = JsonDocument.Parse(File.ReadAllText(PathName));
            if (document.RootElement.TryGetProperty("resolutionMode", out var value) &&
                value.ValueKind == JsonValueKind.String &&
                Enum.TryParse<PreviewResolutionMode>(value.GetString(), true, out var mode) &&
                Enum.IsDefined(mode))
                return mode;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                    or JsonException) { }
        return PreviewResolutionMode.Adaptive;
    }

    internal static void Save(PreviewResolutionMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        AtomicFile.WriteAllText(PathName, JsonSerializer.Serialize(new
        {
            resolutionMode = mode.ToString()
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}

/// <summary>
/// All queued and cached frames retain the existing fixed 960x540 BGRA
/// presentation contract, while an expensive live composite may be rendered
/// at 640x360 and upsampled once at the graph boundary. This avoids changing
/// waveform clocks, Avalonia bitmap strides and the lossless disk cache.
/// </summary>
internal static class AdaptivePreviewPolicy
{
    internal const int FullWidth = FfmpegMediaService.PreviewWidth;
    internal const int FullHeight = FfmpegMediaService.PreviewHeight;
    internal const int FastWidth = 640;
    internal const int FastHeight = 360;
    internal const int MaxFrameBytes = FfmpegMediaService.FrameByteCount;

    internal static bool HighMemoryPressure()
    {
        var memory = GC.GetGCMemoryInfo();
        if (memory.HighMemoryLoadThresholdBytes <= 0 ||
            memory.MemoryLoadBytes <= 0) return false;
        return memory.MemoryLoadBytes >= memory.HighMemoryLoadThresholdBytes * .85;
    }

    // The immutable snapshot is reused across uncached jumps. Count its
    // composition layers once, not on every prefetch policy evaluation.
    private sealed record LayerCount(int Value);
    private static readonly ConditionalWeakTable<RenderSequence, LayerCount> LayerCounts = new();
    internal static int CompositionLayers(RenderSequence sequence) =>
        LayerCounts.GetValue(sequence, static snapshot =>
            new LayerCount(snapshot.Clips.Count(c => !c.IsAudio))).Value;

    private static int VideoEffectCost(IEnumerable<StackEffect>? effects) =>
        (effects ?? Array.Empty<StackEffect>()).Where(e => e.Enabled &&
            !StackEffectRules.IsAudio(e.Kind)).Sum(e => StackEffectRules.EndpointBranches(e)*(e.Kind switch
        {
            // Expensive per-pixel expressions, multi-pass and history
            // filters are weighted for preview resolution/window policy.
            StackEffectKind.DropShadow => 5,
            StackEffectKind.MotionTrails or StackEffectKind.TemporalShutterBlur or StackEffectKind.OpticalFlowMotionBlur => 4,
            StackEffectKind.DirectionalMotionBlur or StackEffectKind.RadialBlur or
                StackEffectKind.Glow or StackEffectKind.Halation or
                StackEffectKind.TiltShift or StackEffectKind.FilmGrain or
                StackEffectKind.AnimatedFilmGrain or StackEffectKind.NoiseReduction => 3,
            StackEffectKind.LensFlare or StackEffectKind.ChromaticAberration or
                StackEffectKind.Displacement or StackEffectKind.LensDistortion => 2,
            _ => 1
        }));

    internal static int EffectiveVideoEffects(RenderClip clip) =>
        (clip.SourceCorrection is { IsNeutral: false } ? 1 : 0) +
        VideoEffectCost(clip.SourceEffects) +
        VideoEffectCost(clip.SoftwareEffectStack ?? clip.Effects.EffectStack);

    internal static int EffectiveVideoEffects(RenderSequence sequence) => sequence.Clips.Where(c => !c.IsAudio)
        .Sum(c => EffectiveVideoEffects(c) + (c.NestedSequence is { } child ? EffectiveVideoEffects(child) : 0));

    internal static (int Width, int Height) Resolution(
        RenderSequence sequence, PreviewResolutionMode mode, int slowIntervals)
    {
        if (mode is PreviewResolutionMode.Full or PreviewResolutionMode.Balanced)
            return (FullWidth, FullHeight);
        if (mode == PreviewResolutionMode.Performance ||
            HighMemoryPressure() || slowIntervals >= 2 ||
            CompositionLayers(sequence) >= 3 || EffectiveVideoEffects(sequence) >= 5)
            return (FastWidth, FastHeight);
        return (FullWidth, FullHeight);
    }

    // Reserve around 16–40 MiB for queued video under normal pressure.
    // A hard 2.0 MiB/frame accounting includes no pooled array overhead.
    internal static int VideoQueueFrames() => HighMemoryPressure() ? 8 : 18;
    internal static int StillCacheFrames() => HighMemoryPressure() ? 12 : 36;
    internal static int PrefetchFrames(RenderSequence sequence, double at,
        PreviewResolutionMode mode)
    {
        var remaining = Math.Max(1, (int)Math.Ceiling(
            (sequence.DurationSeconds - at) * sequence.FramesPerSecond));
        var crowded = CompositionLayers(sequence) >= 4;
        var target = HighMemoryPressure() ? 10 :
            crowded ? 12 :
            mode == PreviewResolutionMode.Performance ? 28 : 24;
        return Math.Min(remaining, target);
    }
}


// Preview Engine 3.0: the live software pipe deliberately remains 960x540
// (or 640x360 internally). Refined *paused* stills are rendered separately
// at sequence resolution, without bloating the realtime queue or still LRU.
internal static class HighFidelityPreviewPolicy
{
    internal const int MaximumWidth = 3840;
    internal const int MaximumHeight = 2160;

    // The viewer's software format is always 16:9. Other sequence aspects
    // use the production graph's existing letterboxing, not a stretched image.
    internal static (int Width, int Height) StillResolution(
        int sequenceWidth, int sequenceHeight, PreviewResolutionMode mode)
    {
        if (mode == PreviewResolutionMode.Performance)
            return (0, 0);

        // Higher-resolution portrait, square and DCI canvases must retain
        // their useful vertical resolution inside the 16:9 viewer canvas.
        var desiredHeight = Math.Max(sequenceHeight,
            (int)Math.Ceiling(sequenceWidth * 9d / 16d));
        if (mode == PreviewResolutionMode.Balanced)
            desiredHeight = Math.Min(desiredHeight, 1080);
        else
            desiredHeight = Math.Min(desiredHeight, MaximumHeight);

        var height = desiredHeight > 1440 ? 2160
            : desiredHeight > 1080 ? 1440
            : desiredHeight > 720 ? 1080
            : desiredHeight > 540 ? 720 : 540;
        if (height <= 540) return (0, 0);
        return (height * 16 / 9, height);
    }

    // Native GPU output is proportional to physical viewer size, with
    // explicit quality caps. A paused full-quality still may use the whole
    // source canvas even when the realtime viewport is much smaller.
    internal static (int Width, int Height) NativeResolution(
        int physicalWidth, int physicalHeight, int sequenceWidth,
        int sequenceHeight, PreviewResolutionMode mode, bool paused,
        int slowIntervals = 0)
    {
        var viewerHeight = Math.Max(2, Math.Min(MaximumHeight,
            Math.Max(physicalHeight, (int)Math.Ceiling(physicalWidth * 9d / 16d))));
        var requested = mode switch
        {
            PreviewResolutionMode.Performance => 540,
            PreviewResolutionMode.Balanced => 1080,
            PreviewResolutionMode.Full => 2160,
            _ => slowIntervals >= 2 ? 540
                : slowIntervals == 1 ? 1080 : 2160
        };
        if (paused && mode != PreviewResolutionMode.Performance)
        {
            var still = StillResolution(sequenceWidth, sequenceHeight,
                mode == PreviewResolutionMode.Balanced
                    ? PreviewResolutionMode.Balanced
                    : PreviewResolutionMode.Full);
            requested = Math.Max(requested, still.Height);
        }
        else if (mode == PreviewResolutionMode.Adaptive)
            requested = Math.Min(requested, viewerHeight);

        var height = requested > 1440 ? 2160 :
            requested > 1080 ? 1440 : requested > 720 ? 1080 :
            requested > 540 ? 720 : 540;
        // Every mode is bounded by the actual sequence height: never render
        // (and upscale into) a 1440p/4K texture for an HD-only timeline.
        var source = StillResolution(sequenceWidth, sequenceHeight,
            PreviewResolutionMode.Full);
        height = Math.Min(height, source.Height == 0 ? 540 : source.Height);
        return (height * 16 / 9, height);
    }
}
