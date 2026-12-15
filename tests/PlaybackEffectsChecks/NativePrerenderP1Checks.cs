using System.Diagnostics;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Tests;

internal static class NativePrerenderP1Checks
{
    private static RenderSequence Scene(string path, MediaColourInfo? colour = null)
    {
        var rate = SequenceFrameRate.Fps30;
        var clip = new RenderClip("independent", path, 2, 0, .2, .1,
            new ClipEffects(Opacity: .5), false, true, "",
            Array.Empty<ClipKeyframe>(), VideoTransitionKind.None, 0, 0,
            AudioTransitionKind.None, 0, 0, ColourInfo: colour, ClipId: "selected");
        return new RenderSequence(new[] { clip }, .2,
            SequenceSettings.Default with { Width = 1920, Height = 1080, FrameRate = rate });
    }

    private static async Task CheckReservationQuarantineAsync()
    {
        // Exercise isolated scheduler instances so fault injection cannot
        // poison the real GPU smoke tests later in the process.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var faulted = new GpuWorkloadAdmission();
        var broken = faulted.TryBeginPreviewPreparation() ??
            throw new InvalidOperationException("Missing reservation.");
        bool closeFaulted = false;
        try
        {
            await broken.RetireAsync(() => Task.FromException(new IOException("Injected reservation close failure")));
        }
        catch (IOException) { closeFaulted = true; }
        if (!closeFaulted || !broken.IsQuarantined || faulted.NativeGpuAllowed ||
            faulted.TryBeginPreviewPreparation() is not null)
            throw new InvalidOperationException("Failed reservation close was not quarantined.");
        bool rejected = false;
        try { faulted.RequireNativeGpu(); }
        catch (NotSupportedException) { rejected = true; }
        if (!rejected) throw new InvalidOperationException("Quarantine accepted a native allocation.");
        foreach (var work in new[] { GpuWorkloadAdmission.Work.ExplicitRender,
            GpuWorkloadAdmission.Work.Proxy, GpuWorkloadAdmission.Work.Cache })
        {
            using var software = await faulted.AcquireAsync(work, timeout.Token);
        }
        using (faulted.BeginExport()) { }

        var stalled = new GpuWorkloadAdmission();
        var owner = stalled.TryBeginPreviewPreparation() ??
            throw new InvalidOperationException("Missing stalled reservation.");
        var closeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = owner.RetireAsync(() => closeGate.Task);
        try
        {
            var explicitRender = stalled.AcquireAsync(GpuWorkloadAdmission.Work.ExplicitRender, timeout.Token);
            if (explicitRender.IsCompleted || !stalled.NativeGpuAllowed)
                throw new InvalidOperationException("Unretired reservation released before its recovery deadline.");
            using var software = await explicitRender;
            if (closing.IsCompleted || !owner.IsQuarantined || stalled.NativeGpuAllowed ||
                stalled.TryBeginPreviewPreparation() is not null)
                throw new InvalidOperationException("Stalled close did not allow software-only recovery.");
        }
        finally
        {
            closeGate.TrySetResult();
            await closing;
        }
        if (stalled.NativeGpuAllowed || stalled.TryBeginPreviewPreparation() is not null)
            throw new InvalidOperationException("Late close incorrectly cleared process-lifetime quarantine.");

        // Foreground export must not start hardware work merely because it
        // requested cancellation. Its lease excludes new preparation until
        // the previous reservation has acknowledged close (or quarantined).
        var exporting = new GpuWorkloadAdmission();
        var exportOwner = exporting.TryBeginPreviewPreparation() ??
            throw new InvalidOperationException("Missing export reservation.");
        var exportGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exportClose = exportOwner.RetireAsync(() => exportGate.Task);
        using (exporting.BeginExport())
        {
            var withdrawal = exporting.WaitForPreviewWithdrawalAsync(timeout.Token);
            if (withdrawal.IsCompleted || !exportOwner.Token.IsCancellationRequested ||
                exporting.TryBeginPreviewPreparation() is not null)
                throw new InvalidOperationException("Export skipped unretired reservation.");
            exportGate.TrySetResult();
            await exportClose;
            await withdrawal;
            if (!exporting.NativeGpuAllowed || exporting.TryBeginPreviewPreparation() is not null)
                throw new InvalidOperationException("Export lost admission after confirmed withdrawal.");
        }

        // Successful close keeps normal GPU eligibility and releases only
        // after acknowledgement, not after cancellation/close initiation.
        var healthy = new GpuWorkloadAdmission();
        var normal = healthy.TryBeginPreviewPreparation() ??
            throw new InvalidOperationException("Missing normal reservation.");
        var normalGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var normalClose = normal.RetireAsync(() => normalGate.Task);
        var pending = healthy.AcquireAsync(GpuWorkloadAdmission.Work.Proxy, timeout.Token);
        if (pending.IsCompleted || healthy.TryBeginPreviewPreparation() is not null)
            throw new InvalidOperationException("Normal reservation released prematurely.");
        normalGate.TrySetResult();
        await normalClose;
        using (var proxy = await pending) { }
        using var next = healthy.TryBeginPreviewPreparation() ??
            throw new InvalidOperationException("Successful close failed to restore native admission.");
        if (!healthy.NativeGpuAllowed)
            throw new InvalidOperationException("Successful retirement quarantined a healthy scheduler.");
    }

