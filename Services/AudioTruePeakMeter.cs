namespace CrypticVideo.Services;

/// <summary>ITU-R BS.1770-5 Annex 2 example 48-tap interpolator, arranged
/// as four 12-tap polyphase FIR filters. Floating point needs no headroom
/// attenuation. Live monitoring has a short FIR delay; not a certification.</summary>
internal sealed class AudioTruePeakMeter
{
    private const int Taps = 12;
    private static readonly double[] Phase0 = {
        .001708984375, .010986328125, -.0196533203125, .033203125,
        -.0594482421875, .1373291015625, .97216796875, -.102294921875,
        .047607421875, -.026611328125, .014892578125, -.00830078125 };
    private static readonly double[] Phase1 = {
        -.0291748046875, .029296875, -.0517578125, .089111328125,
        -.16650390625, .465087890625, .77978515625, -.2003173828125,
        .1015625, -.0582275390625, .0330810546875, -.0189208984375 };
    private static readonly double[][] Coefficients = {
        Phase0, Phase1, Phase1.Reverse().ToArray(), Phase0.Reverse().ToArray() };
    private readonly double[] _history;
    private readonly int _channels;
    private int _head;
    internal double Peak { get; private set; }

    internal AudioTruePeakMeter(int channels = 2)
    {
        if (channels is not (2 or 6)) throw new ArgumentOutOfRangeException(nameof(channels));
        _channels = channels;
        _history = new double[channels * Taps * 2];
    }

    internal void Add(double left, double right)
    {
        Span<double> frame = stackalloc double[2] { left, right };
        Add(frame);
    }

    internal void Add(ReadOnlySpan<double> frame)
    {
        if (frame.Length != _channels) throw new ArgumentException("Wrong PCM channel count.");
        var next = (_head + 1) % Taps;
        for (var c = 0; c < _channels; c++)
        {
            var x = double.IsFinite(frame[c]) ? frame[c] : 0;
            var offset = c * Taps * 2;
            _history[offset + _head] = _history[offset + _head + Taps] = x;
            Peak = Math.Max(Peak, Math.Abs(x));
            foreach (var phase in Coefficients)
            {
                double value = 0;
                for (var i = 0; i < Taps; i++)
                    value += _history[offset + next + i] * phase[i];
                Peak = Math.Max(Peak, Math.Abs(value));
            }
        }
        _head = next;
    }
}
