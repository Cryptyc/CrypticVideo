using System.Text.RegularExpressions;
namespace CrypticVideo.Models;
public enum VideoKeyMode { Off, Chroma, Luma }
/// <summary>Non-destructive source-video transparency; shared by preview and export.</summary>
public sealed record VideoKeySettings(
    VideoKeyMode Mode = VideoKeyMode.Off,
    string ScreenColor = "#00FF00",
    double Similarity = .18,
    double Blend = .06,
    double Despill = .4,
    double LumaThreshold = .5,
    double LumaTolerance = .1,
    double LumaSoftness = .06,
    int EdgeFeather = 0)
{
    public static bool IsValid(VideoKeySettings? s) =>
        s is not null && Enum.IsDefined(s.Mode) &&
        s.ScreenColor is not null &&
        Regex.IsMatch(s.ScreenColor, "^#[0-9a-fA-F]{6}$") &&
        In(s.Similarity, .01, 1) && In(s.Blend, 0, 1) &&
        In(s.Despill, 0, 1) && In(s.LumaThreshold, 0, 1) &&
        In(s.LumaTolerance, 0, 1) && In(s.LumaSoftness, 0, 1) &&
        s.EdgeFeather is >= 0 and <= 12;
    private static bool In(double v, double lo, double hi) =>
        double.IsFinite(v) && v >= lo && v <= hi;
}
