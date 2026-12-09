using System.Text;

namespace CrypticVideo.Services;

/// <summary>Local RGB fidelity gates and portable diff maps, shared by
/// software, encoded and actual native readback comparisons.</summary>
internal static class RenderingFidelityRegions
{
    private const int W = RenderingFidelityService.Width, H = RenderingFidelityService.Height;
    private const int Columns = 8, Rows = 6;
    internal sealed record Tile(int Column, int Row, double Mean, double SeverePercent, int Maximum, bool Passed);
    internal sealed record Result(bool Passed, IReadOnlyList<Tile> Tiles);

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static Result Compare(byte[] gold, byte[] actual, RenderingFidelityService.Limits limits)
    {
        Require(gold.Length == W * H * 4 && actual.Length == gold.Length, "Invalid region raster");
        var tiles = new List<Tile>();
        for (int row = 0; row < Rows; row++)
        for (int column = 0; column < Columns; column++)
        {
            int left = column * W / Columns, right = (column + 1) * W / Columns;
            int top = row * H / Rows, bottom = (row + 1) * H / Rows;
            int count = (right - left) * (bottom - top);
            long sum = 0; int severe = 0, maximum = 0;
            for (int y = top; y < bottom; y++)
            for (int x = left; x < right; x++)
            {
                int offset = (y * W + x) * 4, pixel = 0;
                for (int c = 0; c < 3; c++)
                {
                    int delta = Math.Abs(gold[offset+c] - actual[offset+c]);
                    sum += delta; pixel = Math.Max(pixel, delta);
                }
                maximum = Math.Max(maximum, pixel);
                if (pixel > 30) severe++;
            }
            double mean = sum / (3.0 * count), percent = 100.0 * severe / count;
            // Provisional local limits: prevent a single ruined region from
            // disappearing into a globally acceptable average.
            tiles.Add(new Tile(column, row, mean, percent, maximum,
                mean <= 2 * limits.MaxMeanAbsoluteError &&
                percent <= Math.Min(100, 3 * limits.MaxSeverePixelPercent + 2)));
        }
        return new Result(tiles.All(t => t.Passed), tiles);
    }

    internal static void WriteDiff(string path, byte[] gold, byte[] actual)
    {
        Require(gold.Length == W * H * 4 && actual.Length == gold.Length, "Invalid diff raster");
        // Portable binary PPM, 4x RGB error amplification, no image library.
        using var stream = File.Create(path);
        stream.Write(Encoding.ASCII.GetBytes($"P6\n{W} {H}\n255\n"));
        var row = new byte[W * 3];
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
                for (int c = 0; c < 3; c++)
                {
                    int offset = (y * W + x) * 4 + 2 - c;
                    row[x * 3 + c] = (byte)Math.Min(255, Math.Abs(gold[offset] - actual[offset]) * 4);
                }
            stream.Write(row);
        }
    }

}
