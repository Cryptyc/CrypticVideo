using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Explicit, opt-in pixel parity audit of the *same immutable timeline*
/// through (1) the production export filter graph, (2) software preview
/// and (3) the native GPU HLSL compositor. Nothing runs during normal play.
/// Output is measured at 960x540 SDR BGRA8 in integer frame coordinates;
/// compressed delivery encode artefacts and HDR output are out of scope.
/// </summary>
internal static class RenderingFidelityService
{
    internal const int Width = FfmpegMediaService.PreviewWidth;
    internal const int Height = FfmpegMediaService.PreviewHeight;
    internal const int FrameBytes = FfmpegMediaService.FrameByteCount;
    internal const int MaximumSamples = 8;

    internal sealed record Limits(double MaxMeanAbsoluteError,
        double MaxP95ChannelError, double MaxSeverePixelPercent)
    {
        // Preview should be almost identical to its production graph.
        internal static readonly Limits Software = new(3.0, 10, 2.0);
        // D3D11VA/YUV->RGB, texture interpolation and HLSL floating point
        // permit modest colour/raster rounding, not gross visual mismatch.
        internal static readonly Limits Native = new(6.0, 20, 5.0);
    }

    internal sealed record Difference(
        double MeanAbsoluteError, double RootMeanSquareError,
        double PsnrDb, int P95ChannelError, int MaximumChannelError,
        double SeverePixelPercent, double RedBias, double GreenBias,
        double BlueBias, bool Passed);

    internal sealed record FrameResult(
        long Frame, double TimeSeconds,
        Difference SoftwareVsExport,
        Difference? NativeVsExport, Difference? NativeVsSoftware,
        Difference? DeliveryFormatDelta = null)
    {
        public RenderingFidelityRegions.Result? NativeRegions { get; init; }
        public RenderingFidelityRegions.Result? NativePreviewRegions { get; init; }
        public RenderingFidelityRegions.Result? SoftwareRegions { get; init; }
    }

    internal sealed record Report(
        string Status, string GraphSha256, string MediaFingerprint,
        string OutputFormat, string GpuStatus, string? GpuError,
        bool SoftwarePassed, bool NativeAttempted, bool NativeCompared, bool NativePassed,
        int RequestedFrames, IReadOnlyList<FrameResult> Frames,
        string? Warning)
    {
        // Hash the actual FFmpeg executable to identify codec/filter
        // changes across machines without disclosing local file paths.
        public string FfmpegSha256 { get; init; } = "";
        public string FidelityScope { get; init; } =
            "Sampled 960x540 SDR BGRA8 effect parity, before final YUV420p export " +
            "conversion. Not full-resolution, HDR, encoded delivery, monitor " +
            "ICC/display output or complete-timeline certification.";
        public string DeliveryFormatGraphSha256 { get; init; } = "";
        public NativeGpuCompositor.AdapterIdentity? NativeAdapter { get; init; }
    }

    internal static Difference Compare(
        ReadOnlySpan<byte> reference, ReadOnlySpan<byte> actual, Limits limits)
    {
        if (reference.Length != actual.Length ||
            reference.Length == 0 || reference.Length % 4 != 0)
            throw new ArgumentException("BGRA pixel buffers must have identical dimensions.");

        var histogram = new long[256];
        long totalAbs = 0, totalSquared = 0, severe = 0;
        long red = 0, green = 0, blue = 0;
        var max = 0;
        for (var i = 0; i < reference.Length; i += 4)
        {
            var largest = 0;
            for (var channel = 0; channel < 3; channel++)
            {
                var delta = (int)actual[i + channel] - reference[i + channel];
                var abs = Math.Abs(delta);
                histogram[abs]++;
                totalAbs += abs;
                totalSquared += (long)delta * delta;
                largest = Math.Max(largest, abs);
                max = Math.Max(max, abs);
                if (channel == 0) blue += delta;
                else if (channel == 1) green += delta;
                else red += delta;
            }
            if (largest > 30) severe++;
        }
        var pixels = reference.Length / 4;
        var samples = pixels * 3L;
        var threshold = (long)Math.Ceiling(samples * .95);
        long cumulative = 0;
        var p95 = 255;
        for (var i = 0; i < histogram.Length; i++)
        {
            cumulative += histogram[i];
            if (cumulative >= threshold) { p95 = i; break; }
        }
        var mean = totalAbs / (double)samples;
        var mse = totalSquared / (double)samples;
        var severePercent = 100d * severe / pixels;
        return new Difference(mean, Math.Sqrt(mse),
            mse == 0 ? 100d : 10 * Math.Log10(255d * 255d / mse),
            p95, max, severePercent,
            red / (double)pixels, green / (double)pixels, blue / (double)pixels,
            mean <= limits.MaxMeanAbsoluteError &&
            p95 <= limits.MaxP95ChannelError &&
            severePercent <= limits.MaxSeverePixelPercent);
    }

