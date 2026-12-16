using System.Diagnostics;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Isolated native motion rendering for delivery and prepared GPU preview.
/// The child is rendered on an independent transparent SDR GPU target,
/// then supplied to the unchanged parent graph as an RGBA lossless source.
/// Keeping SDR until the parent boundary is essential for multi-layer PQ/HLG:
/// converting individual layers before blending is not equivalent.
/// A failed candidate never replaces the authoritative software child.
/// </summary>
internal sealed class NativeMotionCompositionPreparation : IAsyncDisposable
{
    internal const string OptInVariable = "CRYPTICVIDEO_EXPERIMENTAL_NATIVE_ISOLATED_MOTION";
    private const long MaxBytes = 1024L * 1024 * 1024;
    private const long Reserve = 256L * 1024 * 1024;
    private const int MaxGroups = 8;
    private const int MaxProofFrames = 48;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    // Access only while holding Gate. A failed deletion must not reset the
    // disk allowance for the next render.
    private static readonly HashSet<string> PendingCleanup = new(StringComparer.OrdinalIgnoreCase);
    private string? _directory;
    private bool _held;
    private IDisposable? _originalSourceLease, _candidateSourceLease;
    private long _written;
    private int _attempted;
    internal RenderSequence Sequence { get; private set; }
    internal int PreparedGroups { get; private set; }
    private NativeMotionCompositionPreparation(RenderSequence sequence) => Sequence = sequence;

