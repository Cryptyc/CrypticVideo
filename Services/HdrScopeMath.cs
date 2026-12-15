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
    // Straight-alpha intermediates must independently preserve coverage.
    // RGB/YUV under wholly transparent pixels has no compositing effect.
    internal static bool PassesTenBitAlphaParity(ReadOnlySpan<byte> expected,ReadOnlySpan<byte> actual,int width,int height)
    {
        if(width<=0 || height<=0 || (long)width*height*8!=expected.Length || actual.Length!=expected.Length)return false;
        int plane=checked(width*height*2);
        var a=expected[(plane*3)..]; var b=actual[(plane*3)..];
        for(int i=0;i<plane;i+=2)
        {
            int x=a[i]|a[i+1]<<8,y=b[i]|b[i+1]<<8;
            if(x>1023 || y>1023 || Math.Abs(x-y)>4)return false;
        }
        for(int p=0;p<3;p++)
        {
            long total=0,over16=0,severe=0,count=0;
            for(int i=0;i<plane;i+=2)
            {
                int alpha=a[i]|a[i+1]<<8, other=b[i]|b[i+1]<<8;
                if(alpha==0 && other==0)continue;
                int j=p*plane+i;
                int x=expected[j]|expected[j+1]<<8,y=actual[j]|actual[j+1]<<8;
                if(x>1023 || y>1023)return false;
                int delta=Math.Abs(x-y);
                total+=delta; count++;
                if(delta>16)over16++;
                if(delta>32)severe++;
            }
            if(total>4*count || over16*20>count || severe*100>count)return false;
        }
        return true;
    }

    // BT.2100 reference HLG inverse OETF and zero-black OOTF.
    // Neutral patches are a useful independent fixture for the display shader.
    internal static double HlgNeutralToNits(double signal, double nominalPeak)
    {
        if (!double.IsFinite(signal) || !double.IsFinite(nominalPeak) ||
            nominalPeak is < 400 or > 10000)
            throw new ArgumentOutOfRangeException();
        signal=Math.Clamp(signal,0,1);
        const double a=.17883277,b=.28466892,c=.55991073;
        var scene=signal<=.5 ? signal*signal/3 : (Math.Exp((signal-c)/a)+b)/12;
        var gamma=1.2+.42*Math.Log10(nominalPeak/1000);
        return Math.Clamp(nominalPeak*Math.Pow(scene,gamma),0,10000);
    }

    // Independent neutral-patch contract for zscale's display-referred
    // conversion, not the adjustable HLG monitor OOTF.
    internal static double SdrNeutralToHdr(double signal,int sdrWhite,bool hlg)
    {
        if(!double.IsFinite(signal) || sdrWhite is <80 or >300)
            throw new ArgumentOutOfRangeException();
        return ReferenceSignalFromNits(sdrWhite*Math.Pow(Math.Clamp(signal,0,1),2.4),hlg);
    }

    internal static double ReferenceSignalFromNits(double nits,bool hlg)
    {
        if(!hlg)return NitsToPq(nits);
        double scene=Math.Pow(Math.Max(0,nits)/1000,1/1.2);
        return scene<=1d/12?Math.Sqrt(3*scene):.17883277*Math.Log(12*scene-.28466892)+.55991073;
    }

    internal static double PqToNits(double pq)
    {
        if (!double.IsFinite(pq)) throw new ArgumentOutOfRangeException(nameof(pq));
        var p = Math.Pow(Math.Clamp(pq, 0, 1), 1 / M2);
        return 10000 * Math.Pow(Math.Max(0, p - C1) / (C2 - C3 * p), 1 / M1);
    }
}