    internal static IReadOnlyList<long> SelectFrames(
        RenderSequence sequence, double start, int samples)
    {
        if (samples is < 1 or > MaximumSamples)
            throw new ArgumentOutOfRangeException(nameof(samples));
        var fps = sequence.FramesPerSecond;
        if (!double.IsFinite(start) || start < 0 ||
            !double.IsFinite(fps) || fps <= 0 ||
            !double.IsFinite(sequence.DurationSeconds) ||
            sequence.DurationSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(start));
        var last = SequenceTimecode.LastExclusive(sequence.DurationSeconds, sequence.FrameRate) - 1;
        var first = Math.Clamp(SequenceTimecode.FrameAt(start,
            sequence.FrameRate), 0, last);
        var ordered = new List<long>(samples);
        void Add(long frame)
        {
            if (ordered.Count < samples && frame >= first && frame <= last &&
                !ordered.Contains(frame))
                ordered.Add(frame);
        }
        Add(first);
        // Prefer actual fade/transition moments before generic intervals.
        // Otherwise a five-frame run sampling the first 15 frames can
        // completely miss a wipe, dissolve or fade beginning at +0.8s.
        var transitions = new SortedSet<long>();
        foreach (var clip in sequence.Clips.Where(c => !c.IsAudio))
        {
            if (clip.VideoFadeIn > 0)
            {
                var at = clip.Start + clip.VideoFadeIn * .5;
                if (at >= start && at <= start + 2)
                    transitions.Add(SequenceTimecode.FrameAt(at,
                        sequence.FrameRate));
            }
            if (clip.VideoFadeOut > 0)
            {
                var at = clip.Start + clip.Duration -
                    clip.VideoFadeOut * .5;
                if (at >= start && at <= start + 2)
                    transitions.Add(SequenceTimecode.FrameAt(at,
                        sequence.FrameRate));
            }
        }
        foreach (var frame in transitions) Add(frame);
        // Consecutive frames detect PTS misalignment and keyframe curves;
        // spaced frames detect temporal flicker and persistent colour casts.
        foreach (var delta in new[] { 1L, 2L, 6L, 15L, 30L, 45L })
            Add(first + delta);
        return ordered.OrderBy(x => x).ToArray();
    }

