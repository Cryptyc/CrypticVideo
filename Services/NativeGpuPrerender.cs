using System.Diagnostics;
using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Experimental GPU-composited opaque SDR tiles. The worker
/// reads BGRA back once per frame for lossless FFV1; the live GPU surface
/// is never captured. Unsupported sources retain the software renderer.</summary>
internal static class NativeGpuPrerender
{
    internal const string OptInVariable = "CRYPTICVIDEO_EXPERIMENTAL_GPU_PRERENDER";
    internal const string CachePolicyVersion = "gpu-preferred-png-sampled-sdr-v3";
    internal const string PlaybackOptInVariable = "CRYPTICVIDEO_EXPERIMENTAL_GPU_PRERENDER_PLAYBACK";
    internal const string PlaybackPolicyVersion = "native-h264-playback-v1";
    internal static bool PlaybackEnabled => Enabled &&
        string.Equals(Environment.GetEnvironmentVariable(PlaybackOptInVariable), "1", StringComparison.Ordinal);
    internal static bool Enabled => GpuWorkloadAdmission.Shared.NativeGpuAllowed &&
        NativeGpuDecoder.IsInstalled &&
        string.Equals(Environment.GetEnvironmentVariable(OptInVariable), "1", StringComparison.Ordinal);

    internal const string HdrOptInVariable = "CRYPTICVIDEO_EXPERIMENTAL_HDR_PRERENDER";
    internal const string HdrPolicyVersion = "native-main10-hdr-inspection-v1";
    internal static bool HdrEnabled => Enabled && NativeGpuExportService.Enabled &&
        Environment.GetEnvironmentVariable(HdrOptInVariable) == "1" &&
        Environment.GetEnvironmentVariable(NativeGpuExportService.HdrOptInVariable) == "1";

    internal static RenderSequence? HdrCandidate(RenderSequence slice)
    {
        if (!VideoColourManagement.Hdr(slice.ColourSettings?.WorkingSpace ?? VideoColourSpace.Rec709) ||
            slice.VideoPrerollFrames != 0 || Math.Abs(slice.Settings.AspectRatio - 16d / 9d) > .001 ||
            !slice.FrameRate.IsValid || TemporalVideoHistory.HasClockEffects(slice) ||
            !NativeGpuExportService.IsFrameAligned(slice.DurationSeconds, slice.FrameRate) ||
            slice.Clips.Count is < 1 or > GpuCompositePlan.MaximumVideoSources ||
            !slice.Clips.Any(c => c.Start == 0 && c.Duration > 0)) return null;
        // A sliced animated effect cannot be reset to the start of the tile.
        // Admit only static original video; other HDR content stays live.
        if (slice.Clips.Any(c => c.IsAudio || c.IsStillImage || c.IsAdjustmentLayer ||
            c.NestedSequence is not null || c.PreviewVideoPath is not null ||
            c.PreviewIntermediate is not null || c.TimeRemap.Enabled ||
            c.StableVideoClock || c.Keyframes.Count != 0 ||
            c.Effects.Grade is { Enabled: true, IsNeutral: false } ||
            c.Effects.EffectPreset is not (ClipEffectPreset.None or ClipEffectPreset.Grayscale) ||
            c.BlendMode != ClipBlendMode.Normal || c.CaptionText is not null ||
            c.Effects.Key is { Mode: not VideoKeyMode.Off } ||
            c.SourceEffects?.Any(e=>e.Enabled && !StackEffectRules.IsAudio(e.Kind)) == true ||
            !GpuCompositePlan.SupportsHdrSource(c.ColourInfo) ||
            c.VideoTransition != VideoTransitionKind.None || c.VideoFadeIn != 0 ||
            c.VideoFadeOut != 0 || c.VideoFadeLead > 1e-8 ||
            c.Effects.Masks?.Any(m => m.Enabled) == true ||
            (c.SoftwareEffectStack ?? c.Effects.EffectStack)?.Any(e => e.Enabled) == true ||
            !NativeGpuExportService.IsFrameAligned(c.Start, slice.FrameRate) ||
            !NativeGpuExportService.IsFrameAligned(c.Duration, slice.FrameRate) ||
            !NativeGpuExportService.IsFrameAligned(c.SourceIn, slice.FrameRate))) return null;
        return slice with { Clips = slice.Clips.Select(c => c with
        {
            HasAudio = false, SoftwareEffectStack = null, SoftwareEffectTimeOffset = 0
        }).ToArray() };
    }

