using System.Buffers.Binary;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Bounded, immutable 16-bit source raster. Qualify each original
/// pixel first, then area-average the diagnostic; never qualify averaged RGB.</summary>
internal sealed class SecondaryQualifierRaster
{
    internal const int MaxPixels = 16_777_216;
    public int Width { get; }
    public int Height { get; }
    private readonly byte[] _rgba;
    internal SecondaryQualifierRaster(int width, int height, byte[] rgba)
    {
        if (width <= 0 || height <= 0 || (long)width * height > MaxPixels ||
            rgba.Length != (long)width * height * 8)
            throw new InvalidDataException("Qualifier raster exceeds the bounded 16-bit image size.");
        Width = width; Height = height; _rgba = rgba;
    }
    internal static bool FitsBudget(MediaAsset asset, SequenceSettings canvas, CanvasFit fit)
    {
        if (canvas.Width <= 0 || canvas.Height <= 0 ||
            (long)canvas.Width * canvas.Height > MaxPixels) return false;
        if (fit != CanvasFit.Fill) return true;
        if (asset.Width <= 0 || asset.Height <= 0) return false;
        var rotate = Math.Abs(asset.RotationDegrees) % 180 == 90;
        double w = rotate ? asset.Height : asset.Width;
        double h = rotate ? asset.Width : asset.Height;
        var scale = Math.Max(canvas.Width / w, canvas.Height / h);
        // Round upward with margin for FFmpeg's divisible-by-two scaling.
        return (Math.Ceiling(w * scale) + 2) * (Math.Ceiling(h * scale) + 2) <= MaxPixels;
    }
    public static async Task<SecondaryQualifierRaster> ReadPamAsync(Stream stream, CancellationToken token)
    {
        // FFmpeg PAM uses a small ASCII header and big-endian samples.
        var header = new List<byte>(128);
        var one = new byte[1];
        while (header.Count < 1024)
        {
            await stream.ReadExactlyAsync(one, token);
            header.Add(one[0]);
            if (header.Count >= 7 && header.TakeLast(7).SequenceEqual("ENDHDR\n"u8.ToArray())) break;
        }
        var text = System.Text.Encoding.ASCII.GetString(header.ToArray());
        if (!text.StartsWith("P7\n", StringComparison.Ordinal) || !text.EndsWith("ENDHDR\n", StringComparison.Ordinal))
            throw new InvalidDataException("Invalid qualifier PAM header.");
        int Field(string name)
        {
            var line = text.Split('\n').FirstOrDefault(x => x.StartsWith(name + " ", StringComparison.Ordinal));
            return line is not null && int.TryParse(line[(name.Length + 1)..],
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n) ? n : -1;
        }
        var w = Field("WIDTH"); var h = Field("HEIGHT");
        if (w <= 0 || h <= 0 || (long)w * h > MaxPixels || Field("DEPTH") != 4 ||
            Field("MAXVAL") != 65535 || !text.Contains("TUPLTYPE RGB_ALPHA\n", StringComparison.Ordinal))
            throw new InvalidDataException("Unsupported or oversized qualifier PAM raster.");
        var pixels = new byte[checked(w * h * 8)];
        await stream.ReadExactlyAsync(pixels, token);
        return new SecondaryQualifierRaster(w, h, pixels);
    }
    private double Component(int offset) => BinaryPrimitives.ReadUInt16BigEndian(_rgba.AsSpan(offset, 2)) / 65535.0;
    public (double Hue, double Saturation, double Lightness, double Alpha) Sample(double x, double y)
    {
        var px = Math.Clamp((int)(x * Width), 0, Width-1);
        var py = Math.Clamp((int)(y * Height), 0, Height-1);
        var i = (py * Width + px) * 8;
        var hsl = SecondaryQualifierMath.Hsl(Component(i), Component(i+2), Component(i+4));
        return (hsl.Hue, hsl.Saturation, hsl.Lightness, Component(i+6));
    }
    public byte[] Preview(int width, int height, SecondaryColourCorrection? qualifier, bool isolate, CancellationToken token)
    {
        var result = new byte[checked(width * height * 4)];
        // Partition the full image into non-overlapping source pixel bins.
        // For small inputs use nearest pixel on the upsampled axes.
        Parallel.For(0, height, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 2 }, y =>
        {
            var y0 = y * Height / height;
            var y1 = Math.Max(y0+1, (y+1) * Height / height);
            for (int x=0; x<width; x++)
            {
                var x0=x*Width/width; var x1=Math.Max(x0+1,(x+1)*Width/width);
                double b=0,g=0,r=0;
                for (int sy=y0; sy<y1; sy++)
                for (int sx=x0; sx<x1; sx++)
                {
                    var i=(sy*Width+sx)*8;
                    var rr=Component(i); var gg=Component(i+2); var bb=Component(i+4);
                    double weight=Component(i+6);
                    if (qualifier is not null)
                    {
                        var hsl=SecondaryQualifierMath.Hsl(rr,gg,bb);
                        weight*=SecondaryQualifierMath.Weight(qualifier,hsl.Hue,hsl.Saturation,hsl.Lightness);
                    }
                    if (qualifier is not null && !isolate) rr=gg=bb=1;
                    r+=rr*weight; g+=gg*weight; b+=bb*weight;
                }
                double scale=255.0/((x1-x0)*(y1-y0));
                var o=(y*width+x)*4;
                result[o]=(byte)Math.Clamp(Math.Round(b*scale),0,255);
                result[o+1]=(byte)Math.Clamp(Math.Round(g*scale),0,255);
                result[o+2]=(byte)Math.Clamp(Math.Round(r*scale),0,255);
                result[o+3]=255;
            }
        });
        return result;
    }
}