    private static string Fingerprint(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))
            .ToLowerInvariant();

    private static ExportSettings ReferenceSettings => new(
        "parity-reference.mp4", "libx264", Width, Height, 1000,
        OutputColour: VideoColourSpace.Rec709, SdrPreview: true);

    /// <summary>
    /// The output graph is built from the COMPLETE timeline; only the
    /// terminal output stream is sampled by frame number. No preview slicing
    /// or rebase ever enters the export reference path. The reference is
    /// converted to BGRA before YUV420p; a separate diagnostic pass includes
    /// the actual output-format conversion.
    /// </summary>
    internal static string BuildFullReferenceGraph(
        RenderSequence sequence, IReadOnlyList<long> frames,
        bool deliveryFormat)
    {
        if (frames.Count == 0 || frames.Count > MaximumSamples ||
            frames.Any(frame => frame < 0 || frame >= SequenceTimecode.LastExclusive(
                sequence.DurationSeconds, sequence.FrameRate)) ||
            !frames.SequenceEqual(frames.Distinct().OrderBy(frame => frame)))
            throw new ArgumentException(
                "Reference sample frame numbers must be unique, ordered and bounded.");
        var graph = TimelineRenderService.BuildFilterGraph(
            sequence, ReferenceSettings, includeAudio: false);
        const string output = "format=yuv420p[vout]";
        if (!graph.EndsWith(output, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "Unexpected production SDR export format; parity cannot " +
                "safely bypass the output colour conversion.");
        var selection = string.Join("+", frames.Select(frame =>
            "eq(n\\," + frame.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")"));
        var conversion = deliveryFormat ? "format=yuv420p" : "format=bgra";
        return graph[..^output.Length] + conversion +
            "[cv_fidelity_full];[cv_fidelity_full]select='" + selection +
            "',format=bgra[vout]";
    }

    // Export input assembly must not open preview proxies or use a
    // preview-specific input span. Preserve selected frame timestamps and
    // disable FFmpeg's CFR duplication of gaps between sparse samples.
    internal static ProcessStartInfo FullReferenceProcessInfo(RenderSequence sequence,
        string script, int samples, string executable)
    {
        if (samples is < 1 or > MaximumSamples)
            throw new ArgumentOutOfRangeException(nameof(samples));
        var info = new ProcessStartInfo
        {
            FileName = executable, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin",
            "-filter_complex_threads", "2" }) info.ArgumentList.Add(arg);
        TimelineRenderService.AppendExportInputs(info, sequence);
        foreach (var arg in new[] { "-/filter_complex", script, "-map", "[vout]",
            "-an", "-fps_mode", "passthrough", "-pix_fmt", "bgra",
            "-threads:v", "1", "-frames:v", samples.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-f", "rawvideo", "pipe:1" }) info.ArgumentList.Add(arg);
        return info;
    }

    internal static async Task<IReadOnlyDictionary<long, byte[]>>
        RenderFullReferenceAsync(RenderSequence sequence,
        IReadOnlyList<long> frames, bool deliveryFormat,
        CancellationToken cancellation)
    {
        var script = Path.Combine(Path.GetTempPath(),
            "cv-parity-full-" + Guid.NewGuid().ToString("N") + ".txt");
        Process? process = null;
        ChildProcess? child = null;
        Task<string>? stderr = null;
        try
        {
            await File.WriteAllTextAsync(script,
                BuildFullReferenceGraph(sequence, frames, deliveryFormat),
                cancellation);
            // Preserve the source timebase; passthrough prevents sparse
            // selections from being duplicated to fill their timestamp gaps.
            // Stop once the last requested sample is emitted.
            child = await ChildProcess.StartScheduledAsync(
                FullReferenceProcessInfo(sequence, script, frames.Count,
                    FfmpegMediaService.FindTool("ffmpeg")),
                "Fidelity export reference", cancellation, GlobalResourceManager.Priority.Normal,
                cpu: 2, disk: 2, drainErrors: false, executionLimit: TimeSpan.FromMinutes(3));
            process = child.Process;
            cancellation = child.ExecutionToken;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            using var kill = timeout.Token.Register(() =>
                FfmpegMediaService.Kill(process));
            stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            var output = new Dictionary<long, byte[]>(frames.Count);
            foreach (var frame in frames)
            {
                var pixels = new byte[FrameBytes];
                try
                {
                    await process.StandardOutput.BaseStream.ReadExactlyAsync(
                        pixels, timeout.Token);
                }
                catch (EndOfStreamException)
                {
                    await process.WaitForExitAsync(timeout.Token);
                    throw new InvalidOperationException(
                        "Full export graph stopped before sampled frame " +
                        frame + ": " + await stderr);
                }
                catch (OperationCanceledException) when (
                    !cancellation.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        "Full export graph exceeded its three-minute " +
                        "fidelity reference budget.");
                }
                output.Add(frame, pixels);
            }
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0)
                throw new InvalidOperationException(
                    "Full export graph failed: " + await stderr);
            return output;
        }
        finally
        {
            try
            {
                if (child is not null) await child.DisposeAsync();
                if (stderr is not null)
                {
                    try { await stderr.WaitAsync(TimeSpan.FromSeconds(5)); }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException
                        or OperationCanceledException or TimeoutException) { }
                }
            }
            finally
            {
                try { File.Delete(script); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static async Task<byte[]> RenderPreviewAsync(
        RenderSequence sequence, double time, CancellationToken cancellation)
    {
        var slice = TimelinePreviewGraph.ForVideo(TimelinePreviewGraph.Slice(
            sequence, time, 1d / sequence.FramesPerSecond));
        var script = Path.Combine(Path.GetTempPath(),
            "cv-parity-preview-" + Guid.NewGuid().ToString("N") + ".txt");
        Process? process = null;
        ChildProcess? child = null;
        Task<string>? stderr = null;
        try
        {
            await File.WriteAllTextAsync(script,
                TimelinePreviewGraph.VideoFilter(slice), cancellation);
            child = await ChildProcess.StartScheduledTrackedAsync(
                () => FfmpegTimelinePreviewPlayer.StartProcess(slice, script,
                    video: true, hardware: false, maxFrames: 1),
                "Fidelity preview comparison", cancellation, GlobalResourceManager.Priority.Normal,
                cpu: 2, disk: 2, drainErrors: false);
            process = child.Process;
            cancellation = child.ExecutionToken;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            using var kill = timeout.Token.Register(() =>
                FfmpegMediaService.Kill(process));
            stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            var pixels = new byte[FrameBytes];
            try
            {
                await process.StandardOutput.BaseStream.ReadExactlyAsync(
                    pixels, timeout.Token);
            }
            catch (EndOfStreamException)
            {
                await process.WaitForExitAsync(timeout.Token);
                throw new InvalidOperationException(
                    "Software preview produced an incomplete BGRA frame: " +
                    await stderr);
            }
            catch (OperationCanceledException) when (
                !cancellation.IsCancellationRequested)
            {
                throw new TimeoutException(
                    "Preview frame exceeded 45 seconds.");
            }
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0)
                throw new InvalidOperationException(
                    "Software preview failed: " + await stderr);
            return pixels;
        }
        finally
        {
            try
            {
                if (child is not null) await child.DisposeAsync();
                if (stderr is not null)
                {
                    try { await stderr.WaitAsync(TimeSpan.FromSeconds(5)); }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException
                        or OperationCanceledException or TimeoutException) { }
                }
            }
            finally
            {
                try { File.Delete(script); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static byte[] CaptureNative(
        NativeGpuCompositor renderer, GpuCompositePlan plan,
        double time, CancellationToken cancellation)
    {
        var (sourceTimes, uniforms) = plan.Evaluate(time);
        var started = Stopwatch.StartNew();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            var frame = renderer.Render(sourceTimes, uniforms, 0, out _);
            if (frame == NativeGpuCompositor.FrameStatus.Presented)
                return renderer.CaptureFrame(0, Width, Height);
            if (started.Elapsed > TimeSpan.FromSeconds(5))
                throw new TimeoutException(
                    "D3D11VA did not produce a parity sample in five seconds.");
            Thread.Sleep(20);
        }
    }

    internal static async Task<Report> RunAsync(
        RenderSequence snapshot, IReadOnlyList<MediaAsset> media,
        double at, int samples, IProgress<string>? progress,
        CancellationToken cancellation, IReadOnlyList<long>? frameIndices = null,
        string? spatialReportDirectory = null)
    {
        if (samples is < 1 or > MaximumSamples)
            throw new ArgumentOutOfRangeException(nameof(samples));
        IReadOnlyList<long> frames = frameIndices?.ToArray() ?? SelectFrames(snapshot, at, samples);
        if (TimelineNestedGraph.LeafInputs(snapshot).Any(c => !c.IsAudio && c.PreviewVideoPath is not null))
            throw new ArgumentException("Fidelity audit requires an original-media snapshot.", nameof(snapshot));
        if (frames.Count != samples && frameIndices is not null)
            throw new ArgumentException("Explicit fidelity samples must match the requested count.", nameof(frameIndices));
        if (frames.Count == 0)
            throw new InvalidOperationException("No frames remain to validate.");

        // Identity describes the full, untrimmed production graph, not
        // the first viewport slice. Source hashes are content-addressed.
        var productionGraph = TimelineRenderService.BuildFilterGraph(
            snapshot, ReferenceSettings, includeAudio: false);
        var graphSha256 = Fingerprint(productionGraph);
        var formatGraphSha256 = Fingerprint(
            BuildFullReferenceGraph(snapshot, frames, deliveryFormat: true));
        var mediaFingerprint = await RenderingFidelitySourceIdentity.FingerprintAsync(
            snapshot, forceContentRead: false, cancellation);
        string ffmpegSha256;
        using (var ffmpegBinary = File.OpenRead(
            FfmpegMediaService.FindTool("ffmpeg")))
            ffmpegSha256 = Convert.ToHexString(
                SHA256.HashData(ffmpegBinary)).ToLowerInvariant();

        // Render BOTH full-timeline references using selected frame indices.
        // BGRA (pre-export conversion) is the comparison reference; the
        // YUV420p delivery conversion is a separate non-gating diagnostic.
        progress?.Report("Sampling complete production export graph…");
        var references = await RenderFullReferenceAsync(snapshot, frames,
            deliveryFormat: false, cancellation);
        progress?.Report("Measuring export YUV420p format conversion…");
        var delivery = await RenderFullReferenceAsync(snapshot, frames,
            deliveryFormat: true, cancellation);

        var results = new List<FrameResult>(frames.Count);
        string? gpuError = null;
        var gpuAttempted = false;
        NativeGpuCompositor? native = null;
        NativeGpuCompositor.AdapterIdentity? nativeAdapter = null;
        GpuCompositePlan? plan = null;
        if (!OperatingSystem.IsWindows() || !NativeGpuDecoder.IsInstalled)
            gpuError = "The optional native D3D11VA/HLSL module is unavailable.";
        else
        {
            try
            {
                plan = GpuCompositePlan.Build(snapshot, media);
                native = NativeGpuCompositor.Open(plan, Width, Height);
                nativeAdapter = native.ReadAdapterIdentity();
            }
            catch (Exception ex) when (
                ex is NotSupportedException or InvalidOperationException or
                ArgumentException or DllNotFoundException or
                BadImageFormatException or EntryPointNotFoundException or
                TypeInitializationException or FileLoadException)
            {
                // Planning and device initialisation are availability tests,
                // not evidence of a *rendered pixel* mismatch.
                gpuError = ex.Message;
                native?.Dispose();
                native = null;
            }
        }

        try
        {
            foreach (var frame in frames)
            {
                cancellation.ThrowIfCancellationRequested();
                var time = SequenceTimecode.SecondsAt(frame, snapshot.FrameRate);
                progress?.Report($"Comparing frame {frame} ({results.Count + 1}/{frames.Count})…");
                var reference = references[frame];
                var preview = await RenderPreviewAsync(
                    snapshot, time, cancellation);
                var softwareDiff = Compare(reference, preview, Limits.Software);
                RenderingFidelityRegions.Result? softwareRegions = null, nativeRegions = null, nativePreviewRegions = null;
                if (spatialReportDirectory is not null)
                {
                    softwareRegions = RenderingFidelityRegions.Compare(reference, preview, Limits.Software);
                    if (!softwareRegions.Passed)
                    {
                        softwareDiff = softwareDiff with { Passed = false };
                        RenderingFidelityRegions.WriteDiff(Path.Combine(spatialReportDirectory,
                            $"frame-{frame}-audit-software.ppm"), reference, preview);
                    }
                }
                var formatDelta = Compare(reference, delivery[frame],
                    Limits.Software); // informational only: YUV420p is lossy.
                Difference? nativeExport = null, nativePreview = null;
                if (native is not null && plan is not null)
                {
                    try
                    {
                        gpuAttempted = true;
                        var gpuPixels = CaptureNative(native, plan, time,
                            cancellation);
                        nativeExport = Compare(reference, gpuPixels, Limits.Native);
                        nativePreview = Compare(preview, gpuPixels, Limits.Native);
                        if (spatialReportDirectory is not null)
                        {
                            nativeRegions = RenderingFidelityRegions.Compare(reference, gpuPixels, Limits.Native);
                            nativePreviewRegions = RenderingFidelityRegions.Compare(preview, gpuPixels, Limits.Native);
                            if (!nativeRegions.Passed)
                            {
                                nativeExport = nativeExport with { Passed = false };
                                RenderingFidelityRegions.WriteDiff(Path.Combine(spatialReportDirectory,
                                    $"frame-{frame}-native-reference.ppm"), reference, gpuPixels);
                            }
                            if (!nativePreviewRegions.Passed)
                            {
                                nativePreview = nativePreview with { Passed = false };
                                RenderingFidelityRegions.WriteDiff(Path.Combine(spatialReportDirectory,
                                    $"frame-{frame}-native-preview.ppm"), preview, gpuPixels);
                            }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        // Preserve any earlier measured mismatches, but do
                        // NOT blacklist a working renderer on device/ABI/
                        // readback failure alone.
                        gpuError = ex.Message;
                        native.Dispose();
                        native = null;
                    }
                }
                results.Add(new FrameResult(frame, time, softwareDiff,
                    nativeExport, nativePreview, formatDelta)
                { SoftwareRegions = softwareRegions, NativeRegions = nativeRegions,
                    NativePreviewRegions = nativePreviewRegions });
            }
        }
        finally { native?.Dispose(); }

        var softPass = results.All(r => r.SoftwareVsExport.Passed);
        var nativeCompared = results.Count > 0 &&
            results.All(r => r.NativeVsExport is not null);
        var nativeMismatch = results.Any(r =>
            r.NativeVsExport is { Passed: false });
        var nativePass = nativeCompared && !nativeMismatch;
        var status = DecideStatus(softPass, nativeCompared, nativePass,
            nativeMismatch, gpuAttempted, gpuError);
        return new Report(status, graphSha256, mediaFingerprint,
            $"{Width}x{Height} SDR Rec.709 BGRA8 effect parity; " +
            "YUV420p delivery-format differences reported separately",
            nativeCompared ? "Compared" :
                gpuAttempted ? "Incomplete capture" : "Unavailable",
            gpuError, softPass, gpuAttempted, nativeCompared, nativePass,
            frames.Count, results,
            "Only sampled original-media SDR effects at 960x540 are tested. " +
            "Full export graph is authoritative; preview slicing is tested " +
            "independently. YUV420p delivery conversion is a diagnostic, " +
            "never a GPU-failure trigger. This is not HDR, full-resolution, " +
            "display-ICC, encoded-delivery or all-frame certification.")
        {
            FfmpegSha256 = ffmpegSha256,
            DeliveryFormatGraphSha256 = formatGraphSha256,
            NativeAdapter = nativeAdapter
        };
    }

    /// <summary>
    /// Preserve separate failure domains; never hide a native mismatch
    /// behind a software mismatch or turn device unavailability into a
    /// failed visual comparison.
    /// </summary>
    internal static string DecideStatus(bool softwarePassed,
        bool nativeCompared, bool nativePassed, bool nativeMismatch,
        bool nativeAttempted, string? gpuError)
    {
        if (nativeMismatch)
            return softwarePassed ? "NativeMismatch" : "MultipleMismatches";
        if (!softwarePassed) return "SoftwareMismatch";
        if (nativeCompared) return nativePassed ? "Passed" : "NativeMismatch";
        if (nativeAttempted) return "NativeCaptureFailed";
        return gpuError is null ? "Inconclusive" : "NativeUnavailable";
    }

    /// <summary>Only actual GPU pixels differing from the unquantised
    /// full-export reference may blacklist GPU FX. Never infer defective
    /// HLSL from software preview, unsupported plans, driver setup errors,
    /// YUV420p quantisation or an incomplete diagnostic readback.</summary>
    internal static bool MustFallback(Report report) =>
        report.Frames.Any(frame =>
            frame.NativeVsExport is { Passed: false });

    internal static string ToJson(Report report) =>
        JsonSerializer.Serialize(report, new JsonSerializerOptions
        { WriteIndented = true });

    internal static string Format(Report report)
    {
        var lines = new List<string>
        {
            "PREVIEW / EXPORT PIXEL FIDELITY",
            "Status: " + report.Status,
            "Reference: production FFmpeg export video graph (unencoded)",
            "Software: FFmpeg preview video graph",
            "Native GPU: " + report.GpuStatus,
            "Format: " + report.OutputFormat,
            "Graph SHA-256: " + report.GraphSha256,
            "Delivery-format sample graph SHA-256: " + report.DeliveryFormatGraphSha256,
            "Media fingerprint: " + report.MediaFingerprint,
            "FFmpeg binary SHA-256: " + report.FfmpegSha256,
            "VERIFICATION SCOPE: " + report.FidelityScope,
            "Thresholds (MAE / P95 / >30 channel delta pixels):",
            $"  Preview: {Limits.Software.MaxMeanAbsoluteError:0.0} / " +
                $"{Limits.Software.MaxP95ChannelError:0} / " +
                $"{Limits.Software.MaxSeverePixelPercent:0.0}%",
            $"  Native:  {Limits.Native.MaxMeanAbsoluteError:0.0} / " +
                $"{Limits.Native.MaxP95ChannelError:0} / " +
                $"{Limits.Native.MaxSeverePixelPercent:0.0}%",
            "",
            "Export-format quantisation is measured but NEVER gates GPU FX.",
            "Native/preview differences are diagnostic; only native/complete-export",
            "differences can trigger the visual-fidelity GPU fallback.",
            "",
            "Frame    Comparison         MAE     PSNR     P95   Max  Severe   Result",
            "-------------------------------------------------------------------"
        };
        foreach (var f in report.Frames)
        {
            void Line(string name, Difference? diff, bool informational = false)
            {
                if (diff is null) return;
                lines.Add($"{f.Frame,6}   {name,-17} " +
                    $"{diff.MeanAbsoluteError,5:0.00} " +
                    $"{diff.PsnrDb.ToString("0.0").PadLeft(5),5} " +
                    $"{diff.P95ChannelError,6} {diff.MaximumChannelError,5} " +
                    $"{diff.SeverePixelPercent,6:0.0}% " +
                    (informational ? "INFO" : diff.Passed ? "PASS" : "FAIL"));
            }
            Line("Preview/export", f.SoftwareVsExport);
            Line("GPU/export", f.NativeVsExport);
            Line("GPU/preview", f.NativeVsSoftware, informational: true);
            Line("Export YUV420p", f.DeliveryFormatDelta, informational: true);
            if (f.NativeVsExport is { } gpu &&
                Math.Max(Math.Abs(gpu.RedBias), Math.Max(
                    Math.Abs(gpu.GreenBias), Math.Abs(gpu.BlueBias))) >= 1)
                lines.Add($"         GPU mean colour bias (R/G/B): " +
                    $"{gpu.RedBias:+0.00;-0.00;0.00}/" +
                    $"{gpu.GreenBias:+0.00;-0.00;0.00}/" +
                    $"{gpu.BlueBias:+0.00;-0.00;0.00}");
        }
        if (!string.IsNullOrWhiteSpace(report.GpuError))
            lines.Add("GPU availability/capture detail: " + report.GpuError);
        if (report.Warning is { } note)
            lines.Add("\nScope: " + note);
        return string.Join(Environment.NewLine, lines);
    }
}
