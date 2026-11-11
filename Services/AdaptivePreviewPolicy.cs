using System.Text.Json;

namespace CrypticVideo.Services;

/// <summary>
/// Preview-only render policy. Final export and disk FFV1 render-cache segments
/// always use their existing high-quality resolution settings.
/// </summary>
internal enum PreviewResolutionMode { Adaptive, Full, Performance }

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
        Directory.CreateDirectory(Path.GetDirectoryName(PathName)!);
        var temp = PathName + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new
        {
            resolutionMode = mode.ToString()
        }, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, PathName, true);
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

    internal static int CompositionLayers(RenderSequence sequence) =>
        Math.Max(0, sequence.Clips.Count(c => !c.IsAudio));

    internal static (int Width, int Height) Resolution(
        RenderSequence sequence, PreviewResolutionMode mode, int slowIntervals)
    {
        if (mode == PreviewResolutionMode.Full)
            return (FullWidth, FullHeight);
        if (mode == PreviewResolutionMode.Performance ||
            HighMemoryPressure() || slowIntervals >= 2 ||
            CompositionLayers(sequence) >= 3 ||
            sequence.Clips.Where(c => !c.IsAudio).Sum(c =>
                c.Effects.EffectStack?.Count ?? 0) >= 5)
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
