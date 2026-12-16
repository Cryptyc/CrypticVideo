namespace CrypticVideo.Services;

/// <summary>Four-times band-limited peak estimate on the 48 kHz monitor PCM.
/// A 24-tap Blackman-windowed sinc interpolates three fractional phases.
/// Fixed storage and coefficients; no allocations on the audio callback.
/// This is an estimate, not a certified BS.1770 measurement or limiter.</summary>
internal sealed class AudioTruePeakMeter
{
    private const int Taps = 24;
    private static readonly double[][] Coefficients = Build();
    private readonly double[] _left = new double[Taps * 2], _right = new double[Taps * 2];
    private int _head;
    internal double Peak { get; private set; }

    private static double[][] Build()
    {
        var result = new double[3][];
        for (var phase = 1; phase <= 3; phase++)
        {
            var row = new double[Taps];
            double sum = 0;
            for (var i = 0; i < Taps; i++)
            {
                var x = i - (Taps / 2 - 1 + phase / 4d);
                var sinc = Math.Abs(x) < 1e-12 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x);
                var w = .42 - .5 * Math.Cos(2 * Math.PI * i / (Taps - 1)) +
                    .08 * Math.Cos(4 * Math.PI * i / (Taps - 1));
                sum += row[i] = sinc * w;
            }
            for (var i = 0; i < Taps; i++) row[i] /= sum;
            result[phase - 1] = row;
        }
        return result;
    }

    internal void Add(double left, double right)
    {
        if (!double.IsFinite(left)) left = 0;
        if (!double.IsFinite(right)) right = 0;
        _left[_head] = _left[_head + Taps] = left;
        _right[_head] = _right[_head + Taps] = right;
        if (++_head == Taps) _head = 0;
        Peak = Math.Max(Peak, Math.Max(Math.Abs(left), Math.Abs(right)));
        foreach (var coefficients in Coefficients)
        {
            double l = 0, r = 0;
            for (var i = 0; i < Taps; i++)
            {
                l += _left[_head + i] * coefficients[i];
                r += _right[_head + i] * coefficients[i];
            }
            Peak = Math.Max(Peak, Math.Max(Math.Abs(l), Math.Abs(r)));
        }
    }
}
