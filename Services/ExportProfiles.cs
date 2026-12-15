using System.Diagnostics;
using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>The requested output codec for automatic encoder selection.</summary>
internal enum ExportVideoCodec { H264, Hevc, Av1 }

/// <summary>
/// Auto prefers a tested GPU encoder and retries a software encoder on failure.
/// Hardware/Software restrict candidates; Manual uses the chosen FFmpeg name.
/// </summary>
internal enum ExportEncoderMode { Automatic, HardwareOnly, SoftwareOnly, Manual }

internal sealed record ExportProfile(
    string Id, string Label, string Description,
    int Width, int Height, int VideoBitrateKbps,
    int AudioBitrateKbps, ExportVideoCodec Codec,
    ProfessionalExportFormat Format = ProfessionalExportFormat.Mp4,
    ProfessionalMasterProfile MasterProfile = ProfessionalMasterProfile.HighQuality,
    bool TwoPass = false)
{
    public override string ToString() => Label;
}

internal sealed record ExportResolution(int Width, int Height, string Label)
{
    public override string ToString() => Label;
}

internal static class ExportProfiles
{
    public static readonly IReadOnlyList<ExportResolution> Resolutions = new[]
    {
        new ExportResolution(1280, 720, "HD 720p · 16:9"),
        new ExportResolution(1920, 1080, "Full HD 1080p · 16:9"),
        new ExportResolution(3840, 2160, "4K UHD · 16:9"),
        new ExportResolution(1080, 1920, "Vertical 1080 × 1920 · 9:16"),
        new ExportResolution(1080, 1080, "Square 1080 × 1080 · 1:1")
    };

    /// <summary>Resolution placeholder resolved to the sequence canvas when a job is queued.</summary>
    public static readonly ExportResolution MatchSequence = new(0, 0, "Match sequence");

    /// <summary>Follows the active sequence's resolution and frame rate.</summary>
    public static readonly ExportProfile MatchSequenceProfile = new("sequence", "Match sequence",
        "The active sequence's resolution and frame rate; bitrate scales with its pixel rate.",
        0, 0, 10000, 192, ExportVideoCodec.H264);

    /// <summary>H.264 bitrate for a canvas: about 0.16 bits per pixel, so 1080p30 is 10 Mbps.</summary>
    public static int SuggestedBitrateKbps(SequenceSettings settings)
    {
        var kbps = settings.Width * (double)settings.Height * settings.FrameRate.Value * .16 / 1000;
        return (int)Math.Clamp(Math.Round(kbps / 500) * 500, 2000, 120000);
    }

    public static readonly IReadOnlyList<ExportProfile> BuiltIn = new[]
    {
        new ExportProfile("review", "Quick review · 720p",
            "Smaller H.264 MP4 for review and sharing.", 1280, 720, 3500, 128, ExportVideoCodec.H264),
        new ExportProfile("web", "Web / YouTube · 1080p",
            "Balanced H.264 for web playback.", 1920, 1080, 10000, 192, ExportVideoCodec.H264),
        new ExportProfile("hq", "High quality · 1080p",
            "Higher bitrate H.264 for detailed edits.", 1920, 1080, 18000, 256, ExportVideoCodec.H264),
        new ExportProfile("4k", "4K UHD · H.264",
            "High-quality 4K H.264 export.", 3840, 2160, 45000, 256, ExportVideoCodec.H264),
        new ExportProfile("hevc", "4K UHD · HEVC",
            "More efficient 4K HEVC; requires a compatible encoder.",
            3840, 2160, 30000, 256, ExportVideoCodec.Hevc),
        new ExportProfile("av1", "4K UHD · AV1",
            "Efficient SDR AV1 delivery; requires a compatible GPU or software encoder.",
            3840, 2160, 28000, 256, ExportVideoCodec.Av1),
        new ExportProfile("vertical", "Vertical social · 1080p",
            "9:16 portrait canvas; landscape footage is letterboxed, not cropped.",
            1080, 1920, 12000, 192, ExportVideoCodec.H264),
        new ExportProfile("square", "Square social · 1080p",
            "1:1 square canvas; source aspect ratio is preserved.",
            1080, 1080, 8500, 192, ExportVideoCodec.H264)
    };

    private static readonly string[] H264Gpu =
        { "h264_nvenc", "h264_qsv", "h264_amf" };
    private static readonly string[] HevcGpu =
        { "hevc_nvenc", "hevc_qsv", "hevc_amf" };
    private static readonly string[] Av1Gpu =
        { "av1_nvenc", "av1_qsv", "av1_amf" };
    private static readonly string[] Av1Software =
        { "libsvtav1", "libaom-av1" };

