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
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var root = Path.Combine(Path.GetTempPath(), "cv-rolling-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        TaskCompletionSource? stalledPresentation = null;
        using var player = new FfmpegTimelinePreviewPlayer();
        try
        {
            var source = Path.GetFullPath(fixture);
            var copy = Path.Combine(root, "next" + Path.GetExtension(source));
            File.Copy(source, copy);
            var first = await FfmpegMediaService.ProbeAsync(source, token);
            var second = await FfmpegMediaService.ProbeAsync(copy, token);
            if (first.DurationSeconds < 2 || first.Width != 1920 || first.Height != 1080 ||
                Math.Abs(first.FramesPerSecond - 30) > .001)
                throw new ArgumentException("Provide at least two seconds of tagged 1080p30 SDR video.");
            var rate = SequenceFrameRate.Fps30;
            var settings = SequenceSettings.Default with { Width = 1920, Height = 1080, FrameRate = rate };
            RenderClip Clip(string path, MediaAsset asset, double start, double duration, string id) =>
                new(id, path, 2, start, duration, 0, new ClipEffects(), false, asset.HasAudio,
                    "", Array.Empty<ClipKeyframe>(), VideoTransitionKind.None, 0, 0,
                    AudioTransitionKind.None, 0, 0, ColourInfo: asset.ColourInfo, ClipId: id);
            var a = Clip(source, first, 0, 1, "live");
            var b = Clip(copy, second, 1, 1, "cached");
            var c = Clip(source, first, 2.5, 1, "after-software");
            var sequence = new RenderSequence(new[] { a, b, c }, 3.5, settings);
            var live = GpuCompositePlan.Build(sequence with { Clips = new[] { a } }, new[] { first });
            var cached = GpuCompositePlan.Build(sequence with { Clips = new[] { b } },
                new[] { second }, exactFramePlayback: true);
            var after = GpuCompositePlan.Build(sequence with { Clips = new[] { c } }, new[] { first });
            GpuCompositePlan? At(double t) => t < 1 ? live : t < 2 ? cached : t < 2.5 ? null : after;
            surface.RollingPlan = At;
            surface.UpcomingRollingPlan = t => t < 1 ? (cached, 1d) : t < 2.5 ? (after, 2.5) : null;
            surface.RollingSoftwareFallback = true;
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
            // paused. Export preemption withdraws it without another frame.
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

            // Actual audio-master FFmpeg playback, including the software
            // gap, uses one playback generation and the real Avalonia surface.
            surface.ConfigureQuality(PreviewResolutionMode.Performance, settings, paused: false);
            await surface.ApplyQualityNowAsync();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int generation = -1, softwareFrames = 0, nativeBeforeGap = 0, nativeAfterGap = 0;
            double lastSoftware = -1;
            surface.FrameSubmitted += (t, _, _, current) =>
            { if (current && t < 2) nativeBeforeGap++; else if (current && t >= 2.5) nativeAfterGap++; };
            player.FrameReady += frame => Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (frame.Generation != generation) return;
                if (frame.TimelineTime + 1e-7 < lastSoftware)
                    done.TrySetException(new InvalidOperationException("Audio-master video clock moved backwards."));
                lastSoftware = frame.TimelineTime;
                if (At(frame.TimelineTime) is null) softwareFrames++;
                surface.RequestTime(frame.TimelineTime);
                if (At(frame.TimelineTime) is null && surface.IsVisible)
                    done.TrySetException(new InvalidOperationException("GPU overlay remained visible in software span."));
            }).GetTask();
            player.SegmentFinished += (g, _) => { if (g == generation) done.TrySetResult(); };
            player.PlaybackFailed += (g, message) =>
            { if (g == generation) done.TrySetException(new InvalidOperationException(message)); };
            generation = player.Play(sequence, 0, PreviewDecodeMode.Software);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(45), token);
            if (player.Generation != generation || softwareFrames == 0 ||
                nativeBeforeGap == 0 || nativeAfterGap == 0 || player.PresentationTicks == 0 ||
                failure is not null)
                throw new InvalidOperationException("Rolling viewer did not present both native and software spans on one audio clock.");
        }
        finally
        {
            stalledPresentation?.TrySetResult();
            surface.BeforeLookaheadOpenForTest = null;
            surface.PresentationFenceForTest = null;
            player.Stop();
            await player.DrainPlaybackAsync();
            await surface.StopAsync();
            // Never delete a fixture still owned by a quarantined native session.
            if (surface.ResourceRetirement.IsCompleted)
                Directory.Delete(root, recursive: true);
        }
    }
}
