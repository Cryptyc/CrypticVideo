using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrypticVideo.Controls;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Opt-in real Windows/Avalonia integration qualification. No test
/// hooks are installed in a normal editor session. Failure returns nonzero.</summary>
internal static class RollingViewerSmoke
{
    internal static Window Create(IClassicDesktopStyleApplicationLifetime desktop, string fixture)
    {
        var surface = new NativeGpuCompositingSurface();
        var window = new Window { Title = "Rolling GPU viewer qualification", Width = 1000,
            Height = 650, Content = surface };
        window.Opened += async (_, _) =>
        {
            int exit = 1;
            try
            {
                await RunAsync(surface, fixture);
                DiagnosticsLog.Write("PASS rolling GPU viewer lifecycle and audio-master qualification");
                exit = 0;
            }
            catch (Exception ex)
            {
                DiagnosticsLog.Write("FAIL rolling GPU viewer qualification: " + ex, ex);
            }
            finally { desktop.Shutdown(exit); }
        };
        return window;
    }

    private static async Task UntilAsync(Func<bool> condition, string message,
        CancellationToken token, int seconds = 12)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            token.ThrowIfCancellationRequested();
            if (watch.Elapsed > TimeSpan.FromSeconds(seconds)) throw new TimeoutException(message);
            await Task.Delay(20, token);
        }
    }

    private static async Task RunAsync(NativeGpuCompositingSurface surface, string fixture)
    {
        if (!OperatingSystem.IsWindows() || !NativeGpuDecoder.IsInstalled)
            throw new NotSupportedException("Rebuilt Windows native GPU runtime required.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var token = timeout.Token;
        var root = Path.Combine(Path.GetTempPath(), "cv-rolling-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        TaskCompletionSource? stalledPresentation = null, stalledRender = null, resizeGate = null,
            startupGate = null, closeGate = null, seekGate = null;
        NativeCachePlayback? ownership = null;
        bool expectedFailedRetirement = false;
        using var cache = new BackgroundPreviewCache(true, 256, Path.Combine(root, "real-cache"));
        var oldOpt = Environment.GetEnvironmentVariable(NativeGpuPrerender.OptInVariable);
        var oldPlayback = Environment.GetEnvironmentVariable(NativeGpuPrerender.PlaybackOptInVariable);
        using var player = new FfmpegTimelinePreviewPlayer();
        try
        {
            var source = Path.GetFullPath(fixture);
            Environment.SetEnvironmentVariable(NativeGpuPrerender.OptInVariable, "1");
            Environment.SetEnvironmentVariable(NativeGpuPrerender.PlaybackOptInVariable, "1");
            var first = await FfmpegMediaService.ProbeAsync(source, token);
            if (first.DurationSeconds < 2 || first.Width != 1920 || first.Height != 1080 ||
                Math.Abs(first.FramesPerSecond - 30) > .001 || !first.HasAudio)
                throw new ArgumentException("Provide at least two seconds of tagged 1080p30 SDR video with an audio stream.");
            var rate = SequenceFrameRate.Fps30;
            var settings = SequenceSettings.Default with { Width = 1920, Height = 1080, FrameRate = rate };
            RenderClip Clip(string path, MediaAsset asset, double start, double duration, string id) =>
                new(id, path, 2, start, duration, 0, new ClipEffects(), false, asset.HasAudio,
                    "", Array.Empty<ClipKeyframe>(), VideoTransitionKind.None, 0, 0,
                    AudioTransitionKind.None, 0, 0, ColourInfo: asset.ColourInfo, ClipId: id);
            var a = Clip(source, first, 0, 1, "live");
            var b = Clip(source, first, 1, 1, "cached");
            var c = Clip(source, first, 2.5, 1, "after-software");
            var sequence = new RenderSequence(new[] { a, b, c }, 3.5, settings);
            // Render and validate an actual H264 manual tile through the
            // production cache planner, encoder, manifest and read leases.
            cache.SetManualRange(ManualPrerenderRange.Create(1, 2,
                sequence.DurationSeconds, rate, 0, 960));
            await Task.Run(() => cache.Schedule(sequence, 0, token), token);
            await UntilAsync(() =>
            {
                if (cache.ManualStatus.Failed > 0)
                    throw new InvalidOperationException("Real native cache generation failed: " + cache.ManualFailure);
                return cache.ManualStatus.Ready == 1;
            }, "Native cache did not finish.", token, seconds: 180);
            ownership = await Task.Run(() =>
                NativeCachePlayback.PrepareAsync(cache, sequence, token, new[] { first }), token);
            var rolling = ownership;
            var live = rolling.PlanAt(0) ?? throw new InvalidOperationException("Missing live plan.");
            var cached = rolling.PlanAt(1) ?? throw new InvalidOperationException("Missing cache plan.");
            if (!rolling.Spans.Any(span => span.Cached) || !cached.ExactFramePlayback ||
                !rolling.UsesSoftwareFallback || rolling.PlanAt(2.2) is not null)
                throw new InvalidOperationException("Real cache schedule lacks cached/live/software spans.");
            GpuCompositePlan? At(double t) => rolling.PlanAt(t);
            surface.RollingPlan = At;
            surface.UpcomingRollingPlan = rolling.UpcomingBoundary;
            surface.RollingSoftwareFallback = rolling.UsesSoftwareFallback;
            surface.ConfigureQuality(PreviewResolutionMode.Performance, settings, paused: true);
            string? failure = null;
            int submitted = 0;
            double last = -1;
            surface.Failed += message => failure = message;
            surface.FrameSubmitted += (t, _, _, current) =>
            { if (current) { submitted++; last = t; } };
            async Task StartAsync()
            {
                failure = null;
                if (!await surface.StartAsync(live))
                    throw new InvalidOperationException("Required viewer GPU surface unavailable: " + failure);
            }

            await StartAsync();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            surface.BeforeLookaheadOpenForTest = async ct =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                finally { cancelled.TrySetResult(); }
            };
            // Pause seek while a real GPU request is active, then yield to
            // software. No retry or resize may display the old still.
            surface.RequestStillTime(0);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            surface.RequestStillTime(1.1);
            surface.HideRollingFallback();
            await Task.Delay(450, token);
            if (surface.IsVisible || surface.HasPendingStill)
                throw new InvalidOperationException("Obsolete GPU still reappeared over software.");
            surface.SimulateDeviceLoss();
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await surface.StopAsync();
            await surface.ResourceRetirement.WaitAsync(TimeSpan.FromSeconds(10), token);
            surface.BeforeLookaheadOpenForTest = null;

            // Completed reservation must retain admission, including while
            // paused. Explicit render preempts it and cannot be bypassed.
            await StartAsync();
            surface.RequestStillTime(.1);
            await UntilAsync(() => surface.HasPreparedLookahead, "Explicit-render reservation not prepared.", token);
            using (var render = await GpuWorkloadAdmission.Shared.AcquireAsync(
                GpuWorkloadAdmission.Work.ExplicitRender, token).WaitAsync(TimeSpan.FromSeconds(10), token))
            {
                if (surface.HasPreparedLookahead || GpuWorkloadAdmission.Shared.TryBeginPreviewPreparation() is not null)
                    throw new InvalidOperationException("Explicit render failed to withdraw or exclude lookahead.");
            }
            await surface.StopAsync();

            await StartAsync();
            surface.RequestStillTime(.1);
            await UntilAsync(() => surface.HasPreparedLookahead, "Expiry reservation not prepared.", token);
            await UntilAsync(() => !surface.HasPreparedLookahead, "Unused reservation did not expire.", token, seconds: 6);
            await surface.StopAsync();

            // A transferred warm compositor can retire slowly, without
            // delaying the actual cached frame or releasing admission early.
            await StartAsync();
            surface.RequestStillTime(.1);
            await UntilAsync(() => surface.HasPreparedLookahead && last == .1,
                "Transfer latency reservation not prepared.", token);
            closeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            surface.BeforeReservationCloseForTest = () =>
            { closeEntered.TrySetResult(); return closeGate.Task; };
            surface.RequestStillTime(1.1);
            await closeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await UntilAsync(() => last == 1.1 && ReferenceEquals(surface.PresentedRollingPlan, cached),
                "Cached frame waited on warm compositor destruction.", token, seconds: 4);
            if (surface.ReservationRetirement.IsCompleted ||
                GpuWorkloadAdmission.Shared.TryBeginPreviewPreparation() is not null)
                throw new InvalidOperationException("Reservation retirement lost ownership.");
            closeGate.TrySetResult();
            await surface.ReservationRetirement.WaitAsync(TimeSpan.FromSeconds(10), token);
            surface.BeforeReservationCloseForTest = null;

            // A same-span superseded submission must finish on the hidden
            // staging surface, not mutate the current displayed surface.
            var visibleSurface = surface.PresentedSurfaceForTest;
            var seekEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            seekGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            surface.PresentationFenceForTest = () =>
            { seekEntered.TrySetResult(); return seekGate.Task; };
            surface.RequestStillTime(1.2);
            await seekEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            surface.RequestStillTime(1.3);
            if (!ReferenceEquals(visibleSurface, surface.PresentedSurfaceForTest) || last != 1.1)
                throw new InvalidOperationException("Superseded still modified the displayed drawing surface.");
            surface.PresentationFenceForTest = null;
            seekGate.TrySetResult();
            await UntilAsync(() => last == 1.3, "Latest staged seek did not commit.", token);
            if (ReferenceEquals(visibleSurface, surface.PresentedSurfaceForTest))
                throw new InvalidOperationException("Latest staged still did not swap drawing surfaces.");
            await surface.StopAsync();

            // Export preemption withdraws it without another frame.
            await StartAsync();
            surface.RequestStillTime(.1);
            await UntilAsync(() => surface.HasPreparedLookahead, "Boundary decoder was not prepared.", token);
            using (GpuWorkloadAdmission.Shared.BeginExport())
                await UntilAsync(() => !surface.HasPreparedLookahead, "Export did not withdraw reservation.", token);
            await surface.StopAsync();
            await StartAsync();
            surface.RequestStillTime(.1);
            await UntilAsync(() => surface.HasPreparedLookahead, "Resize reservation not prepared.", token);
            var oldSize = surface.OutputSize;
            if (surface.GetVisualRoot() is Window host) { host.Width = 1920; host.Height = 1080; }
            await Task.Delay(50, token);
            surface.ConfigureQuality(PreviewResolutionMode.Balanced, settings, paused: true);
            if (!surface.NeedsResize)
                throw new InvalidOperationException("Viewer resize qualification did not request another output tier.");
            if (!await surface.ApplyQualityNowAsync() || surface.OutputSize == oldSize ||
                surface.HasPreparedLookahead)
                throw new InvalidOperationException("Real GPU resize retained an old reservation or output tier.");
            await surface.StopAsync();
            await surface.ResourceRetirement.WaitAsync(TimeSpan.FromSeconds(10), token);

            // Simulate a permanently stalled presentation after a real
            // keyed-mutex submission. Failure returns to software within a
            // bounded time, but old texture ownership is not freed early.
            await StartAsync();
            stalledPresentation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var enteredPresentation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            surface.PresentationFenceForTest = () =>
            { enteredPresentation.TrySetResult(); return stalledPresentation.Task; };
            surface.RequestStillTime(1.1);
            await enteredPresentation.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            await UntilAsync(() => failure is not null && !surface.IsReady,
                "Stalled Avalonia presentation did not fail over.", token);
            await surface.StopAsync().WaitAsync(TimeSpan.FromSeconds(7), token);
            if (surface.ResourceRetirement.IsCompleted || surface.IsVisible)
                throw new InvalidOperationException("Stalled GPU resource was freed or displayed before its fence.");
            if (await surface.StartAsync(live))
                throw new InvalidOperationException("Unsafe GPU replacement was admitted during quarantine.");
            stalledPresentation.TrySetResult();
            await surface.ResourceRetirement.WaitAsync(TimeSpan.FromSeconds(15), token);
            surface.PresentationFenceForTest = null;
            await StartAsync();

            // A single paused render admitted successfully and then stalled
            // must fail even without another seek, retry or playback tick.
            stalledRender = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var renderEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            surface.BeforeNativeRenderForTest = () =>
            { renderEntered.TrySetResult(); return stalledRender.Task; };
            surface.RequestStillTime(1.1);
            await renderEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await UntilAsync(() => failure is not null && !surface.IsReady,
                "Independent paused render watchdog did not fail over.", token);
            if (surface.ResourceRetirement.IsCompleted)
                throw new InvalidOperationException("Paused render retired before its native owner released.");
            stalledRender.TrySetResult();
            await surface.ResourceRetirement.WaitAsync(TimeSpan.FromSeconds(15), token);
            surface.BeforeNativeRenderForTest = null;
            await StartAsync();

            // Suspend resize after retirement and shut down the viewer
            // while its continuation still owns the obsolete plan.
            var resizeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            resizeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            surface.BeforeResizeRestartForTest = () =>
            { resizeEntered.TrySetResult(); return resizeGate.Task; };
            surface.ConfigureQuality(PreviewResolutionMode.Performance, settings, paused: true);
            if (!surface.NeedsResize)
                surface.ConfigureQuality(PreviewResolutionMode.Balanced, settings, paused: true);
            if (!surface.NeedsResize)
                throw new InvalidOperationException("Superseded resize test did not select a different tier.");
            var resizing = surface.ApplyQualityNowAsync();
            await resizeEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            await surface.StopAsync();
            resizeGate.TrySetResult();
            if (await resizing.WaitAsync(TimeSpan.FromSeconds(10), token) || surface.IsReady)
                throw new InvalidOperationException("Shutdown allowed superseded resize to reopen GPU.");
            surface.BeforeResizeRestartForTest = null;
            var startupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            startupGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            surface.BeforeStartupOpenForTest = () =>
            { startupEntered.TrySetResult(); return startupGate.Task; };
            var obsoleteStartup = surface.StartAsync(live);
            await startupEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            await surface.StopAsync();
            startupGate.TrySetResult();
            if (await obsoleteStartup.WaitAsync(TimeSpan.FromSeconds(10), token) || surface.IsReady)
                throw new InvalidOperationException("Superseded startup reopened GPU.");
            surface.BeforeStartupOpenForTest = null;
            await StartAsync();

            // Actual audio-master FFmpeg playback, including the software
            // gap, uses one playback generation and the real Avalonia surface.
            surface.ConfigureQuality(PreviewResolutionMode.Performance, settings, paused: false);
            if (!await surface.ApplyQualityNowAsync())
                throw new InvalidOperationException("Audio-master viewer quality startup failed.");
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int generation = -1, softwareFrames = 0;
            double lastSoftware = -1;
            var presentedSpans = new HashSet<int>();
            double lastDevice = -1, lastAdvanceWall = 0;
            int deviceSamples = 0;
            var wall = Stopwatch.StartNew();
            player.DeviceClockObserved += (g, sampleSeconds, underruns) =>
            {
                if (g != generation) return;
                double now = wall.Elapsed.TotalSeconds;
                if (underruns != 0 || sampleSeconds + .0001 < lastDevice ||
                    (lastDevice >= 0 && sampleSeconds <= lastDevice + .0001 &&
                     now - lastAdvanceWall > .65))
                    done.TrySetException(new InvalidOperationException("Endpoint PCM clock discontinuity."));
                if (sampleSeconds > lastDevice + .0001) lastAdvanceWall = now;
                lastDevice = sampleSeconds;
                deviceSamples++;
            };
            surface.FrameSubmitted += (t, _, _, current) =>
            {
                if (!current) return;
                long frame = SequenceTimecode.FrameAt(t, rate);
                for (int i = 0; i < rolling.Spans.Count; i++)
                {
                    var span = rolling.Spans[i];
                    if (frame >= span.First && frame < span.End && span.Plan is not null &&
                        ReferenceEquals(span.Plan, surface.PresentedRollingPlan))
                        presentedSpans.Add(i);
                }
            };
            int producedSoftware = 0;
            player.SoftwareFrameProduced += (g, time) =>
            {
                if (g != generation) return;
                if (At(time) is not null)
                    done.TrySetException(new InvalidOperationException("Producer decoded software pixels in a native span."));
                Interlocked.Increment(ref producedSoftware);
            };
            player.FrameReady += frame => Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (frame.Generation != generation) return;
                if (frame.TimelineTime + 1e-7 < lastSoftware)
                    done.TrySetException(new InvalidOperationException("Audio-master video clock moved backwards."));
                lastSoftware = frame.TimelineTime;
                if (At(frame.TimelineTime) is not null || frame.Pixels.Length == 0)
                    done.TrySetException(new InvalidOperationException("Native span produced duplicate software pixels."));
                else softwareFrames++;
                surface.RequestTime(frame.TimelineTime);
                if (At(frame.TimelineTime) is null && surface.IsVisible)
                    done.TrySetException(new InvalidOperationException("GPU overlay remained visible in software span."));
            }).GetTask();
            player.GpuFrameDue += (g, time) => Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (g != generation) return false;
                if (At(time) is null)
                {
                    done.TrySetException(new InvalidOperationException("Software span emitted a native-only deadline."));
                    return false;
                }
                return surface.RequestTime(time);
            }).GetTask();
            player.SegmentFinished += (g, _) => { if (g == generation) done.TrySetResult(); };
            player.PlaybackFailed += (g, message) =>
            { if (g == generation) done.TrySetException(new InvalidOperationException(message)); };
            generation = player.Play(sequence, 0, PreviewDecodeMode.Software, rolling: rolling);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(45), token);
            int expectedSoftware = rolling.Spans.Where(span => span.Plan is null)
                .Sum(span => span.End - span.First);
            if (player.Generation != generation || softwareFrames == 0 ||
                Volatile.Read(ref producedSoftware) != expectedSoftware ||
                rolling.Spans.Where(span => span.Plan is not null).Count() != presentedSpans.Count ||
                !presentedSpans.Any(i => rolling.Spans[i].Cached) ||
                deviceSamples < 10 || lastDevice < sequence.DurationSeconds - .1 ||
                player.PresentationTicks == 0 || failure is not null)
                throw new InvalidOperationException("Rolling viewer did not present every native span on one continuous endpoint sample clock.");

            // Last test intentionally faults actual retirement before native
            // close. Its real cache owner must remain pinned until exit.
            player.Stop();
            await player.DrainPlaybackAsync();
            surface.BeforeRetirementForTest = () => Task.FromException(new IOException("Injected native close failure"));
            await surface.StopAsync();
            if (!surface.ResourceRetirement.IsFaulted)
                throw new InvalidOperationException("Injected retirement failure was not observed.");
            if (await GpuRetirementOwnership.ReleaseAfterAsync(surface.ResourceRetirement, rolling))
                throw new InvalidOperationException("Failed retirement incorrectly released native cache.");
            expectedFailedRetirement = true;
            ownership = null;
            var tilePath = cached.SourcePaths.Single();
            bool locked = false;
            try { using var exclusive = new FileStream(tilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { locked = true; }
            if (!locked || await surface.StartAsync(live))
                throw new InvalidOperationException("Failed retirement lost cache ownership or reopened native GPU.");
        }
        finally
        {
            stalledPresentation?.TrySetResult();
            stalledRender?.TrySetResult();
            resizeGate?.TrySetResult();
            startupGate?.TrySetResult();
            closeGate?.TrySetResult();
            seekGate?.TrySetResult();
            surface.BeforeStartupOpenForTest = null;
            surface.BeforeReservationCloseForTest = null;
            surface.BeforeLookaheadOpenForTest = null;
            surface.PresentationFenceForTest = null;
            surface.BeforeNativeRenderForTest = null;
            surface.BeforeResizeRestartForTest = null;
            surface.BeforeRetirementForTest = null;
            player.Stop();
            await player.DrainPlaybackAsync();
            if (!expectedFailedRetirement) await surface.StopAsync();
            var retirement = surface.ResourceRetirement;
            if (ownership is not null)
            {
                if (retirement.IsCompletedSuccessfully) ownership.Dispose();
                else _ = GpuRetirementOwnership.ReleaseAfterAsync(retirement, ownership);
            }
            Environment.SetEnvironmentVariable(NativeGpuPrerender.OptInVariable, oldOpt);
            Environment.SetEnvironmentVariable(NativeGpuPrerender.PlaybackOptInVariable, oldPlayback);
            // Never delete media held by pending or failed retirement.
            if (retirement.IsCompletedSuccessfully)
            {
                await cache.ClearAsync();
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
