namespace CrypticVideo.Models;

/// <summary>Transfer and primaries for output/working composition. HDR
/// profiles always carry Rec.2020 primaries and a 10-bit YUV output.</summary>
public enum VideoColourSpace { Rec709 = 0, Rec2020Pq = 1, Rec2020Hlg = 2 }

/// <summary>Auto uses ffprobe colour tags, falling back to Rec.709 when
/// tags are unavailable. Manual overrides do not change source files.</summary>
public enum SourceColourOverride { Auto, Rec709, Rec2020Pq, Rec2020Hlg }

public enum SdrToneMap { Hable, Reinhard, Mobius }

/// <summary>Captured source colour metadata. Supports tagged HDR10/HLG,
/// colour-range and bit-depth inspection even when the file is offline.</summary>
public sealed record MediaColourInfo(
    SourceColourOverride Detected = SourceColourOverride.Auto,
    SourceColourOverride Override = SourceColourOverride.Auto,
    int BitDepth = 8,
    bool FullRange = false,
    bool Rgb = false,
    int MaxCll = 0,
    int MaxFall = 0)
{
    public SourceColourOverride Effective =>
        Override != SourceColourOverride.Auto ? Override :
        Detected != SourceColourOverride.Auto ? Detected : SourceColourOverride.Rec709;

    public VideoColourSpace Profile => Effective switch
    {
        SourceColourOverride.Rec2020Pq => VideoColourSpace.Rec2020Pq,
        SourceColourOverride.Rec2020Hlg => VideoColourSpace.Rec2020Hlg,
        _ => VideoColourSpace.Rec709
    };

    public static bool IsValid(MediaColourInfo? info) =>
        info is not null && Enum.IsDefined(info.Detected) &&
        Enum.IsDefined(info.Override) &&
        info.BitDepth is >= 0 and <= 32 &&
        info.MaxCll is >= 0 and <= 10000 &&
        info.MaxFall is >= 0 and <= 10000;
}

/// <summary>Project-wide working colour profile. The on-screen monitor
/// normally uses SDR/BGRA tone mapping; the separate experimental HDR confidence monitor uses a native swapchain.
/// </summary>
public sealed record ColourManagementSettings(
    VideoColourSpace WorkingSpace = VideoColourSpace.Rec709,
    SdrToneMap PreviewToneMap = SdrToneMap.Hable,
    int HdrPeakNits = 1000,
    int SdrWhiteNits = 203,
    int ExportMaxCll = 1000,
    int ExportMaxFall = 400)
{
    public static bool IsValid(ColourManagementSettings? value) =>
        value is not null && Enum.IsDefined(value.WorkingSpace) &&
        Enum.IsDefined(value.PreviewToneMap) &&
        value.HdrPeakNits is >= 400 and <= 10000 &&
        value.SdrWhiteNits is >= 80 and <= 300 &&
        value.ExportMaxCll is >= 0 and <= 10000 &&
        value.ExportMaxFall is >= 0 and <= 10000 &&
        value.ExportMaxFall <= value.ExportMaxCll;
}