    private static async Task CheckActiveRetirementAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var admission = new GpuWorkloadAdmission();
        var close = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        admission.TrackActiveRetirement(close.Task, TimeSpan.FromMilliseconds(250));
        if (admission.NativeGpuAllowed || admission.TryBeginPreviewPreparation() is not null)
            throw new InvalidOperationException("Native work bypassed an active retiring session.");
        using (admission.BeginExport())
        {
            await admission.WaitForPreviewWithdrawalAsync(timeout.Token);
            if (admission.NativeQuarantineReason is null || admission.NativeGpuAllowed || close.Task.IsCompleted)
                throw new InvalidOperationException("Unresponsive active session did not quarantine GPU admission.");
        }
        using (var software = await admission.AcquireAsync(GpuWorkloadAdmission.Work.ExplicitRender, timeout.Token)) { }
        close.TrySetResult();
        if (admission.NativeGpuAllowed) throw new InvalidOperationException("Late active close cleared quarantine.");
        var healthy = new GpuWorkloadAdmission();
        var normal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        healthy.TrackActiveRetirement(normal.Task);
        normal.TrySetResult();
        using var next = healthy.TryBeginPreviewPreparation() ??
            throw new InvalidOperationException("Healthy retirement failed to release native admission.");
        var failed = new GpuWorkloadAdmission();
        failed.TrackActiveRetirement(Task.FromException(new IOException("Injected active close failure")));
        if (failed.NativeGpuAllowed || failed.NativeQuarantineReason is null)
            throw new InvalidOperationException("Faulted active retirement failed to quarantine.");
    }

    private sealed class LeaseProbe : IDisposable
    {
        internal bool Disposed;
        public void Dispose() => Disposed = true;
    }

    internal static void Contracts()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new LeaseProbe();
        var release = GpuRetirementOwnership.ReleaseAfterAsync(gate.Task, held);
        if (release.IsCompleted || held.Disposed)
            throw new InvalidOperationException("Source ownership escaped a pending retirement.");
        gate.SetResult();
        if (!release.GetAwaiter().GetResult() || !held.Disposed)
            throw new InvalidOperationException("Successful retirement did not release source ownership.");
        var faulted = new LeaseProbe();
        if (GpuRetirementOwnership.ReleaseAfterAsync(Task.FromException(new IOException("Injected close failure")), faulted)
                .GetAwaiter().GetResult() || faulted.Disposed)
            throw new InvalidOperationException("Failed retirement released source ownership.");
        var cancelledLease = new LeaseProbe();
        if (GpuRetirementOwnership.ReleaseAfterAsync(Task.FromCanceled(new CancellationToken(true)), cancelledLease)
                .GetAwaiter().GetResult() || cancelledLease.Disposed)
            throw new InvalidOperationException("Cancelled retirement released source ownership.");
        var admission = new GpuWorkloadAdmission();
        using (var preparation = admission.TryBeginPreviewPreparation() ??
            throw new InvalidOperationException("Idle decoder preparation was not admitted."))
        {
            if (admission.TryBeginPreviewPreparation() is not null)
                throw new InvalidOperationException("Concurrent decoder preparation was admitted.");
            using var export = admission.BeginExport();
            if (!preparation.Token.IsCancellationRequested || admission.TryBeginPreviewPreparation() is not null)
                throw new InvalidOperationException("Export did not preempt decoder preparation.");
        }
        using (var again = admission.TryBeginPreviewPreparation() ??
            throw new InvalidOperationException("Cancelled preparation did not release admission."))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var explicitRender = admission.AcquireAsync(GpuWorkloadAdmission.Work.ExplicitRender, timeout.Token);
            if (!again.Token.IsCancellationRequested || explicitRender.IsCompleted ||
                admission.TryBeginPreviewPreparation() is not null)
                throw new InvalidOperationException("Explicit render did not preempt or wait for reservation retirement.");
            again.Dispose();
            using var renderLease = explicitRender.GetAwaiter().GetResult();
            if (admission.TryBeginPreviewPreparation() is not null)
                throw new InvalidOperationException("Lookahead bypassed admitted explicit render.");
        }
        CheckReservationQuarantineAsync().GetAwaiter().GetResult();
        CheckActiveRetirementAsync().GetAwaiter().GetResult();
        var scene = Scene("original.mp4");
        var original = scene.Clips[0];
        var window = ClipIntermediateRender.Plan(scene, "selected", .4, 10);
        if (window.LeadingFrames != 3 || window.ClipFrames != 6 ||
            window.TrailingFrames != 3 || window.TotalFrames != 12 ||
            window.Sequence.Clips[0].SourceIn != 0 || window.Sequence.Clips[0].HasAudio ||
            window.Sequence.Tracks is not null)
            throw new InvalidOperationException("Independent source handle bounds failed.");
        var graph = ClipIntermediateRender.Graph(window, 960);
        if (!graph.Contains("black@0") || !graph.Contains("format=bgra[vout]"))
            throw new InvalidOperationException("Independent clip graph lost straight-alpha output.");
        var reference = new ClipIntermediateReference("baked.mkv", .1, original.MaskLocalStart, "baked");
        var viewer = scene with { Clips = new[] { original with { PreviewIntermediate = reference } } };
        var sliced = TimelinePreviewGraph.Slice(viewer, 1d / 30, 2d / 30);
        var video = TimelinePreviewGraph.ForVideo(sliced).Clips.Single();
        var audio = TimelinePreviewGraph.ForAudio(sliced).Clips.Single();
        if (video.SourcePath != "baked.mkv" || Math.Abs(video.SourceIn - 4d / 30) > 1e-7 ||
            video.Effects.Opacity != 1 || video.Fit != CanvasFit.Stretch || video.HasAudio ||
            video.PreviewIntermediate is not null || video.TrackIndex != original.TrackIndex ||
            audio.SourcePath != original.SourcePath || !audio.HasAudio ||
            Math.Abs(audio.SourceIn - 4d / 30) > 1e-7)
            throw new InvalidOperationException("Clip preview substitution changed audio or double-baked effects.");
        bool refused = false;
        try { ClipIntermediateRender.Plan(scene, "selected", .25, 1); }
        catch (NotSupportedException) { refused = true; }
        if (!refused) throw new InvalidOperationException("Source handles accepted an incomplete body.");
        // Real leases, repeated trims, incompatible edits and restoration.
        var root = Path.Combine(Path.GetTempPath(), "cv-intermediate-contract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "source.mp4");
            var bakedPath = Path.Combine(root, "baked.mkv");
            File.WriteAllBytes(sourcePath, new byte[2048]);
            File.WriteAllBytes(bakedPath, new byte[2048]);
            var edit = Scene(sourcePath);
            var body = edit.Clips.Single();
            var handles = ClipIntermediateRender.Plan(edit, "selected", .4, 3);
            using var lease = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var intermediate = new ClipIntermediatePreview(lease, bakedPath, handles, body);
            void Check(RenderClip clip, double expected)
            {
                if (!intermediate.TryMap(edit, clip, out var mapped) || mapped is null ||
                    Math.Abs(mapped.LeadingSeconds - expected) > 1e-7)
                    throw new InvalidOperationException("Trim/undo intermediate mapping failed.");
            }
            Check(body, .1);
            Check(body with { SourceIn = 2d / 30, Duration = 7d / 30 }, 2d / 30);
            Check(body with { SourceIn = 4d / 30, Duration = 5d / 30 }, 4d / 30);
            if (intermediate.TryMap(edit, body with { Duration = .5 }, out _) ||
                intermediate.TryMap(edit, body with { Effects = new ClipEffects(Opacity: .75) }, out _) ||
                intermediate.TryMap(edit, body with { SourceGeneration = "replacement" }, out _))
                throw new InvalidOperationException("Incompatible intermediate was reused.");
            Check(body, .1); // Undo.
            Check(body with { SourceIn = 4d / 30, Duration = 5d / 30 }, 4d / 30); // Redo.
            var segment = new BackgroundPreviewCache.Segment(0, 6, edit.FrameRate,
                "contract", bakedPath, edit, "", true, 960, 540);
            var manifest = IntermediateManifest.Create(segment, bakedPath, "png", CancellationToken.None);
            manifest.Write(IntermediateManifest.PathFor(bakedPath));
            if (!IntermediateManifest.Verify(segment, CancellationToken.None))
                throw new InvalidOperationException("Valid manifest rejected.");
            // A different payload of identical length must fail verification.
            var alternate = Path.Combine(root, "corrupt.mkv");
            File.WriteAllBytes(alternate, Enumerable.Repeat((byte)1, 2048).ToArray());
            manifest.Write(IntermediateManifest.PathFor(alternate));
            if (IntermediateManifest.Verify(segment with { FilePath = alternate }, CancellationToken.None))
                throw new InvalidOperationException("Corrupted intermediate accepted.");
        }
        finally { Directory.Delete(root, recursive: true); }
        var alpha = NativeExportWorker.Header(new[] { "original.mp4" }, 960, 540, "a.mkv",
            false, 30, 1, 10000, 12, prerenderMaximumBytes: 1048576, transparent: true);
        var opaque = NativeExportWorker.Header(new[] { "original.mp4" }, 960, 540, "a.mp4",
            false, 30, 1, 10000, 12, prerenderMaximumBytes: 1048576, gpuPlayback: true);
        if (BitConverter.ToInt32(alpha) == BitConverter.ToInt32(opaque))
            throw new InvalidOperationException("Alpha and hardware H264 protocols overlap.");
    }

    private static async Task RenderFrameAsync(NativeGpuCompositor renderer, GpuCompositePlan plan,
        double time, CancellationToken token)
    {
        var (times, layers) = plan.Evaluate(time);
        var wait = Stopwatch.StartNew();
        while (renderer.Render(times, layers, 0, out _) == NativeGpuCompositor.FrameStatus.Busy)
        {
            token.ThrowIfCancellationRequested();
            if (wait.Elapsed > TimeSpan.FromSeconds(5))
                throw new TimeoutException("GPU qualification frame did not become ready.");
            await Task.Delay(20, token);
        }
    }

    private static async Task CheckLosslessPixelsAsync(RenderSequence scene, IReadOnlyList<MediaAsset> media,
        string root, CancellationToken token, bool synthetic = false)
    {
        // Compare GPU-generated PNG against the identical texture. The
        // diagnostic capture deliberately retains key 1 for GPU encoding.
        var plan = GpuCompositePlan.Build(scene, media, exactFramePlayback: true);
        foreach (var width in new[] { 960, 1920, 3840 })
        {
            int height = width * 9 / 16;
            using var renderer = NativeGpuCompositor.OpenPaths(plan.SourcePaths, width, height, transparent: true);
            renderer.BeginPngEncoding();
            var packet = new byte[NativeGpuCompositor.MaximumPngPacket(width, height)];
            foreach (var frame in synthetic ? new[] { 0 } : new[] { 0, 1, 2 })
            {
                double time = SequenceTimecode.SecondsAt(frame, scene.FrameRate);
                await RenderFrameAsync(renderer, plan, time, token);
                var expected = renderer.CaptureFrameForPngTest(0, width, height);
                int count = renderer.EncodePngPacket(0, packet);
                if (synthetic)
                {
                    int transparent = 0, partial = 0, opaque = 0;
                    for (int i = 3; i < expected.Length; i += 4)
                        if (expected[i] == 0) transparent++;
                        else if (expected[i] == 255) opaque++;
                        else partial++;
                    if (transparent == 0 || partial == 0 || opaque == 0)
                        throw new InvalidOperationException("Synthetic PNG did not exercise the required alpha ranges.");
                }
                var png = Path.Combine(root, $"gpu-{width}-{frame}.png");
                using (var stream = File.Create(png)) stream.Write(packet, 0, count);
                var info = new ProcessStartInfo
                {
                    FileName = FfmpegMediaService.FindTool("ffmpeg"), UseShellExecute = false,
                    RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
                };
                foreach (var arg in new[] { "-v", "error", "-i", png, "-frames:v", "1",
                    "-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1" }) info.ArgumentList.Add(arg);
                await using var decoder = await ChildProcess.StartScheduledAsync(info, "GPU PNG exact pixels",
                    token, GlobalResourceManager.Priority.Normal);
                var actual = new byte[expected.Length];
                await decoder.Process.StandardOutput.BaseStream.ReadExactlyAsync(actual, decoder.ExecutionToken);
                await decoder.Process.WaitForExitAsync(decoder.ExecutionToken);
                decoder.ThrowIfStopped();
                if (decoder.Process.ExitCode != 0 || !expected.AsSpan().SequenceEqual(actual))
                    throw new InvalidOperationException($"GPU PNG is not pixel-exact at {width} frame {frame}.");
                File.Delete(png);
            }
        }
    }

    private static async Task CheckSyntheticPngAsync(string root, CancellationToken token)
    {
        const int width = 1920, height = 1080;
        var raw = Path.Combine(root, "encoder-pattern.bgra");
        var png = Path.Combine(root, "encoder-pattern.png");
        var pixels = new byte[width * height * 4];
        new Random(142).NextBytes(pixels);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int i = (y * width + x) * 4;
            // Long constant runs, high entropy, fully transparent,
            // partially transparent and opaque blocks in every frame.
            if (y < height / 4)
                pixels[i] = pixels[i + 1] = pixels[i + 2] = 64;
            pixels[i + 3] = y < height / 4 ? (byte)255 :
                y < height / 2 ? (byte)0 :
                y < height * 3 / 4 ? (byte)128 : (byte)255;
        }
        await File.WriteAllBytesAsync(raw, pixels, token);
        var info = new ProcessStartInfo
        {
            FileName = FfmpegMediaService.FindTool("ffmpeg"), UseShellExecute = false,
            RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (var arg in new[] { "-v", "error", "-nostdin", "-f", "rawvideo",
            "-pixel_format", "bgra", "-video_size", $"{width}x{height}", "-i", raw,
            "-frames:v", "1", "-c:v", "png", "-pix_fmt", "rgba", "-threads", "1", png })
            info.ArgumentList.Add(arg);
        await using (var child = await ChildProcess.StartScheduledAsync(info, "GPU PNG pattern fixture",
            token, GlobalResourceManager.Priority.Normal))
        {
            await child.Process.WaitForExitAsync(child.ExecutionToken);
            child.ThrowIfStopped();
            if (child.Process.ExitCode != 0)
                throw new InvalidOperationException("Synthetic GPU PNG fixture failed: " + await child.Errors);
        }
        var scene = Scene(png);
        scene = scene with { Clips = new[] { scene.Clips[0] with
            { IsStillImage = true, SourceIn = 0, HasAudio = false, Effects = new ClipEffects() } } };
        await CheckLosslessPixelsAsync(scene, Array.Empty<MediaAsset>(), root, token, synthetic: true);
    }

    private static NativeGpuCompositor.DecoderReservation PrepareReservation(
        GpuCompositePlan plan, double time, int width, int height)
    {
        var reservation = NativeGpuCompositor.DecoderReservation.Open(width, height);
        try
        {
            var (times, layers) = plan.Evaluate(time);
            for (int i = 0; i < plan.SourcePaths.Count; i++)
            {
                var path = plan.SourcePaths[i];
                if (!string.IsNullOrEmpty(path) && !path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                    reservation.Prepare(path, times[i], layers[i].Additional.W != 0);
            }
            return reservation;
        }
        catch { reservation.Dispose(); throw; }
    }

    private static async Task CheckLongRollingAsync(string source, string root, CancellationToken token)
    {
        // Generate one six-second tagged CFR source, so this test does not
        // depend on the caller's fixture being longer than a single tile.
        var loop = Path.Combine(root, "rolling-source.mp4");
        var info = new ProcessStartInfo
        {
            FileName = FfmpegMediaService.FindTool("ffmpeg"), UseShellExecute = false,
            RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (var arg in new[] { "-v", "error", "-nostdin", "-stream_loop", "-1",
            "-i", source, "-t", "6", "-an", "-vf", "scale=960:540,fps=30",
            "-c:v", "libx264", "-preset", "ultrafast", "-threads", "2",
            "-pix_fmt", "yuv420p", "-color_range", "tv", "-colorspace", "bt709",
            "-color_primaries", "bt709", "-color_trc", "bt709", loop })
            info.ArgumentList.Add(arg);
        await using (var child = await ChildProcess.StartScheduledAsync(info, "Long rolling fixture",
            token, GlobalResourceManager.Priority.Normal))
        {
            await child.Process.WaitForExitAsync(child.ExecutionToken);
            child.ThrowIfStopped();
            if (child.Process.ExitCode != 0)
                throw new InvalidOperationException("Long rolling fixture failed: " + await child.Errors);
        }
        var media = await FfmpegMediaService.ProbeAsync(loop, token);
        var template = Scene(loop, media.ColourInfo);
        var clip = template.Clips[0] with
            { SourceIn = 0, HasAudio = false, Effects = new ClipEffects() };
        var scene = template with
        {
            DurationSeconds = 36.4,
            Clips = Enumerable.Range(0, 6).Select(i => clip with
                { Start = 6 * i, Duration = 6, ClipId = "rolling-" + i })
                .Append(clip with { Start = 36.2, Duration = .2, ClipId = "after-gap" }).ToArray()
        };
        using var cache = new BackgroundPreviewCache(true, 512, Path.Combine(root, "long-tiles"));
        try
        {
            cache.SetManualRange(ManualPrerenderRange.Create(2d / 30, 30,
                scene.DurationSeconds, scene.FrameRate, 0, 960));
            cache.Schedule(scene, 0, token);
            while (cache.ManualStatus.Ready != 5)
            {
                token.ThrowIfCancellationRequested();
                if (cache.ManualStatus.Failed > 0)
                    throw new InvalidOperationException("Five-tile native pre-render failed: " + cache.ManualFailure);
                await Task.Delay(100, token);
            }
            using var rolling = await NativeCachePlayback.PrepareAsync(cache, scene, token, new[] { media });
            if (rolling.Spans.Count(s => s.Cached) != 5 || !rolling.UsesSoftwareFallback ||
                rolling.PlanAt(0) is null || rolling.PlanAt(36.1) is not null ||
                rolling.PlanAt(36.2) is null)
                throw new InvalidOperationException("Five-tile rolling schedule lost cached/live/software coverage.");
            NativeGpuCompositor? renderer = NativeGpuCompositor.Open(rolling.Plan, 960, 540);
            try
            {
                GpuCompositePlan? bound = rolling.Plan;
                foreach (var frame in new[] { 0, 2, 179, 180, 360, 540, 720, 899, 900, 1080, 1086, 2, 0 })
                {
                    token.ThrowIfCancellationRequested();
                    double time = SequenceTimecode.SecondsAt(frame, scene.FrameRate);
                    var plan = rolling.PlanAt(time);
                    if (plan is null)
                    {
                        if (frame != 1080)
                            throw new InvalidOperationException("Unexpected software rolling span.");
                        continue; // Software owns the gap; retain native output ring.
                    }
                    if (!ReferenceEquals(plan, bound))
                    {
                        using var warm = PrepareReservation(plan, time, 960, 540);
                        bool changedSource = bound is null ||
                            !bound.SourcePaths.SequenceEqual(plan.SourcePaths, StringComparer.OrdinalIgnoreCase);
                        int transfers = renderer.ApplySourcePaths(plan.SourcePaths, rolling: true, reservation: warm);
                        if (changedSource && transfers < 1)
                            throw new InvalidOperationException("Rolling transition cold-opened a reserved decoder.");
                        bound = plan;
                    }
                    await RenderFrameAsync(renderer, plan, time, token);
                    renderer.DiscardFrame(0);
                }
                // Idle trim keeps the path topology but drops its native
                // decoder; a private warm session must refill that slot.
                var same = bound ?? throw new InvalidOperationException("Missing bound plan.");
                renderer.TrimPausedResources();
                using (var warm = PrepareReservation(same, 0, 960, 540))
                {
                    int transferred = renderer.ApplySourcePaths(same.SourcePaths, rolling: true, reservation: warm);
                    if (transferred < 1)
                        throw new InvalidOperationException("Reclaimed same-topology source ignored its reservation.");
                }
                await RenderFrameAsync(renderer, same, 0, token);
                renderer.DiscardFrame(0);
                // Simulate retirement/reset while an independent future
                // decoder reservation exists. A fresh session must work.
                var next = rolling.PlanAt(24) ?? throw new InvalidOperationException("Missing cache plan.");
                var abandoned = PrepareReservation(next, 24, 960, 540);
                try { renderer.Dispose(discardDecoders: true); }
                finally { abandoned.DisposeUnpooled(); }
                renderer = NativeGpuCompositor.Open(next, 960, 540);
                await RenderFrameAsync(renderer, next, 24, token);
                renderer.DiscardFrame(0);
            }
            finally { renderer?.DisposeUnpooled(); }
        }
        finally { await cache.ClearAsync(); }
    }

    private static async Task CheckStrictCachedPtsAsync(string root, CancellationToken token)
    {
        var path = Path.Combine(root, "exact-60fps.mp4");
        var info = new ProcessStartInfo
        {
            FileName = FfmpegMediaService.FindTool("ffmpeg"), UseShellExecute = false,
            RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (var arg in new[] { "-v", "error", "-nostdin", "-f", "lavfi",
            "-i", "testsrc2=size=960x540:rate=60", "-frames:v", "24", "-an",
            "-c:v", "libx264", "-preset", "ultrafast", "-threads", "2",
            "-pix_fmt", "yuv420p", "-color_range", "tv", "-colorspace", "bt709",
            "-color_primaries", "bt709", "-color_trc", "bt709", path })
            info.ArgumentList.Add(arg);
        await using (var child = await ChildProcess.StartScheduledAsync(info, "Exact cached PTS fixture",
            token, GlobalResourceManager.Priority.Normal))
        {
            await child.Process.WaitForExitAsync(child.ExecutionToken);
            child.ThrowIfStopped();
            if (child.Process.ExitCode != 0)
                throw new InvalidOperationException("60 fps fixture failed: " + await child.Errors);
        }
        var media = await FfmpegMediaService.ProbeAsync(path, token);
        var rate = new SequenceFrameRate(60, 1);
        var scene = Scene(path, media.ColourInfo);
        scene = scene with
        {
            Settings = scene.Settings with { Width = 960, Height = 540, FrameRate = rate },
            Clips = new[] { scene.Clips[0] with { SourceIn = 0, HasAudio = false, Effects = new ClipEffects() } }
        };
        var plan = GpuCompositePlan.Build(scene, new[] { media },
            preparedByFfmpeg: true, exactFramePlayback: true);
        var (times, layers) = plan.Evaluate(1d / 60);
        if (layers[0].Additional.W != 2 || Math.Abs(times[0] - 1d / 60) > 1e-9)
            throw new InvalidOperationException("Cached plan did not request exact non-temporal source PTS.");
        foreach (bool scrub in new[] { false, true })
        {
            using var renderer = NativeGpuCompositor.Open(plan, 960, 540);
            renderer.SetScrubCache(scrub);
            await RenderFrameAsync(renderer, plan, 0, token);
            var first = renderer.CaptureFrame(0, 960, 540);
            await RenderFrameAsync(renderer, plan, 1d / 60, token);
            var next = renderer.CaptureFrame(0, 960, 540);
            if (first.AsSpan().SequenceEqual(next))
                throw new InvalidOperationException("Adjacent moving 60 fps cache frames collapsed to one image.");
            await RenderFrameAsync(renderer, plan, 0, token);
            if (!first.AsSpan().SequenceEqual(renderer.CaptureFrame(0, 960, 540)))
                throw new InvalidOperationException("Reverse exact cached seek changed frame identity.");
            // Deliberately bypass the timeline quantiser and request a
            // half-frame PTS. A tolerant preview decoder would accept it.
            var (invalidTimes, invalidLayers) = plan.Evaluate(0);
            invalidTimes[0] = .5 / 60;
            bool rejected = false;
            try { renderer.Render(invalidTimes, invalidLayers, 0, out _); }
            catch (InvalidOperationException) { rejected = true; }
            if (!rejected)
                throw new InvalidOperationException("Strict cached decoder accepted an off-grid source PTS.");
        }
    }

    internal static async Task HardwareAsync(string fixture)
    {
        if (!NativeGpuDecoder.IsInstalled)
            throw new InvalidOperationException("Windows and rebuilt native GPU runtime required.");
        var source = Path.GetFullPath(fixture);
        var media = await FfmpegMediaService.ProbeAsync(source);
        if (!media.HasVideo || media.Width != 1920 || media.Height != 1080 ||
            Math.Abs(media.FramesPerSecond - 30) > .001 || media.DurationSeconds < 1)
            throw new ArgumentException("Supply tagged 1080p30 moving SDR video.");
        var root = Path.Combine(Path.GetTempPath(), "cv-prerender-p1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var opt = Environment.GetEnvironmentVariable(NativeGpuPrerender.OptInVariable);
        var playbackOpt = Environment.GetEnvironmentVariable(NativeGpuPrerender.PlaybackOptInVariable);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        var token = timeout.Token;
        try
        {
            Environment.SetEnvironmentVariable(NativeGpuPrerender.OptInVariable, "1");
            Environment.SetEnvironmentVariable(NativeGpuPrerender.PlaybackOptInVariable, "1");
            var scene = Scene(source, media.ColourInfo);
            await CheckLosslessPixelsAsync(scene, new[] { media }, root, token);
            await CheckSyntheticPngAsync(root, token);
            var duration = await ClipIntermediateRender.ProbeVideoDurationAsync(source, token);
            var window = ClipIntermediateRender.Plan(scene, "selected", duration, 3);
            var alphaPath = Path.Combine(root, "alpha.mkv");
            if (!await ClipIntermediateRender.RenderAsync(window, 960, alphaPath, token, requireNative: true))
                throw new InvalidOperationException("Alpha render used software fallback.");
            var lossless = await FfmpegMediaService.ProbeAsync(alphaPath, token);
            if (lossless.VideoCodec != "png" || lossless.PixelFormat != "rgba")
                throw new InvalidOperationException("Required GPU lossless path did not produce RGBA PNG.");
            var info = new ProcessStartInfo
            {
                FileName = FfmpegMediaService.FindTool("ffmpeg"), UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
            };
            foreach (var arg in new[] { "-v", "error", "-i", alphaPath, "-frames:v", "1",
                "-an", "-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1" }) info.ArgumentList.Add(arg);
            await using (var decoder = await ChildProcess.StartScheduledAsync(info, "Alpha smoke decode",
                token, GlobalResourceManager.Priority.Normal))
            {
                var pixels = new byte[960 * 540 * 4];
                await decoder.Process.StandardOutput.BaseStream.ReadExactlyAsync(pixels, decoder.ExecutionToken);
                await decoder.Process.WaitForExitAsync(decoder.ExecutionToken);
                decoder.ThrowIfStopped();
                if (decoder.Process.ExitCode != 0 || pixels[3] is < 126 or > 129 ||
                    pixels[((270 * 960 + 480) * 4) + 3] is < 126 or > 129)
                    throw new InvalidOperationException("Native alpha intermediate did not preserve opacity.");
            }

            var opaqueScene = scene with { Clips = new[] {
                scene.Clips[0] with { Effects = new ClipEffects(), HasAudio = false } } };
            using var cache = new BackgroundPreviewCache(true, 256, Path.Combine(root, "tiles"));
            try
            {
                cache.SetManualRange(ManualPrerenderRange.Create(0, opaqueScene.DurationSeconds,
                    opaqueScene.DurationSeconds, opaqueScene.FrameRate, 0, 960));
                cache.Schedule(opaqueScene, 0, token);
                while (cache.ManualStatus.Ready != 1)
                {
                    if (cache.ManualStatus.Failed > 0)
                        throw new InvalidOperationException("Required native NVENC tile failed: " + cache.ManualFailure);
                    await Task.Delay(100, token);
                }
                if (!cache.TryGetManual(opaqueScene, 0, out var tile, out _) ||
                    tile is null || !tile.NativePlayback || !tile.FilePath.EndsWith(".mp4"))
                    throw new InvalidOperationException("Native playback qualification accepted a lossless fallback.");
                using var prepared = await NativeCachePlayback.PrepareAsync(cache, opaqueScene, token);
                using (var renderer = NativeGpuCompositor.Open(prepared.Plan, 960, 540))
                {
                    var (times, layers) = prepared.Plan.Evaluate(0);
                    var wait = Stopwatch.StartNew();
                    while (renderer.Render(times, layers, 0, out _) == NativeGpuCompositor.FrameStatus.Busy)
                    {
                        token.ThrowIfCancellationRequested();
                        if (wait.Elapsed > TimeSpan.FromSeconds(5))
                            throw new TimeoutException("Native cached playback did not produce a frame.");
                        await Task.Delay(20, token);
                    }
                    renderer.DiscardFrame(0); // No readback needed to present/recycle a GPU cache frame.
                }
                // A requested range inside a tile must route the other
                // frames back to live GPU, rather than extending the cache.
                prepared.Dispose();
                cache.SetManualRange(ManualPrerenderRange.Create(2d / 30, 4d / 30,
                    opaqueScene.DurationSeconds, opaqueScene.FrameRate, 0, 960));
                cache.Schedule(opaqueScene, 0, token);
                while (cache.ManualStatus.Ready != 1)
                {
                    if (cache.ManualStatus.Failed > 0)
                        throw new InvalidOperationException("Partial native tile failed: " + cache.ManualFailure);
                    await Task.Delay(100, token);
                }
                using var rolling = await NativeCachePlayback.PrepareAsync(cache, opaqueScene, token, new[] { media });
                if (rolling.Spans.Count != 3 || rolling.Spans[0].Cached ||
                    !rolling.Spans[1].Cached || rolling.Spans[2].Cached || rolling.UsesSoftwareFallback)
                    throw new InvalidOperationException("Rolling cache range was not split correctly.");
                using (var renderer = NativeGpuCompositor.Open(rolling.Plan, 960, 540))
                {
                    foreach (var frame in new[] { 0, 2, 4, 2, 0 })
                    {
                        double time = SequenceTimecode.SecondsAt(frame, opaqueScene.FrameRate);
                        var plan = rolling.PlanAt(time) ??
                            throw new InvalidOperationException("Expected live or cached GPU plan.");
                        // A private warm session must support transfer into
                        // the active compositor without changing its output ring.
                        using var warm = PrepareReservation(plan, time, 960, 540);
                        renderer.ApplySourcePaths(plan.SourcePaths, rolling: true, reservation: warm);
                        await RenderFrameAsync(renderer, plan, time, token);
                        renderer.DiscardFrame(0);
                    }
                }
                using (var cancelled = new CancellationTokenSource())
                {
                    cancelled.Cancel();
                    bool rejected = false;
                    try
                    {
                        using var unused = await NativeCachePlayback.PrepareAsync(cache, opaqueScene,
                            cancelled.Token, new[] { media });
                    }
                    catch (OperationCanceledException) { rejected = true; }
                    if (!rejected) throw new InvalidOperationException("Cancelled cache preparation was admitted.");
                }
                cache.SetManualViewerBypass(true);
                if (rolling.IsCurrent) throw new InvalidOperationException("FX bypass retained GPU cache ownership.");
                cache.SetManualViewerBypass(false);
                cache.SetManualRange(null);
                if (rolling.IsCurrent) throw new InvalidOperationException("Restore retained GPU cache ownership.");
            }
            finally { await cache.ClearAsync(); }
            await CheckLongRollingAsync(source, root, token);
            await CheckStrictCachedPtsAsync(root, token);
        }
        finally
        {
            Environment.SetEnvironmentVariable(NativeGpuPrerender.OptInVariable, opt);
            Environment.SetEnvironmentVariable(NativeGpuPrerender.PlaybackOptInVariable, playbackOpt);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
