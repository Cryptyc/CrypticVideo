using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Small preview compositor. Match the production FFmpeg blend
/// channel arithmetic in 8-bit straight RGB, then perform source-over in
/// premultiplied storage. The browser's scaled geometry still differs from
/// full delivery resolution, but no mode is silently substituted.</summary>
internal static class MotionPreviewBlend
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ClipBlendMode, byte[]> Tables = new();

    internal static byte Channel(ClipBlendMode mode, int backdrop, int source)
    {
        int a = backdrop, b = source;
        int value;
        switch (mode)
        {
            case ClipBlendMode.Multiply: value = a * b / 255; break;
            case ClipBlendMode.Screen: value = 255 - (255 - a) * (255 - b) / 255; break;
            case ClipBlendMode.Overlay:
            case ClipBlendMode.HardLight:
                var dark = mode == ClipBlendMode.Overlay ? a < 128 : b < 128;
                value = dark ? 2 * (a * b / 255) : 255 - 2 * ((255 - a) * (255 - b) / 255);
                break;
            case ClipBlendMode.SoftLight:
                var curvature = a * (255 - a) / 255;
                value = a * a / 255 + 2 * (b * curvature / 255);
                break;
            case ClipBlendMode.Add: value = a + b; break;
            case ClipBlendMode.Subtract: value = a - b; break;
            case ClipBlendMode.Difference: value = Math.Abs(a - b); break;
            case ClipBlendMode.Lighten: value = Math.Max(a, b); break;
            case ClipBlendMode.Darken: value = Math.Min(a, b); break;
            case ClipBlendMode.ColorDodge: value = b == 255 ? 255 : a * 256 / (255 - b); break;
            case ClipBlendMode.ColorBurn: value = b == 0 ? 0 : 255 - (255 - a) * 256 / b; break;
            default: value = b; break;
        }
        return (byte)Math.Clamp(value, 0, 255);
    }

    internal static void Composite(Span<byte> backdrop, ReadOnlySpan<byte> source, ClipBlendMode mode)
    {
        if (source.Length != backdrop.Length || source.Length % 4 != 0)
            throw new ArgumentException("Invalid preview blend rasters.");
        var table = mode == ClipBlendMode.Normal ? null : Tables.GetOrAdd(mode, m =>
        {
            var result = new byte[256 * 256];
            for (var a = 0; a < 256; a++)
                for (var b = 0; b < 256; b++)
                    result[a * 256 + b] = Channel(m, a, b);
            return result;
        });
        for (var i = 0; i < source.Length; i += 4)
        {
            int sa = source[i + 3], ba = backdrop[i + 3];
            if (sa == 0) continue;
            if (ba == 0)
            {
                source.Slice(i, 4).CopyTo(backdrop.Slice(i, 4));
                continue;
            }
            var alpha = sa + (ba * (255 - sa) + 127) / 255;
            for (var j = 0; j < 3; j++)
            {
                int bp = backdrop[i + j], sp = source[i + j];
                int result;
                if (table is null) result = sp + (bp * (255 - sa) + 127) / 255;
                else
                {
                    var b = Math.Min(255, (bp * 255 + ba / 2) / ba);
                    var s = Math.Min(255, (sp * 255 + sa / 2) / sa);
                    var mixed = table[b * 256 + s];
                    var numerator = bp * (255 - sa) * 255 + sp * (255 - ba) * 255 + mixed * sa * ba;
                    result = (numerator + 32512) / 65025;
                }
                backdrop[i + j] = (byte)Math.Clamp(result, 0, alpha);
            }
            backdrop[i + 3] = (byte)alpha;
        }
    }
}