    internal static string CodecName(ExportVideoCodec codec) => codec switch
    {
        ExportVideoCodec.H264 => "h264",
        ExportVideoCodec.Hevc => "hevc",
        ExportVideoCodec.Av1 => "av1",
        _ => throw new ArgumentOutOfRangeException(nameof(codec))
    };

    private static readonly string[] H264Software =
        { "libx264", "libopenh264", "mpeg4" };
    private static readonly string[] HevcSoftware =
        { "libx265" };

    public static bool IsGpu(string name) =>
        H264Gpu.Contains(name, StringComparer.Ordinal) ||
        HevcGpu.Contains(name, StringComparer.Ordinal) ||
        Av1Gpu.Contains(name, StringComparer.Ordinal);

    public static bool NeedsProbe(string name) =>
        IsGpu(name) || name.EndsWith("_mf", StringComparison.Ordinal);

    public static bool IsCompatibilityFallback(string name) => name == "mpeg4";

    public static IReadOnlyList<ExportEncoder> Candidates(
        ExportSettings settings, IReadOnlyList<ExportEncoder> available)
    {
        if (settings.Mode == ExportEncoderMode.Manual)
            return available.Where(e => e.Name == settings.Encoder &&
                (settings.OutputColour == VideoColourSpace.Rec709 ||
                 e.Name == "libx265" ||
                 e.Name.StartsWith("hevc_", StringComparison.Ordinal))).ToArray();

        var hdr = settings.OutputColour != VideoColourSpace.Rec709;
        var gpu = hdr ? HevcGpu : settings.Codec switch
        {
            ExportVideoCodec.Hevc => HevcGpu,
            ExportVideoCodec.Av1 => Av1Gpu,
            _ => H264Gpu
        };
        var software = hdr ? HevcSoftware : settings.Codec switch
        {
            ExportVideoCodec.Hevc => HevcSoftware,
            ExportVideoCodec.Av1 => Av1Software,
            _ => H264Software
        };
        IEnumerable<string> names = settings.Mode switch
        {
            ExportEncoderMode.HardwareOnly => gpu,
            ExportEncoderMode.SoftwareOnly => software,
            _ => gpu.Concat(software)
        };
        var found = available.ToDictionary(e => e.Name, StringComparer.Ordinal);
        return names.Where(found.ContainsKey).Select(name => found[name]).ToArray();
    }

    /// <summary>
    /// Encoder listing only checks compilation, not the graphics driver.
    /// Encode a real synthetic frame at the requested size before starting a
    /// full timeline render. Never perform a probe on the UI thread.
    /// </summary>
    public static async Task<(bool Success, string Reason)> ProbeAsync(
        string encoder, int width, int height, int bitrateKbps,
        CancellationToken cancellationToken, bool tenBit = false)
    {
        var token = cancellationToken;
        ChildProcess? child = null;
        try
        {
            if (NeedsProbe(encoder) && !GpuWorkloadAdmission.Shared.NativeGpuAllowed)
                return (false, GpuWorkloadAdmission.Shared.NativeQuarantineReason ?? "Native GPU quarantined.");
            var info = new ProcessStartInfo
            {
                FileName = FfmpegMediaService.FindTool("ffmpeg"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            foreach (var arg in new[]
            {
                "-hide_banner", "-loglevel", "error", "-nostdin",
                "-f", "lavfi", "-i", $"color=c=black:s={width}x{height}:r=30:d=0.1",
                "-frames:v", "1", "-an",
                "-c:v", encoder, "-b:v", bitrateKbps.ToString(CultureInfo.InvariantCulture) + "k",
                "-pix_fmt", tenBit ? "yuv420p10le" : "yuv420p",
                "-f", "null", "-"
            })
                info.ArgumentList.Add(arg);
            child = await ChildProcess.StartScheduledAsync(info, "FFmpeg encoder probe", token,
                GlobalResourceManager.Priority.Visible, executionLimit: TimeSpan.FromSeconds(15));
            token = child.ExecutionToken;
            var process = child.Process;
            await process.WaitForExitAsync(token);
            var detail = (await child.Errors.WaitAsync(token)).Trim();
            token.ThrowIfCancellationRequested();
            return process.ExitCode == 0
                ? (true, "")
                : (false, string.IsNullOrWhiteSpace(detail)
                    ? $"Encoder process exited {process.ExitCode}." : detail);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && child is not null && !child.JobCancelled)
        {
            return (false, "Hardware encoder probe timed out.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
        finally
        {
            if (child is not null)
            {
                await child.DisposeAsync();
            }
        }
    }
}
