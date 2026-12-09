using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Tests;

/// <summary>
/// Explicit opt-in, real-FFmpeg background cache worker smoke. The isolated
/// temp cache folder and cancellable test barrier make hash-change and
/// foreground cancellation reproducible on fast/slow Windows machines.
/// Requires existing benchmark MP4; never runs as an ordinary headless test.
/// </summary>
internal static class PreviewCacheWorkerIntegration
{
    internal static async Task RunAsync(string source)
    {
        if (!File.Exists(source))
            throw new FileNotFoundException("Cache integration input not found", source);

        var folder = Path.Combine(Path.GetTempPath(),
            "crypticvideo-cache-pr5-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        using var cache = new BackgroundPreviewCache(
            enabled: true, limitMb: 256, folder: folder);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var token = timeout.Token;
        try
        {
            var basic = new RenderClip("cache-integration", source, 2,
                0, 6, 0, new ClipEffects(), false, false, "",
                Array.Empty<ClipKeyframe>(), VideoTransitionKind.None,
                0, 0, AudioTransitionKind.None, 0, 0);
            RenderSequence Scene(ClipEffects effects) =>
                new(new[] { basic with { Effects = effects } }, 6,
                    SequenceSettings.Default, Tracks: TimelineTrack.Defaults());

            var baseScene = Scene(new ClipEffects());
            var changedScene = Scene(new ClipEffects(Zoom: 1.10));
            var finalScene = Scene(new ClipEffects(RotationDegrees: 13));
            cache.Schedule(baseScene, 0, token);
            var readyA = await AwaitReadyAsync(cache, baseScene, token);
            if (!File.Exists(readyA.FilePath))
                throw new InvalidOperationException(
                    "FFmpeg did not atomically publish the first ready cache tile.");

            var started = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            cache.BeforeRenderAsync = async (_, jobToken) =>
            {
                using var cancellation = jobToken.Register(() =>
                    cancelled.TrySetResult(true));
                started.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, jobToken);
            };

            // The second graph's FFmpeg task is held *after* the worker
            // claims it but *before* spawning a child, making cancellation
            // deterministic regardless of source complexity or CPU speed.
            cache.Schedule(changedScene, 0, token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(15), token);

            cache.SetForegroundDemand(interactiveSeek: true,
                gpuFirstPlayback: false,
                foregroundTile: 0, sustainedScrub: false);
            await Task.Delay(75, token);
            if (cancelled.Task.IsCompleted)
                throw new InvalidOperationException(
                    "One-frame seek killed a relevant same-tile FFV1 render.");

            cache.SetForegroundDemand(interactiveSeek: false,
                gpuFirstPlayback: false);
            cache.BeforeRenderAsync = null;
            cache.Schedule(finalScene, 0, token);
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), token);

            var readyC = await AwaitReadyAsync(cache, finalScene, token);
            if (readyA.Key == readyC.Key)
                throw new InvalidOperationException(
                    "Changed effects did not alter content-addressed graph key.");
            if (!cache.TryGet(baseScene, 0, out var preserved, out _) ||
                preserved?.Key != readyA.Key ||
                !File.Exists(readyA.FilePath))
                throw new InvalidOperationException(
                    "Graph change or worker cancellation deleted a completed FFV1 tile.");
            if (cache.TryGet(changedScene, 0, out _, out _))
                throw new InvalidOperationException(
                    "Canceled obsolete graph was incorrectly published as a ready tile.");

            // A second deterministic active job verifies that sustained
            // dragging can preempt a matching tile even at the same index.
            var dragScene = Scene(new ClipEffects(PositionX: 14));
            var dragStarted = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var dragCancelled = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            cache.BeforeRenderAsync = async (_, jobToken) =>
            {
                using var cancellation = jobToken.Register(() =>
                    dragCancelled.TrySetResult(true));
                dragStarted.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, jobToken);
            };
            cache.Schedule(dragScene, 0, token);
            await dragStarted.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            cache.SetForegroundDemand(interactiveSeek: true,
                gpuFirstPlayback: false, foregroundTile: 0,
                sustainedScrub: true);
            await dragCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            cache.BeforeRenderAsync = null;
            cache.SetForegroundDemand(interactiveSeek: false,
                gpuFirstPlayback: false);
            cache.Schedule(finalScene, 0, token);
            if (!cache.TryGet(finalScene, 0, out _, out _) ||
                !cache.TryGet(baseScene, 0, out _, out _))
                throw new InvalidOperationException(
                    "Sustained drag evicted completed cache tiles.");

            // Explicit render has a separate namespace even at ordinary
            // preview dimensions. Restore must withdraw that namespace.
            cache.SetManualRange(ManualPrerenderRange.Create(0, 6,
                baseScene.DurationSeconds, baseScene.FrameRate, 0, 960));
            cache.Schedule(baseScene, 0, token);
            using (var manualDeadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                manualDeadline.CancelAfter(TimeSpan.FromSeconds(90));
                while (!cache.TryGetManual(baseScene, 0, out _, out _))
                {
                    if (cache.ManualStatus.Failed > 0)
                        throw new InvalidOperationException("Explicit FFV1 pre-render failed.");
                    await Task.Delay(100, manualDeadline.Token);
                }
            }
            if (!cache.TryGet(baseScene, 0, out var manual, out _) ||
                manual is null || !manual.Manual || manual.Key == readyA.Key ||
                cache.TryGetManual(changedScene, 0, out _, out _))
                throw new InvalidOperationException("Explicit tile identity or stale rejection failed.");
            cache.SetManualViewerBypass(true);
            if (cache.TryGetManual(baseScene, 0, out _, out _))
                throw new InvalidOperationException("Explicit cache substituted a bypassed viewer.");
            cache.SetManualViewerBypass(false);
            if (!cache.TryGetManual(baseScene, 0, out _, out _))
                throw new InvalidOperationException("Restoring effects lost the canonical pre-render.");
            cache.SetManualRange(null);
            if (cache.TryGetManual(baseScene, 0, out _, out _))
                throw new InvalidOperationException("Restore Original retained the explicit substitution.");

            // HD request generates two separately composed resolutions.
            // Keep the fixture short so even lossless HD fits the test budget.
            var shortScene = baseScene with { DurationSeconds = .2,
                Clips = new[] { basic with { Duration = .2 } } };
            cache.SetManualRange(ManualPrerenderRange.Create(0, .2, .2,
                shortScene.FrameRate, 0, 1920));
            var ordinaryEstimate = cache.EstimatedTileRenderSeconds;
            cache.SetManualMemoryPressure(true);
            cache.Schedule(shortScene, 0, token,
                new PreviewSchedulingPolicy.CacheHints(HighMemoryPressure: true));
            if (!cache.ManualNeedsPlanning || cache.ManualStatus.Ready != 0)
                throw new InvalidOperationException("Manual request did not defer under memory pressure.");
            cache.SetManualMemoryPressure(false);
            cache.Schedule(shortScene, 0, token);
            using (var hdDeadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                hdDeadline.CancelAfter(TimeSpan.FromSeconds(90));
                while (cache.ManualStatus.Ready != 1)
                {
                    if (cache.ManualStatus.Failed > 0)
                        throw new InvalidOperationException("HD request failed: " + cache.ManualFailure);
                    await Task.Delay(100, hdDeadline.Token);
                }
            }
            if (!cache.TryGet(shortScene, 0, out var playback, out _) ||
                playback is null || playback.Width != 960 || !playback.Manual ||
                !cache.TryGetInspection(shortScene, 0, 1920, out var hd, out _) ||
                hd is null || hd.Width != 1920 || hd.Key == playback.Key)
                throw new InvalidOperationException("HD render leaked into the playback path.");

            if (cache.EstimatedManualTileSeconds(960) <= 0 ||
                cache.EstimatedManualTileSeconds(1920) <= 0 ||
                cache.EstimatedTileRenderSeconds != ordinaryEstimate)
                throw new InvalidOperationException("Manual timings polluted automatic cache prediction.");

            async Task ComparePlaybackAsync(RenderSequence scene)
            {
                byte[]? reference = null;
                byte[]? rendered = null;
                await FfmpegTimelinePreviewPlayer.DecodeStillBurstAsync(scene, 0, 1,
                    PreviewDecodeMode.Software, (_, pixels) =>
                    {
                        reference = pixels;
                        return Task.CompletedTask;
                    }, token, resolution: PreviewResolutionMode.Full);
                await FfmpegTimelinePreviewPlayer.DecodeStillBurstAsync(scene, 0, 1,
                    PreviewDecodeMode.Software, (_, pixels) =>
                    {
                        rendered = pixels;
                        return Task.CompletedTask;
                    }, token, cache, PreviewResolutionMode.Full);
                if (reference is null || rendered is null ||
                    !RenderingFidelityService.Compare(reference, rendered,
                        RenderingFidelityService.Limits.Software).Passed)
                    throw new InvalidOperationException("Cached playback differs from the live software graph.");
            }

            async Task CompareInspectionAsync(RenderSequence scene, int width)
            {
                var height = width * 9 / 16;
                var reference = new byte[checked(width * height * 4)];
                var rendered = new byte[reference.Length];
                await FfmpegTimelinePreviewPlayer.DecodeHighQualityStillAsync(
                    scene, 0, width, height, reference, token);
                await FfmpegTimelinePreviewPlayer.DecodeHighQualityStillAsync(
                    scene, 0, width, height, rendered, token, cache);
                if (!RenderingFidelityService.Compare(reference, rendered,
                        RenderingFidelityService.Limits.Software).Passed)
                    throw new InvalidOperationException($"{width} inspection differs from the live still.");
            }
            await ComparePlaybackAsync(shortScene);
            await CompareInspectionAsync(shortScene, 1920);

            // One 4K frame is enough to exercise the real encoder, decoder,
            // size boundary, and reference comparison within the disk budget.
            var oneFrame = 1d / shortScene.FramesPerSecond;
            var fourKScene = shortScene with { DurationSeconds = oneFrame,
                Clips = new[] { basic with { Duration = oneFrame,
                    Effects = new ClipEffects(EffectStack: new[]
                    { new StackEffect("blur-parity", StackEffectKind.Blur, 3) }) } } };
            cache.SetManualRange(ManualPrerenderRange.Create(0, oneFrame, oneFrame,
                fourKScene.FrameRate, 0, 3840));
            cache.Schedule(fourKScene, 0, token);
            using (var fourKDeadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                fourKDeadline.CancelAfter(TimeSpan.FromSeconds(90));
                while (cache.ManualStatus.Ready != 1)
                {
                    if (cache.ManualStatus.Failed > 0)
                        throw new InvalidOperationException("4K render failed: " + cache.ManualFailure);
                    await Task.Delay(100, fourKDeadline.Token);
                }
            }
            if (!cache.TryGet(fourKScene, 0, out var fourKPlayback, out _) ||
                fourKPlayback is null || fourKPlayback.Width != 960 ||
                !cache.TryGetInspection(fourKScene, 0, 3840, out var fourK, out _) ||
                fourK is null || fourK.Width != 3840)
                throw new InvalidOperationException("4K inspection and playback were not isolated.");
            await ComparePlaybackAsync(fourKScene);
            await CompareInspectionAsync(fourKScene, 3840);

            // A corrupt file must stop being selectable immediately and
            // recover without requiring a new user render request.
            cache.BeforeRenderAsync = (_, jobToken) =>
                Task.Delay(Timeout.InfiniteTimeSpan, jobToken);
            cache.InvalidateFile(fourKPlayback);
            if (cache.TryGetManual(fourKScene, 0, out _, out _))
                throw new InvalidOperationException("Quarantined tile remained readable.");
            cache.SetManualRange(null);
            cache.BeforeRenderAsync = null;

            Console.WriteLine("PASS real FFV1 cache worker: rendered A and C, "+
                "preempted obsolete same-tile B by graph hash, preserved A, " +
                "retained B across a single frame-step and canceled D on drag.");
        }
        finally
        {
            cache.BeforeRenderAsync = null;
            cache.Dispose();
            // Dispose first; leave the isolated sandbox only if Windows
            // still holds an FFmpeg handle while cancellation completes.
            try { Directory.Delete(folder, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<BackgroundPreviewCache.Segment> AwaitReadyAsync(
        BackgroundPreviewCache cache, RenderSequence sequence,
        CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        while (true)
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (cache.TryGet(sequence, 0, out var segment, out _) &&
                segment is not null)
                return segment;
            if (cache.Ranges.Any(r => r.State == PreviewCacheState.Failed))
                throw new InvalidOperationException(
                    "An FFmpeg cache render failed during worker integration.");
            await Task.Delay(100, deadline.Token);
        }
    }
}