    internal static async Task RenderHdrAsync(BackgroundPreviewCache.Segment segment,
        string destination, long maximum, CancellationToken token)
    {
        var candidate = HdrCandidate(segment.Slice);
        if (!HdrEnabled || candidate is null || segment.Width <= 960)
            throw new NotSupportedException("Native HDR inspection render is unavailable.");
        // The delivery service stages both encoder and mux files. Reserve
        // room for two bounded payloads and do not let cache pruning see
        // those staging files as completed tiles.
        var bitrate = Math.Clamp((int)(segment.Width * (long)segment.Height * 30 / 1000), 8000, 120000);
        var budget = maximum / 2;
        if (budget < Math.Max(1024 * 1024, bitrate * 1000L / 8 * candidate.DurationSeconds * 2))
            throw new IOException("Insufficient staging budget for HDR intermediate.");
        var folder = Path.Combine(Path.GetDirectoryName(destination)!, ".hdr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var staged = Path.Combine(folder, "tile.mp4");
            var settings = new ExportSettings(staged, "auto", segment.Width, segment.Height, bitrate,
                Codec: ExportVideoCodec.Hevc, Mode: ExportEncoderMode.HardwareOnly,
                OutputColour: candidate.ColourSettings!.WorkingSpace);
            await NativeGpuExportService.RenderAsync(candidate, settings, null, token,
                maximumVideoBytes: budget).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!File.Exists(staged) || new FileInfo(staged).Length > budget)
                throw new IOException("HDR intermediate exceeded its staging allowance.");
            File.Move(staged, destination);
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (IOException ex) { DiagnosticsLog.LogIgnored("HDR staging cleanup", ex); }
            catch (UnauthorizedAccessException ex) { DiagnosticsLog.LogIgnored("HDR staging cleanup", ex); }
        }
    }

    // A sliced snapshot can carry original software animation endpoints.
    // Never erase those for clock-sensitive content; only static effects
    // may be normalized to the native original-stack representation.
    internal static RenderSequence? Candidate(RenderSequence slice)
    {
        if (slice.VideoPrerollFrames != 0 ||
            (slice.ColourSettings?.WorkingSpace ?? VideoColourSpace.Rec709) != VideoColourSpace.Rec709 ||
            Math.Abs(slice.Settings.AspectRatio - 16d / 9d) > .001 ||
            !slice.FrameRate.IsValid ||
            !NativeGpuExportService.IsFrameAligned(slice.DurationSeconds, slice.FrameRate) ||
            TemporalVideoHistory.HasClockEffects(slice) ||
            !slice.Clips.Any(c => !c.IsAudio && !c.IsAdjustmentLayer && !c.IsStillImage))
            return null;
        foreach (var c in slice.Clips)
        {
            if (c.IsAudio || c.IsStillImage || c.NestedSequence is not null ||
                !string.IsNullOrEmpty(c.PreviewVideoPath) ||
                (!c.IsAdjustmentLayer && (c.SourcePath.StartsWith(@"\\", StringComparison.Ordinal) ||
                    !NativeGpuExportService.IsFrameAligned(c.SourceIn, slice.FrameRate))) ||
                !NativeGpuExportService.IsFrameAligned(c.Start, slice.FrameRate) ||
                !NativeGpuExportService.IsFrameAligned(c.Duration, slice.FrameRate) ||
                c.VideoFadeLead > 1e-8 || c.VideoTransition != VideoTransitionKind.None ||
                c.VideoFadeIn != 0 || c.VideoFadeOut != 0 ||
                c.Keyframes.Count != 0 ||
                (c.SoftwareEffectStack ?? c.Effects.EffectStack)?.Any(e => e.Enabled &&
                    (StackEffectRules.HasParameterKeys(e) || StackEffectRules.IsTemporal(e.Kind) ||
                        e.Kind is StackEffectKind.FilmGrain or StackEffectKind.AnimatedFilmGrain)) == true ||
                c.ColourInfo is { } colour && (colour.Profile != VideoColourSpace.Rec709 ||
                    colour.BitDepth != 8 || colour.FullRange || colour.Rgb ||
                    colour.Override != SourceColourOverride.Auto))
                return null;
        }
        return slice with
        {
            Clips = slice.Clips.Select(c => c with
            {
                SoftwareEffectStack = null, SoftwareEffectTimeOffset = 0
            }).ToArray()
        };
    }

    internal static async Task<bool> TryRenderAsync(BackgroundPreviewCache.Segment segment,
        ProcessStartInfo softwareInputs, string script, string destination,
        long maximum, CancellationToken token, bool requireNative = false,
        bool transparent = false, bool gpuEncode = false)
    {
        if (transparent && gpuEncode) throw new ArgumentException("H264 cannot preserve alpha.");
        var candidate = Candidate(segment.Slice);
        if (candidate is null || !Enabled)
        {
            if (requireNative)
            {
                GpuWorkloadAdmission.Shared.RequireNativeGpu();
                throw new NotSupportedException("Native pre-render candidate is unavailable.");
            }
            return false;
        }
        try
        {
            using var sources = new NativeGpuExportService.SourceReadLease(candidate, token);
            var assets = new List<MediaAsset>();
            foreach (var path in candidate.Clips.Where(c => !c.IsAdjustmentLayer)
                .Select(c => c.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                var asset = await FfmpegMediaService.ProbeAsync(path, token).ConfigureAwait(false);
                if (!asset.HasVideo || asset.ColourInfo is not
                    { BitDepth: 8, FullRange: false, Rgb: false, Profile: VideoColourSpace.Rec709 } ||
                    asset.PixelFormat is not ("yuv420p" or "nv12") ||
                    asset.RotationDegrees != 0 || asset.VariableFrameCadence == true ||
                    !double.IsFinite(asset.FramesPerSecond) ||
                    !double.IsFinite(asset.NominalFramesPerSecond) ||
                    Math.Abs(asset.FramesPerSecond - candidate.FramesPerSecond) > .001 ||
                    Math.Abs(asset.NominalFramesPerSecond - candidate.FramesPerSecond) > .001)
                    throw new NotSupportedException("Native pre-render requires matching unrotated 8-bit Rec.709 video.");
                assets.Add(asset);
            }
            var plan = GpuCompositePlan.Build(candidate, assets);
            var bitrate = Math.Clamp((int)(segment.Width * (long)segment.Height * 30 / 1000), 8000, 120000);
            var settings = new ExportSettings(destination, gpuEncode ? "auto" : "png",
                segment.Width, segment.Height, bitrate);
            await NativeExportWorker.EncodeAsync(plan, candidate, settings, destination,
                segment.FrameCount, null, token, maximum, transparent, gpuEncode).ConfigureAwait(false);
            if (!File.Exists(destination) || new FileInfo(destination).Length > maximum)
                throw new IOException("Native intermediate exceeded its disk allowance.");
            token.ThrowIfCancellationRequested();
            if (gpuEncode)
            {
                var encoded = await FfmpegMediaService.ProbeAsync(destination, token).ConfigureAwait(false);
                if (!encoded.HasVideo || encoded.HasAudio || encoded.Width != segment.Width ||
                    encoded.Height != segment.Height || encoded.VideoCodec != "h264" ||
                    encoded.PixelFormat != "yuv420p" ||
                    encoded.ColourInfo.Detected != SourceColourOverride.Rec709 ||
                    encoded.ColourInfo.FullRange || encoded.ColourInfo.Rgb ||
                    !double.IsFinite(encoded.FramesPerSecond) || !double.IsFinite(encoded.DurationSeconds) ||
                    Math.Abs(encoded.FramesPerSecond - segment.Fps) > .001 ||
                    Math.Abs(encoded.DurationSeconds - segment.FrameCount / segment.Fps) > 1 / segment.Fps)
                    throw new InvalidDataException("Invalid native GPU playback stream.");
            }
            else
            {
                var encoded = await FfmpegMediaService.ProbeAsync(destination, token).ConfigureAwait(false);
                if (!encoded.HasVideo || encoded.HasAudio || encoded.VideoCodec != "png" ||
                    encoded.PixelFormat != "rgba" || encoded.Width != segment.Width ||
                    encoded.Height != segment.Height)
                    throw new InvalidDataException("Invalid GPU lossless RGBA intermediate.");
            }
            await ValidateSamplesAsync(segment, softwareInputs, script, destination, token)
                .ConfigureAwait(false);
            RendererProfiler.Observe("Native GPU pre-render validated tiles", 1);
            return true;
        }
        catch (Exception ex) when (!requireNative && (ex is NotSupportedException or
            InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException or
            TimeoutException or ArgumentException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception))
        {
            token.ThrowIfCancellationRequested();
            // Never publish a failed or unqualified native candidate. The
            // caller renders the original software graph into a new partial.
            if (File.Exists(destination)) File.Delete(destination);
            DiagnosticsLog.LogIgnored("Native GPU pre-render fallback", ex);
            RendererProfiler.Observe("Native GPU pre-render fallback tiles", 1);
            return false;
        }
    }

    internal static int[] SampleFrames(int count)
    {
        if (count < 1 || count > NativeExportWorker.MaximumClipFrames)
            throw new ArgumentOutOfRangeException(nameof(count));
        return new[] { 0, count / 2, count - 1 }.Distinct().ToArray();
    }

    private static async Task ValidateSamplesAsync(BackgroundPreviewCache.Segment segment,
        ProcessStartInfo softwareInputs, string script, string destination, CancellationToken token)
    {
        var frames = SampleFrames(segment.FrameCount);
        var expression = string.Join("+", frames.Select(f =>
            "eq(n," + f.ToString(CultureInfo.InvariantCulture) + ")"));
        const int width = 960, height = 540;
        var filter = $"select='{expression}',scale={width}:{height}:flags=bilinear,format=bgra";
        var sampleScript = script + ".samples";
        try
        {
            await File.WriteAllTextAsync(sampleScript, segment.Graph.TrimEnd().TrimEnd(';') +
                $";[vout]{filter}[nativecheck]", token).ConfigureAwait(false);
            var reference = NewTool(softwareInputs.FileName);
            foreach (var arg in softwareInputs.ArgumentList)
                reference.ArgumentList.Add(arg == script ? sampleScript : arg);
            reference.ArgumentList.Add("-/filter_complex");
            reference.ArgumentList.Add(sampleScript);
            reference.ArgumentList.Add("-map");
            reference.ArgumentList.Add("[nativecheck]");
            Finish(reference);
            var actual = NewTool(softwareInputs.FileName);
            foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin",
                "-i", destination, "-vf", filter }) actual.ArgumentList.Add(arg);
            Finish(actual);
            var expected = await ReadSamplesAsync(reference, frames.Length, width * height * 4, token);
            var captured = await ReadSamplesAsync(actual, frames.Length, width * height * 4, token);
            for (int i = 0; i < frames.Length; i++)
            {
                var diff = RenderingFidelityService.Compare(expected[i], captured[i],
                    RenderingFidelityService.Limits.Native);
                if (!diff.Passed || !AlphaMatches(expected[i], captured[i]))
                    throw new InvalidDataException($"Native pre-render parity failed at tile frame {frames[i]}.");
            }
        }
        finally { if (File.Exists(sampleScript)) File.Delete(sampleScript); }
    }

    internal static bool AlphaMatches(byte[] expected, byte[] actual)
    {
        if (expected.Length != actual.Length || expected.Length % 4 != 0) return false;
        for (int i = 3; i < expected.Length; i += 4)
            if (expected[i] != actual[i]) return false;
        return true;
    }

    private static ProcessStartInfo NewTool(string tool) => new()
    {
        FileName = tool, UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardOutput = true, RedirectStandardError = true
    };

    private static void Finish(ProcessStartInfo info)
    {
        foreach (var arg in new[] { "-an", "-fps_mode", "passthrough",
            "-threads", "2", "-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1" })
            info.ArgumentList.Add(arg);
    }

    private static async Task<byte[][]> ReadSamplesAsync(ProcessStartInfo info, int count,
        int bytes, CancellationToken token)
    {
        await using var child = await ChildProcess.StartScheduledAsync(info,
            "Native pre-render parity", token, GlobalResourceManager.Priority.Normal,
            cpu: 2, disk: 2, executionLimit: TimeSpan.FromMinutes(3)).ConfigureAwait(false);
        var output = child.Process.StandardOutput.BaseStream;
        var result = new byte[count][];
        for (int i = 0; i < count; i++)
        {
            result[i] = new byte[bytes];
            await output.ReadExactlyAsync(result[i], child.ExecutionToken).ConfigureAwait(false);
        }
        var extra = new byte[1];
        if (await output.ReadAsync(extra, child.ExecutionToken).ConfigureAwait(false) != 0)
            throw new InvalidDataException("Unexpected pre-render parity frame count.");
        await child.Process.WaitForExitAsync(child.ExecutionToken).ConfigureAwait(false);
        var errors = await child.Errors.ConfigureAwait(false);
        child.ThrowIfStopped();
        if (child.Process.ExitCode != 0)
            throw new IOException("Pre-render parity decode failed: " + errors);
        return result;
    }
}
