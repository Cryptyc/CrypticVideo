using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Full-parity bridge for nested sequences, adjustment/effect graphs, HDR
/// tone mapping and complex titles not yet executable as native D3D11 nodes.
///
/// EXPLICIT HYBRID MODE ONLY: use the exact production FFmpeg graph to
/// prepare one high-bitrate Rec.709 preview file, then persistently decode
/// and display that file via the Phase 4 native GPU renderer. This provides
/// correct colour/timing and avoids falsely claiming HDR-native shaders or
/// live GPU nested subgraph support. Edit invalidation and cancellability
/// are owned by the caller.
/// </summary>
internal static class GpuAdvancedPreparationService
{
    private const int DefaultWidth = 960;
    private const int DefaultHeight = 540;
    private const int DefaultBitrateKbps = 20000;
    private const int MonitorWidth = 1920;
    private const int MonitorHeight = 1080;
    private const int MonitorBitrateKbps = 35000;
    public const double MaximumPreviewSeconds = 300; // 5 minutes, bounded output
    private const long MaxCacheBytes = 2L * 1024 * 1024 * 1024;
    internal readonly record struct MonitoringProfile(
        int Width, int Height, int BitrateKbps);

    internal static MonitoringProfile ProfileFor(bool highQualityMonitor) =>
        highQualityMonitor
            ? new(MonitorWidth, MonitorHeight, MonitorBitrateKbps)
            : new(DefaultWidth, DefaultHeight, DefaultBitrateKbps);

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly string CacheDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "GpuAdvancedPreview");

    internal sealed record Prepared(
        RenderSequence Sequence, IReadOnlyList<MediaAsset> Media,
        string CachedPath, bool CacheHit);

    public static async Task<Prepared> PrepareAsync(
        RenderSequence source, IProgress<RenderProgress>? progress,
        CancellationToken cancellation, bool highQualityMonitor = false)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(
                "Native GPU preview preparation requires Windows.");
        if (source.DurationSeconds <= 0 || !double.IsFinite(source.DurationSeconds) ||
            source.DurationSeconds > MaximumPreviewSeconds)
            throw new NotSupportedException(
                "GPU advanced preview preparation is limited to five minutes per " +
                "snapshot to bound disk usage. Standard FFmpeg playback remains available.");
        if (Math.Abs(source.Settings.AspectRatio - 16d / 9d) > .001)
            throw new NotSupportedException(
                "The native prepared preview currently supports 16:9 timelines.");

        var profile = ProfileFor(highQualityMonitor);
        var (width, height, bitrate) =
            (profile.Width, profile.Height, profile.BitrateKbps);
        await Gate.WaitAsync(cancellation);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            Directory.CreateDirectory(CacheDirectory);
            var fingerprint = HashSnapshot(source, width, height, bitrate);
            var output = Path.Combine(CacheDirectory, fingerprint + ".mp4");
            var cached = File.Exists(output) &&
                new FileInfo(output).Length >= 1024;
            if (!cached)
            {
                using var timing = RendererProfiler.Measure(
                    "Phase 5 FFmpeg advanced subgraph preparation");
                progress?.Report(new RenderProgress(0,
                    "Preparing nested/adjustment/HDR/graphics timeline with FFmpeg…"));
                // The existing production renderer converts HDR in the
                // composited working colour space, before SDR delivery.
                // It also respects nested groups and all effect/graphics
                // operations. Export is transactional and cancellation aware.
                var settings = new ExportSettings(output, "libx264",
                    width, height, bitrate,
                    Codec: ExportVideoCodec.H264,
                    Mode: ExportEncoderMode.SoftwareOnly,
                    OutputColour: VideoColourSpace.Rec709,
                    SdrPreview: true);
                await TimelineRenderService.RenderAsync(source, settings,
                    progress, cancellation, background: true);
                if (!File.Exists(output) ||
                    new FileInfo(output).Length < 1024)
                    throw new IOException(
                        "Prepared GPU video was not written by the FFmpeg render backend.");
            }
            cancellation.ThrowIfCancellationRequested();
            PruneCache(output);
            return FromFile(source, output, cached, width, height);
        }
        finally { Gate.Release(); }
    }

    private static Prepared FromFile(RenderSequence original,
        string path, bool hit, int width, int height)
    {
        var clip = new RenderClip(
            "GPU advanced full-fidelity prepared sequence", path, 2,
            0, original.DurationSeconds, 0, new ClipEffects(),
            false, false, "", Array.Empty<ClipKeyframe>(),
            VideoTransitionKind.None, 0, 0,
            AudioTransitionKind.None, 0, 0);
        var sequence = new RenderSequence(
            new[] { clip }, original.DurationSeconds,
            original.Settings,
            Tracks: TimelineTrack.Defaults(),
            ColourSettings: new ColourManagementSettings(
                WorkingSpace: VideoColourSpace.Rec709));
        var media = new[]
        {
            new MediaAsset
            {
                FilePath = path,
                HasVideo = true,
                Width = width,
                Height = height,
                VideoCodec = "h264",
                PixelFormat = "yuv420p",
                DurationSeconds = original.DurationSeconds,
                ColourInfo = new MediaColourInfo(
                    Detected: SourceColourOverride.Rec709)
            }
        };
        return new Prepared(sequence, media, path, hit);
    }

    private static string HashSnapshot(RenderSequence sequence,
        int width, int height, int bitrate)
    {
        var sources = TimelineNestedGraph.LeafInputs(sequence)
            .Where(c => c.SourcePath.Length > 0)
            .Select(c =>
            {
                var file = new FileInfo(c.SourcePath);
                return new
                {
                    File = c.SourcePath,
                    Size = file.Exists ? file.Length : -1,
                    Written = file.Exists ? file.LastWriteTimeUtc.Ticks : 0
                };
            }).ToArray();
        var json = JsonSerializer.Serialize(new
        {
            // Preserve the exact old fingerprint for ordinary 960x540
            // advanced previews. Only the new HDR-monitor quality gets a
            // separate fingerprint, avoiding unnecessary re-encodes.
            CacheFormat = width == DefaultWidth && height == DefaultHeight
                ? "gpu-advanced-phase5-v1"
                : "gpu-advanced-hdr-monitor-v2",
            Resolution = width == DefaultWidth && height == DefaultHeight
                ? "960x540 SDR Rec709 H264 20Mbps"
                : $"{width}x{height} SDR Rec709 H264 {bitrate / 1000}Mbps",
            Source = sequence,
            Files = sources
        }, new JsonSerializerOptions { MaxDepth = 256 });
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    private static void PruneCache(string inUse)
    {
        try
        {
            var paths = new DirectoryInfo(CacheDirectory)
                .EnumerateFiles("*.mp4")
                .OrderBy(f => f.LastWriteTimeUtc)
                .ToArray();
            long total = paths.Sum(f => f.Length);
            foreach (var file in paths)
            {
                if (total <= MaxCacheBytes &&
                    file.LastWriteTimeUtc >= DateTime.UtcNow.AddDays(-7))
                    continue;
                if (string.Equals(file.FullName, inUse,
                    StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    var size = file.Length;
                    file.Delete();
                    total -= size;
                }
                catch (IOException) { /* decoder may still own cached file */ }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
