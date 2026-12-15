using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Tests;

internal static class NativePrerenderSmoke
{
    private static RenderSequence Scene(string source, MediaColourInfo? colour = null)
    {
        var rate = SequenceFrameRate.Fps30;
        var duration = SequenceTimecode.SecondsAt(6, rate);
        var clip = new RenderClip("GPU pre-render smoke", source, 0, 0, duration,
            0, new ClipEffects(), false, false, "", Array.Empty<ClipKeyframe>(),
            VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0,
            ColourInfo: colour);
        return new RenderSequence(new[] { clip }, duration,
            SequenceSettings.Default with { Width = 1920, Height = 1080, FrameRate = rate },
            ColourSettings: new ColourManagementSettings());
    }

    internal static void ContractChecks()
    {
        var scene = Scene("local.mp4");
        if (NativeGpuPrerender.Candidate(scene) is null ||
            NativeGpuPrerender.Candidate(scene with { VideoPrerollFrames = 1 }) is not null ||
            NativeGpuPrerender.Candidate(scene with { Clips = new[] {
                scene.Clips[0] with { PreviewVideoPath = "proxy.mp4" } } }) is not null ||
            NativeGpuPrerender.Candidate(scene with { Clips = new[] {
                scene.Clips[0] with { StableVideoClock = true } } }) is not null)
            throw new InvalidOperationException("Native pre-render candidate contract failed.");
        if (!NativeGpuPrerender.SampleFrames(1).SequenceEqual(new[] { 0 }) ||
            !NativeGpuPrerender.SampleFrames(2).SequenceEqual(new[] { 0, 1 }) ||
            !NativeGpuPrerender.SampleFrames(180).SequenceEqual(new[] { 0, 90, 179 }) ||
            !NativeGpuPrerender.AlphaMatches(new byte[] { 1, 2, 3, 255 }, new byte[] { 4, 5, 6, 255 }) ||
            NativeGpuPrerender.AlphaMatches(new byte[] { 1, 2, 3, 255 }, new byte[] { 1, 2, 3, 0 }))
            throw new InvalidOperationException("Native pre-render parity sample contract failed.");
        var legacy = NativeExportWorker.Header(new[] { "local.mp4" }, 960, 540,
            "out.mp4", false, 30, 1, 10000, 6);
        var native = NativeExportWorker.Header(new[] { "local.mp4" }, 960, 540,
            "out.mp4", false, 30, 1, 10000, 6, prerenderMaximumBytes: 1048576);
        var alpha = NativeExportWorker.Header(new[] { "local.mp4" }, 960, 540,
            "out.mp4", false, 30, 1, 10000, 6, prerenderMaximumBytes: 1048576, transparent: true);
        var playback = NativeExportWorker.Header(new[] { "local.mp4" }, 960, 540,
            "out.mp4", false, 30, 1, 10000, 6, prerenderMaximumBytes: 1048576, gpuPlayback: true);
        if (BitConverter.ToInt32(legacy) != 0x43564544 ||
            BitConverter.ToInt32(native) != 0x43565052 ||
            BitConverter.ToInt32(alpha) != 0x43564150 ||
            BitConverter.ToInt32(playback) != 0x43565043 ||
            BitConverter.ToInt64(legacy, legacy.Length - sizeof(long)) != 0 ||
            new[] { native, alpha, playback }.Any(packet =>
                packet.Length != legacy.Length ||
                BitConverter.ToInt64(packet, packet.Length - sizeof(long)) != 1048576))
            throw new InvalidOperationException("Native export/pre-render worker protocol contract failed.");
    }

    internal static async Task RunAsync(string fixture)
    {
        if (!NativeGpuDecoder.IsInstalled)
            throw new InvalidOperationException("Windows and native D3D11VA runtime are required.");
        var source = Path.GetFullPath(fixture);
        var media = await FfmpegMediaService.ProbeAsync(source);
        if (!media.HasVideo || media.Width != 1920 || media.Height != 1080 ||
            Math.Abs(media.FramesPerSecond - 30) > .001 || media.DurationSeconds < 1)
            throw new ArgumentException("Supply tagged, moving 1080p30 SDR video.");
        var folder = Path.Combine(Path.GetTempPath(), "cv-native-prerender-" + Guid.NewGuid().ToString("N"));
        var previous = Environment.GetEnvironmentVariable(NativeGpuPrerender.OptInVariable);
        Environment.SetEnvironmentVariable(NativeGpuPrerender.OptInVariable, "1");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        using var cache = new BackgroundPreviewCache(true, 2048, folder)
            { RequireNativePrerender = true };
        try
        {
            var scene = Scene(source, media.ColourInfo);
            foreach (var width in new[] { 960, 1920, 3840 })
            {
                // Include a native spatial effect at 4K. Required mode has
                // a distinct namespace and cannot accept software fallback.
                var current = width == 3840 ? scene with { Clips = new[] {
                    scene.Clips[0] with { Effects = new ClipEffects(EffectStack: new[] {
                        new StackEffect("native-blur", StackEffectKind.Blur, 3) }) } } } : scene;
                cache.SetManualRange(ManualPrerenderRange.Create(0, current.DurationSeconds,
                    current.DurationSeconds, current.FrameRate, 0, width));
                cache.Schedule(current, 0, token);
                while (cache.ManualStatus.Ready != 1)
                {
                    if (cache.ManualStatus.Failed > 0)
                        throw new InvalidOperationException("Required native tile failed: " + cache.ManualFailure);
                    await Task.Delay(100, token);
                }
                if (!cache.TryGetManual(current, 0, out var playback, out var offset) ||
                    playback is null || !playback.PreferNative || offset != 0 || playback.Width != 960)
                    throw new InvalidOperationException("Native playback tile not published.");
                if (width > 960 && (!cache.TryGetInspection(current, 0, width, out var inspection, out _) ||
                    inspection is null || !inspection.PreferNative || inspection.Key == playback.Key))
                    throw new InvalidOperationException("Native inspection tile not independently published.");
                cache.SetManualViewerBypass(true);
                if (cache.TryGetManual(current, 0, out _, out _))
                    throw new InvalidOperationException("Bypassed viewer used a baked GPU tile.");
                cache.SetManualViewerBypass(false);
                cache.SetManualRange(null);
                if (cache.TryGetManual(current, 0, out _, out _))
                    throw new InvalidOperationException("Restore retained native substitution.");
            }
        }
        finally
        {
            await cache.ClearAsync();
            cache.Dispose();
            Environment.SetEnvironmentVariable(NativeGpuPrerender.OptInVariable, previous);
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }
}
