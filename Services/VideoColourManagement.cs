using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>FFmpeg zscale colour-space conversion shared by preview,
/// background preview cache, nested sequences and MP4 export.
/// HDR is composited on 10-bit Rec.2020 PQ/HLG YUV; an SDR BGRA display
/// receives an explicit tone-mapped Rec.709 conversion at the very end.
/// The SDR pipeline stays byte-compatible with existing projects.</summary>
internal static class VideoColourManagement
{
    public static bool Hdr(VideoColourSpace profile) =>
        profile != VideoColourSpace.Rec709;

    private static string Transfer(VideoColourSpace profile) => profile switch
    {
        VideoColourSpace.Rec2020Pq => "smpte2084",
        VideoColourSpace.Rec2020Hlg => "arib-std-b67",
        _ => "bt709"
    };

    private static string Primaries(VideoColourSpace profile) =>
        Hdr(profile) ? "bt2020" : "bt709";

    private static string Matrix(VideoColourSpace profile) =>
        Hdr(profile) ? "bt2020nc" : "bt709";

    private static string InputTags(VideoColourSpace profile, bool fullRange,
        bool rgb = false) => "pin=" + Primaries(profile) +
        ":tin=" + Transfer(profile) +
        ":min=" + (rgb ? "gbr" : Matrix(profile)) +
        ":rin=" + (fullRange ? "full" : "limited");

    private static string OutputTags(VideoColourSpace profile) =>
        "p=" + Primaries(profile) + ":t=" + Transfer(profile) +
        ":m=" + Matrix(profile) + ":r=limited";

    private static string Tonemap(SdrToneMap toneMap) => toneMap switch
    {
        SdrToneMap.Reinhard => "reinhard",
        SdrToneMap.Mobius => "mobius",
        _ => "hable"
    };

    public static string Input(RenderClip clip,
        ColourManagementSettings settings)
    {
        // The nested child graph has already been composited into this
        // project's working profile: never interpret its output as a
        // separately tagged source or apply tone mapping twice.
        if (clip.NestedSequence is { TransparentComposition: false }) return "";
        var profile = clip.ColourInfo?.Profile ?? VideoColourSpace.Rec709;
        var working = settings.WorkingSpace;
        if (profile == VideoColourSpace.Rec709 && working == VideoColourSpace.Rec709)
            return ""; // preserve existing SDR render/effect graph

        var still = clip.IsStillImage;
        var colour = clip.ColourInfo ?? new MediaColourInfo();
        // Still PNG/JPEG images may be full-range RGB with transparency,
        // so convert them through planar RGBA (not a YUV limited-range
        // tag). zscale carries the alpha plane through to the compositor.
        var convertRgb = still || colour.Rgb;
        var input = InputTags(profile, convertRgb || colour.FullRange,
            convertRgb);
        // This is spliced immediately AFTER TimeRemapFilterBuilder.Video(),
        // which already ends in a comma, and immediately BEFORE scale=...
        // Each conversion must therefore have NO leading comma and one
        // trailing comma. Both directions were tested with FFmpeg.
        var preamble = convertRgb ? "format=gbrap16le," : "";
        if (Hdr(working))
        {
            return preamble + "zscale=" + input + ":" +
                OutputTags(working) +
                ":npl=" + (Hdr(profile) ? settings.HdrPeakNits :
                    settings.SdrWhiteNits) +
                ":dither=error_diffusion," +
                "format=yuva444p10le,";
        }
        // HDR-source -> SDR-working-space conversion, explicitly in
        // linear light before tonemapping. Avoid clipping PQ into 8-bit
        // Rec.709 by a regular swscale conversion.
        return preamble + "zscale=" + input +
            ":p=bt2020:t=linear:npl=" + settings.HdrPeakNits +
            ",format=gbrpf32le,tonemap=tonemap=" +
            Tonemap(settings.PreviewToneMap) + ":peak=" +
            settings.HdrPeakNits +
            ",zscale=" + OutputTags(VideoColourSpace.Rec709) +
            ":dither=error_diffusion,format=rgba,";
    }

    public static string Final(VideoColourSpace working,
        VideoColourSpace output, ColourManagementSettings settings)
    {
        if (working == output)
            return Hdr(output) ? "format=yuv420p10le[vout];" :
                "format=yuv420p[vout];";
        if (Hdr(working) && !Hdr(output))
        {
            // Tone map the *composited* HDR scene, including effects,
            // transitions, titles and nested layers, not each clip
            // independently. This is the exact monitor/export conversion.
            return "zscale=" + InputTags(working, false) +
                ":p=bt2020:t=linear:npl=" + settings.HdrPeakNits +
                ",format=gbrpf32le,tonemap=tonemap=" +
                Tonemap(settings.PreviewToneMap) +
                ":peak=" + settings.HdrPeakNits +
                ",zscale=" + OutputTags(VideoColourSpace.Rec709) +
                ":dither=error_diffusion,format=yuv420p[vout];";
        }
        // HDR PQ ↔ HLG must preserve its existing 10-bit pixels.
        // Only SDR→HDR needs an 8-bit Rec.709 input boundary; SDR
        // upconversion cannot restore clipped highlight detail.
        return (Hdr(working) ? "format=yuv420p10le," : "format=yuv420p,") +
            "zscale=" + InputTags(working, false) + ":" +
            OutputTags(output) + ":npl=" + settings.SdrWhiteNits +
            ":dither=error_diffusion," +
            "format=yuv420p10le[vout];";
    }

    public static string CompositorBase(VideoColourSpace working) =>
        Hdr(working) ? "format=yuv420p10le,setparams=range=limited:color_primaries=bt2020:" +
            "color_trc=" + Transfer(working) + ":colorspace=bt2020nc[base0];" :
        "format=rgba[base0];";

    public static string ClipFormat(VideoColourSpace working) =>
        Hdr(working) ? "yuva444p10le" : "rgba";

    public static string OverlayOptions(VideoColourSpace working, bool cuda) =>
        cuda ? "eval=frame:repeatlast=0:eof_action=pass" :
        "eval=frame:format=" +
        (Hdr(working) ? "yuv420p10" : "auto") +
        ":repeatlast=0:eof_action=pass";

    public static string TransferTag(VideoColourSpace profile) => Transfer(profile);
    public static string PrimariesTag(VideoColourSpace profile) => Primaries(profile);
    public static string MatrixTag(VideoColourSpace profile) => Matrix(profile);
}
