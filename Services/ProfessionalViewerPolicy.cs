using System.Numerics;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Monitoring-only controls. The GPU compositor still outputs BGRA8/Rec.709.
/// Zebra and false-colour therefore describe the ACTUAL tone-mapped monitor
/// signal, not HDR scene nits or unclipped PQ/HLG code values.
/// </summary>
internal enum ViewerSignalMode { Clean = 0, Zebra = 1, FalseColour = 2 }
internal enum ViewerGuideMode { Off = 0, ActionTitleSafe = 1, Thirds = 2, Centre = 3, Cinema239 = 4 }

internal static class ProfessionalViewerPolicy
{
    internal static bool IsHdr(ColourManagementSettings colour,
        IEnumerable<MediaColourInfo>? sourceProfiles = null) =>
        VideoColourManagement.Hdr(colour.WorkingSpace) ||
        sourceProfiles?.Any(s => VideoColourManagement.Hdr(s.Profile)) == true;

    internal static string MonitoringLabel(ColourManagementSettings colour,
        bool gpuPrepared, bool gpuNative, bool hasHdrSource = false)
    {
        var source = colour.WorkingSpace switch
        {
            VideoColourSpace.Rec2020Pq => "Rec.2020 PQ",
            VideoColourSpace.Rec2020Hlg => "Rec.2020 HLG",
            _ => hasHdrSource ? "Rec.709 from tagged HDR" : "Rec.709"
        };
        if (!VideoColourManagement.Hdr(colour.WorkingSpace) &&
            !hasHdrSource)
            return "SDR Rec.709 monitor · display-referred";
        var path = gpuPrepared && gpuNative
            ? "FFmpeg HDR → SDR tone map · D3D11 GPU presentation"
            : "FFmpeg HDR → SDR tone map";
        return source + " · " + path +
            " · BGRA8 display (NOT native HDR or calibrated nits)";
    }

    internal static string ToneMapLabel(SdrToneMap toneMap) => toneMap switch
    {
        SdrToneMap.Reinhard => "Reinhard",
        SdrToneMap.Mobius => "Mobius",
        _ => "Hable"
    };

    internal static float ClampZebraThreshold(double threshold) =>
        (float)(double.IsFinite(threshold) ?
            Math.Clamp(threshold, .60, .99) : .90);

    internal static int FalseColourBand(double luma)
    {
        if (!double.IsFinite(luma)) return 0;
        var v = Math.Clamp(luma, 0, 1);
        return v < .08 ? 0 : v < .20 ? 1 : v < .40 ? 2 :
            v < .60 ? 3 : v < .80 ? 4 : v < .92 ? 5 : 6;
    }

    internal static bool Zebra(double red, double green, double blue,
        double threshold) =>
        .2126 * red + .7152 * green + .0722 * blue >=
        ClampZebraThreshold(threshold);

    /// <summary>Viewer monitor signal is a per-render constant on the LAST
    /// active GPU stage only. Earlier stages must remain unmodified, and
    /// the typed export graph must never contain this display transform.</summary>
    internal static void ApplyGpuMonitor(GpuLayerConstants[] constants,
        double[] times, ViewerSignalMode mode, double zebraThreshold)
    {
        if (mode == ViewerSignalMode.Clean || constants.Length == 0 ||
            constants.Length != times.Length) return;
        for (var i = constants.Length - 1; i >= 0; i--)
        {
            if (!double.IsFinite(times[i]) || times[i] < 0) continue;
            constants[i].Additional = new Vector4(
                (int)mode, ClampZebraThreshold(zebraThreshold), 0, 0);
            return;
        }
    }
}
