using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>FFmpeg 9-compatible RGB/luma keyer with alpha-only edge refinement.</summary>
internal static class VideoKeyFilterBuilder
{
    private static string N(double v) => v.ToString("0.#####", CultureInfo.InvariantCulture);
    public static string Video(VideoKeySettings? settings)
    {
        if (settings is null || settings.Mode == VideoKeyMode.Off) return "";
        if (!VideoKeySettings.IsValid(settings))
            throw new ArgumentException("Invalid video key settings.");
        var result = ",format=rgba";
        if (settings.Mode == VideoKeyMode.Chroma)
        {
            var hex = settings.ScreenColor[1..];
            var r = Convert.ToInt32(hex[..2], 16);
            var g = Convert.ToInt32(hex.Substring(2, 2), 16);
            var b = Convert.ToInt32(hex.Substring(4, 2), 16);
            // Extract alpha BEFORE despill. Despill changes the source RGB
            // and would otherwise make the sampled backdrop colour fail to
            // match the key, leaving the entire screen opaque.
            result += ",colorkey=color=0x" + hex +
                ":similarity=" + N(settings.Similarity) +
                ":blend=" + N(settings.Blend);
            if (settings.Despill > 0)
            {
                if (g > r && g >= b)
                    result += ",despill=type=green:mix=" + N(settings.Despill);
                else if (b > r && b > g)
                    result += ",despill=type=blue:mix=" + N(settings.Despill);
            }
        }
        else
            result += ",lumakey=threshold=" + N(settings.LumaThreshold) +
                ":tolerance=" + N(settings.LumaTolerance) +
                ":softness=" + N(settings.LumaSoftness);
        // Blur the transparency plane only; the foreground RGB stays sharp.
        if (settings.EdgeFeather > 0)
            result += ",format=yuva444p,boxblur=lr=0:lp=0:cr=0:cp=0:ar=" +
                settings.EdgeFeather + ":ap=1,format=rgba";
        return result;
    }
}
