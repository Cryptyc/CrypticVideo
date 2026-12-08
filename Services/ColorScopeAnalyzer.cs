namespace CrypticVideo.Services;

/// <summary>
/// Lightweight display-referred scopes from the *composited* 8-bit BGRA
/// preview. Subsampling bounds UI work and never opens a second decoder.
/// These are monitoring tools, not calibrated HDR/broadcast measurements.
/// </summary>
internal sealed record ColorScopeSample(
    int[] Red, int[] Green, int[] Blue, int[] Luma,
    int[] Waveform, int[] Vectorscope, int SampleCount,
    int[]? ParadeRed = null, int[]? ParadeGreen = null, int[]? ParadeBlue = null);

internal static class ColorScopeAnalyzer
{
    public const int ScopeBins = 96;
    private const int Cells = ScopeBins * ScopeBins;
    internal const int NativeWordCount = 1024 + 5 * Cells + 1;

    internal static ColorScopeSample? FromNativeBins(int[] bins)
    {
        if (bins.Length != NativeWordCount || bins[^1] <= 0 ||
            bins[^1] > 130000 || bins.Any(x => x < 0 || x > bins[^1]))
            return null;
        var count = bins[^1];
        int[] Section(int start, int length) => bins.AsSpan(start, length).ToArray();
        var sections = new[] { Section(0, 256), Section(256, 256),
            Section(512, 256), Section(768, 256), Section(1024, Cells),
            Section(1024 + Cells, Cells), Section(1024 + 2 * Cells, Cells),
            Section(1024 + 3 * Cells, Cells), Section(1024 + 4 * Cells, Cells) };
        if (sections.Any(x => x.Sum(v => (long)v) != count)) return null;
        return new ColorScopeSample(sections[0], sections[1], sections[2], sections[3],
            sections[4], sections[5], count, sections[6], sections[7], sections[8]);
    }

    public static ColorScopeSample Analyze(byte[] bgra, int width, int height)
    {
        if (width <= 0 || height <= 0 ||
            (long)bgra.Length < (long)width * height * 4)
            throw new ArgumentException("Invalid BGRA preview buffer.");

        var red = new int[256];
        var green = new int[256];
        var blue = new int[256];
        var luma = new int[256];
        var waveform = new int[ScopeBins * ScopeBins];
        var vector = new int[ScopeBins * ScopeBins];
        var paradeR = new int[Cells];
        var paradeG = new int[Cells];
        var paradeB = new int[Cells];
        var count = 0;

        // Roughly 32k samples at 960x540, <= a few ms on typical CPUs.
        var stepX = Math.Max(1, width / 240);
        var stepY = Math.Max(1, height / 135);
        for (var y = 0; y < height; y += stepY)
        for (var x = 0; x < width; x += stepX)
        {
            var index = (y * width + x) * 4;
            var b = bgra[index];
            var g = bgra[index + 1];
            var r = bgra[index + 2];
            var yy = Math.Clamp((int)Math.Round(
                .2126 * r + .7152 * g + .0722 * b), 0, 255);
            red[r]++; green[g]++; blue[b]++; luma[yy]++; count++;

            var wx = Math.Min(ScopeBins - 1,
                (int)((long)x * ScopeBins / width));
            var wy = Math.Clamp(ScopeBins - 1 -
                yy * ScopeBins / 256, 0, ScopeBins - 1);
            waveform[wy * ScopeBins + wx]++;
            paradeR[(ScopeBins - 1 - r * ScopeBins / 256) * ScopeBins + wx]++;
            paradeG[(ScopeBins - 1 - g * ScopeBins / 256) * ScopeBins + wx]++;
            paradeB[(ScopeBins - 1 - b * ScopeBins / 256) * ScopeBins + wx]++;

            // Approximate BT.709 U/V chroma coordinates relative to grey.
            var u = (b - yy) / 1.8556 / 255.0;
            var v = (r - yy) / 1.5748 / 255.0;
            var vx = Math.Clamp((int)((u + .5) * ScopeBins), 0, ScopeBins - 1);
            var vy = Math.Clamp((int)((.5 - v) * ScopeBins), 0, ScopeBins - 1);
            vector[vy * ScopeBins + vx]++;
        }
        return new ColorScopeSample(red, green, blue, luma,
            waveform, vector, count, paradeR, paradeG, paradeB);
    }
}