    internal static bool Eligible(RenderClip parent, RenderSequence child, ExportSettings delivery)
    {
        var rate = child.FrameRate;
        var width = delivery.Width;
        var height = delivery.Height;
        return child.TransparentComposition && !parent.IsAudio && !parent.HasAudio &&
            !parent.TimeRemap.Enabled && !parent.IsAdjustmentLayer && parent.PreviewIntermediate is null &&
            parent.PreviewVideoPath is null &&
            double.IsFinite(parent.SourceIn) && parent.SourceIn >= 0 &&
            parent.SourceIn + parent.Duration <= child.DurationSeconds + 1e-7 &&
            child.VideoPrerollFrames == 0 && child.VideoHistoryOrigin is null &&
            rate.IsValid && child.DurationSeconds is > 0 and <= 120 &&
            NativeGpuExportService.IsFrameAligned(child.DurationSeconds, rate) &&
            NativeGpuExportService.IsFrameAligned(parent.Start, rate) &&
            NativeGpuExportService.IsFrameAligned(parent.SourceIn, rate) &&
            NativeGpuExportService.IsFrameAligned(parent.Duration, rate) &&
            NativeGpuExportService.FrameCount(child) <= NativeExportWorker.MaximumClipFrames &&
            (child.ColourSettings?.WorkingSpace ?? VideoColourSpace.Rec709) == VideoColourSpace.Rec709 &&
            width is (960 or 1920 or 3840) && height == width * 9 / 16 &&
            Math.Abs(child.Settings.AspectRatio - 16d / 9d) < .001 &&
            child.Clips.Count is >= 1 and <= GpuCompositePlan.MaximumStages &&
            child.Clips.All(c => c.IsStillImage && !c.IsAudio && !c.HasAudio && !c.IsAdjustmentLayer &&
                c.NestedSequence is null && !c.TimeRemap.Enabled && c.PreviewVideoPath is null &&
                c.PreviewIntermediate is null && c.SourceIn == 0 && c.VideoFadeLead <= 1e-8 &&
                NativeGpuExportService.IsFrameAligned(c.Start, rate) &&
                NativeGpuExportService.IsFrameAligned(c.Duration, rate) &&
                c.SourcePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
    }

    internal static async Task<NativeMotionCompositionPreparation> PrepareAsync(RenderSequence sequence,
        ExportSettings delivery, IProgress<RenderProgress>? progress, CancellationToken token)
    {
        var lease = new NativeMotionCompositionPreparation(sequence);
        bool Contains(RenderSequence s) => s.Clips.Any(c => c.NestedSequence is { } child &&
            (child.TransparentComposition || Contains(child)));
        if (Environment.GetEnvironmentVariable(OptInVariable) != "1" ||
            !OperatingSystem.IsWindows() || !NativeGpuDecoder.IsInstalled ||
            !GpuWorkloadAdmission.Shared.NativeGpuAllowed || !Contains(sequence))
            return lease;
        try
        {
            // Serialize staging writers and retain the bounded disk lease
            // through the consumer's entire export, not merely preparation.
            await Gate.WaitAsync(token).ConfigureAwait(false);
            lease._held = true;
            foreach (var directory in PendingCleanup.ToArray())
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (Directory.Exists(directory)) Directory.Delete(directory, true);
                    PendingCleanup.Remove(directory);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (PendingCleanup.Count != 0)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
                return lease; // keep original software group until cleanup succeeds
            }
            lease._originalSourceLease = new NativeGpuExportService.SourceReadLease(sequence,token);
            var candidate = await lease.Visit(sequence, delivery, progress, token, 0).ConfigureAwait(false);
            if(lease.PreparedGroups>0)
            {
                try
                {
                    lease._candidateSourceLease = new NativeGpuExportService.SourceReadLease(candidate,token);
                    progress?.Report(new RenderProgress(0,"Checking final parent composition parity…"));
                    await MotionParentParity.ValidateAsync(sequence,candidate,delivery,lease._directory!,token).ConfigureAwait(false);
                    lease.Sequence=candidate;
                }
                catch(OperationCanceledException) { throw; }
                catch(Exception ex) when(ex is NotSupportedException or InvalidOperationException or
                    IOException or InvalidDataException or UnauthorizedAccessException or TimeoutException or
                    ArgumentException or System.ComponentModel.Win32Exception)
                {
                    token.ThrowIfCancellationRequested();
                    DiagnosticsLog.LogIgnored("Native motion final parent parity fallback",ex);
                    lease.PreparedGroups=0;
                    await lease.DisposeAsync().ConfigureAwait(false);
                }
            }
            if(lease.PreparedGroups==0)await lease.DisposeAsync().ConfigureAwait(false);
            return lease;
        }
        catch(OperationCanceledException)
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch(Exception ex) when(ex is NotSupportedException or InvalidOperationException or
            IOException or InvalidDataException or UnauthorizedAccessException or TimeoutException or
            ArgumentException or System.ComponentModel.Win32Exception)
        {
            // Even an initial source lease or staging-directory failure is
            // optional acceleration failure, not a failed software export.
            await lease.DisposeAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            DiagnosticsLog.LogIgnored("Native motion preparation fallback",ex);
            lease.PreparedGroups=0;
            lease.Sequence=sequence;
            return lease;
        }
        catch { await lease.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private async Task<RenderSequence> Visit(RenderSequence scene, ExportSettings delivery,
        IProgress<RenderProgress>? progress, CancellationToken token, int depth)
    {
        if (depth > 32) return scene;
        var clips = new List<RenderClip>(scene.Clips.Count);
        var changed = false;
        foreach (var clip in scene.Clips)
        {
            token.ThrowIfCancellationRequested();
            var next = clip;
            if (clip.NestedSequence is { } child && TimelineRenderService.ConsumesVideo(scene,clip))
            {
                if (child.TransparentComposition)
                {
                    if (Eligible(clip, child, delivery) && _attempted < MaxGroups && _written < MaxBytes)
                    {
                        _attempted++;
                        try
                        {
                            var path = await Stage(child, delivery, progress, token).ConfigureAwait(false);
                            next = clip with { SourcePath = path, NestedSequence = null,
                                IsStillImage = false, HasAudio = false, PreviewVideoPath = null,
                                ColourInfo = new MediaColourInfo(Detected: SourceColourOverride.Rec709,
                                    FullRange: true, Rgb: true), SourceGeneration = path };
                            PreparedGroups++;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or
                            IOException or InvalidDataException or UnauthorizedAccessException or TimeoutException or
                            ArgumentException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
                        {
                            token.ThrowIfCancellationRequested();
                            DiagnosticsLog.LogIgnored("Isolated native motion composition fallback", ex);
                            RendererProfiler.Observe("Native motion group fallback", 1);
                        }
                    }
                }
                else
                {
                    var updated = await Visit(child, delivery, progress, token, depth + 1).ConfigureAwait(false);
                    if (!ReferenceEquals(updated, child)) next = clip with { NestedSequence = updated };
                }
            }
            changed |= !ReferenceEquals(next, clip);
            clips.Add(next);
        }
        return changed ? scene with { Clips = clips.ToArray() } : scene;
    }

    private async Task<string> Stage(RenderSequence child, ExportSettings delivery,
        IProgress<RenderProgress>? progress, CancellationToken token)
    {
        GpuWorkloadAdmission.Shared.RequireNativeGpu();
        var frames = checked((int)NativeGpuExportService.FrameCount(child));
        var samples = NativeGpuExportService.ParityFrames(child, delivery.Width, delivery.Height);
        if (samples.Length > MaxProofFrames)
            throw new NotSupportedException("Motion group exceeds the bounded parity frame budget.");
        _directory ??= Path.Combine(Path.GetTempPath(), "cv-motion-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        var disk = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_directory))!);
        var proofBytes = checked((long)delivery.Width * delivery.Height * 4 * samples.Length);
        var maximum = Math.Min(MaxBytes - _written, disk.AvailableFreeSpace - Reserve - proofBytes);
        if (maximum < 1024 * 1024)
            throw new IOException("Motion group exceeds available staging space.");
        var path = Path.Combine(_directory, _attempted + ".mkv");
        var script = path + ".txt";
        var success = false;
        try
        {
            using var sources = new NativeGpuExportService.SourceReadLease(child, token);
            var settings = new ExportSettings(path, "png", delivery.Width, delivery.Height, 8000);
            var graph = TimelineRenderService.BuildPlainFilterGraph(child, settings,
                includeVideo: true, includeAudio: false, transparent: true);
            var input = new ProcessStartInfo(FfmpegMediaService.FindTool("ffmpeg"))
            { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
            foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin" }) input.ArgumentList.Add(arg);
            TimelineRenderService.AppendExportInputs(input, child);
            var segment = new BackgroundPreviewCache.Segment(0, frames, child.FrameRate,
                "isolated-motion", path, child, graph, Width: delivery.Width, Height: delivery.Height);
            var assets = new List<MediaAsset>();
            foreach (var source in child.Clips.Select(c => c.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase))
                assets.Add(await FfmpegMediaService.ProbeAsync(source, token).ConfigureAwait(false));
            var plan = GpuCompositePlan.Build(child, assets);
            progress?.Report(new RenderProgress(0, "Preparing isolated GPU motion graphics…"));
            await NativeExportWorker.EncodeAsync(plan, child, settings, path, frames, null, token,
                prerenderMaximumBytes: maximum, transparent: true).ConfigureAwait(false);
            var asset = await FfmpegMediaService.ProbeAsync(path, token).ConfigureAwait(false);
            if (!asset.HasVideo || asset.HasAudio || asset.VideoCodec != "png" || asset.PixelFormat != "rgba" ||
                asset.Width != delivery.Width || asset.Height != delivery.Height ||
                !double.IsFinite(asset.DurationSeconds) || !double.IsFinite(asset.FramesPerSecond) ||
                Math.Abs(asset.FramesPerSecond - child.FramesPerSecond) > .001 ||
                Math.Abs(asset.DurationSeconds - child.DurationSeconds) > 1 / child.FramesPerSecond)
                throw new InvalidDataException("Native group lost alpha or frame duration.");
            await NativeGpuPrerender.ValidateSamplesAsync(segment, input, script, path, token,
                requiredFrames: samples, fullResolution: true).ConfigureAwait(false);
            var length = new FileInfo(path).Length;
            if (length <= 0 || length > maximum) throw new IOException("Native group exceeds staging budget.");
            _written += length;
            success = true;
            RendererProfiler.Observe("Native isolated motion groups validated", 1);
            return path;
        }
        finally
        {
            if (!success && File.Exists(path)) File.Delete(path);
            if (File.Exists(script)) File.Delete(script);
        }
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            Interlocked.Exchange(ref _candidateSourceLease,null)?.Dispose();
            Interlocked.Exchange(ref _originalSourceLease,null)?.Dispose();
            if (_directory is not null && _held)
                try { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
                catch (IOException ex) { PendingCleanup.Add(_directory); DiagnosticsLog.LogIgnored("Native motion staging cleanup", ex); }
                catch (UnauthorizedAccessException ex) { PendingCleanup.Add(_directory); DiagnosticsLog.LogIgnored("Native motion staging cleanup", ex); }
        }
        finally { if (_held) { _held = false; Gate.Release(); } }
        return ValueTask.CompletedTask;
    }
}
