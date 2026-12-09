namespace CrypticVideo.Services;

/// <summary>ST 2084 absolute luminance, normalized to 10,000 cd/m².</summary>
internal static class HdrScopeMath
{
    private const double M1 = 2610d / 16384, M2 = 2523d / 32;
    private const double C1 = 3424d / 4096, C2 = 2413d / 128, C3 = 2392d / 128;
    internal static double NitsToPq(double nits)
    {
        if (!double.IsFinite(nits)) throw new ArgumentOutOfRangeException(nameof(nits));
        var p = Math.Pow(Math.Clamp(nits / 10000, 0, 1), M1);
        return nits <= 0 ? 0 : Math.Pow((C1 + C2 * p) / (1 + C3 * p), M2);
    }
    // Compare actual 10-bit YUV code samples, not tone-mapped 8-bit BGRA.
    // Conservative initial thresholds (4 code-value mean, 16 p95, 1% >32).
    internal static bool PassesTenBitParity(ReadOnlySpan<byte> reference,ReadOnlySpan<byte> actual)
    {
        if (reference.Length==0 || reference.Length!=actual.Length || (reference.Length&1)!=0) return false;
        long total=0,severe=0,over16=0;
        var count=reference.Length/2;
        for (var i=0;i<reference.Length;i+=2)
        {
            int a=reference[i]|reference[i+1]<<8,b=actual[i]|actual[i+1]<<8;
            if (a>1023 || b>1023) return false;
            var delta=Math.Abs(a-b);
            total+=delta;
            if (delta>16) over16++;
            if (delta>32) severe++;
        }
        return total<=4L*count && over16*20<=count && severe*100<=count;
    }
    internal static bool PassesTenBitYuv420Parity(ReadOnlySpan<byte> reference,ReadOnlySpan<byte> actual,int width,int height)
    {
        if(width<=0 || height<=0 || (width&1)!=0 || (height&1)!=0) return false;
        long pixels=(long)width*height;
        if(pixels*3!=reference.Length || reference.Length!=actual.Length) return false;
        int y=checked((int)(pixels*2)), uv=checked((int)(pixels/2));
        return PassesTenBitParity(reference[..y],actual[..y]) &&
            PassesTenBitParity(reference.Slice(y,uv),actual.Slice(y,uv)) &&
            PassesTenBitParity(reference[(y+uv)..],actual[(y+uv)..]);
    }
    internal static double PqToNits(double pq)
    {
        if (!double.IsFinite(pq)) throw new ArgumentOutOfRangeException(nameof(pq));
        var p = Math.Pow(Math.Clamp(pq, 0, 1), 1 / M2);
        return 10000 * Math.Pow(Math.Max(0, p - C1) / (C2 - C3 * p), 1 / M1);
    }
}
