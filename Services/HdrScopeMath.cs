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
    internal static double PqToNits(double pq)
    {
        if (!double.IsFinite(pq)) throw new ArgumentOutOfRangeException(nameof(pq));
        var p = Math.Pow(Math.Clamp(pq, 0, 1), 1 / M2);
        return 10000 * Math.Pow(Math.Max(0, p - C1) / (C2 - C3 * p), 1 / M1);
    }
}
