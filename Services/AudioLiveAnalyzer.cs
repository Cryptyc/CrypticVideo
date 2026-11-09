namespace CrypticVideo.Services;

/// <summary>
/// Live monitor of PCM actually consumed by WaveOut (48 kHz, 16-bit stereo).
/// K-weighting and gated 400-ms blocks approximate EBU R128 BS.1770.
/// Momentary = 400 ms, short-term = 3 s; integrated is gated over the
/// current playback run. The waveform spectrum is a 1024-point Hann FFT.
/// This is not an offline calibrated true-peak measurement.
/// </summary>
internal sealed record AudioMonitorSnapshot(
    double LeftPeak, double RightPeak,
    double MomentaryLufs, double ShortTermLufs,
    double IntegratedLufs, double[] Spectrum);

internal sealed class AudioLiveAnalyzer
{
    private sealed class Biquad
    {
        private readonly double _b0, _b1, _b2, _a1, _a2;
        private double _z1, _z2;
        public Biquad(double b0, double b1, double b2,
            double a1, double a2)
        {
            _b0 = b0; _b1 = b1; _b2 = b2;
            _a1 = a1; _a2 = a2;
        }
        public double Process(double sample)
        {
            var y = _b0 * sample + _z1;
            _z1 = _b1 * sample - _a1 * y + _z2;
            _z2 = _b2 * sample - _a2 * y;
            return y;
        }
    }

    private static Biquad Shelf() => new(
        1.53512485958697, -2.69169618940638, 1.19839281085285,
        -1.69065929318241, .73248077421585);
    private static Biquad HighPass() => new(
        1, -2, 1, -1.99004745483398, .99007225036621);

    private readonly Biquad _leftShelf = Shelf(), _leftHighPass = HighPass();
    private readonly Biquad _rightShelf = Shelf(), _rightHighPass = HighPass();
    private readonly Queue<double> _shortBlocks = new();
    private readonly double[] _energyBins = new double[900];
    private readonly int[] _countBins = new int[900];
    private readonly double[] _sampleHistory = new double[1024];
    private double _shortSum, _blockEnergy;
    private int _blockSamples;
    // At 48 kHz an int sample counter wraps after about 12.4 hours.
    // 24-hour timelines must not access a negative ring-buffer index.
    private long _sampleHead;
    private double _peakLeft, _peakRight;

    public AudioMonitorSnapshot? AddPcm(byte[] buffer, int offset, int count)
    {
        AudioMonitorSnapshot? result = null;
        for (var i = offset; i + 3 < offset + count; i += 4)
        {
            var left = (short)(buffer[i] | buffer[i + 1] << 8) / 32768.0;
            var right = (short)(buffer[i + 2] | buffer[i + 3] << 8) / 32768.0;
            _peakLeft = Math.Max(_peakLeft, Math.Abs(left));
            _peakRight = Math.Max(_peakRight, Math.Abs(right));
            var l = _leftHighPass.Process(_leftShelf.Process(left));
            var r = _rightHighPass.Process(_rightShelf.Process(right));
            _blockEnergy += l * l + r * r;
            _sampleHistory[(int)(_sampleHead++ & 1023)] = (left + right) * .5;
            _blockSamples++;
            if (_blockSamples < 4800) continue; // 100 ms of 48 kHz PCM
            var energy = _blockEnergy / _blockSamples;
            _shortBlocks.Enqueue(energy);
            _shortSum += energy;
            if (_shortBlocks.Count > 30)
                _shortSum -= _shortBlocks.Dequeue();

            // R128 overlapping 400 ms blocks with 100 ms hop.
            if (_shortBlocks.Count >= 4)
            {
                var momentaryEnergy = _shortBlocks.Reverse().Take(4).Average();
                var lufs = Lufs(momentaryEnergy);
                if (lufs > -70)
                {
                    var bucket = Math.Clamp((int)((lufs + 70) * 10), 0, 899);
                    _energyBins[bucket] += momentaryEnergy;
                    _countBins[bucket]++;
                }
            }
            var m = _shortBlocks.Count >= 4 ?
                Lufs(_shortBlocks.Reverse().Take(4).Average()) : -70;
            var st = _shortBlocks.Count >= 30 ?
                Lufs(_shortSum / _shortBlocks.Count) : -70;

            var integrated = Integrated();
            result = new AudioMonitorSnapshot(_peakLeft, _peakRight,
                m, st, integrated, Spectrum());
            _peakLeft = _peakRight = _blockEnergy = 0;
            _blockSamples = 0;
        }
        return result;
    }

    private static double Lufs(double energy) =>
        energy <= 1e-12 ? -70 :
            Math.Max(-70, -.691 + 10 * Math.Log10(energy));

    private double Integrated()
    {
        double absoluteSum = 0;
        var absoluteCount = 0;
        for (var i = 0; i < _energyBins.Length; i++)
        {
            absoluteSum += _energyBins[i];
            absoluteCount += _countBins[i];
        }
        if (absoluteCount == 0) return -70;
        var threshold = Lufs(absoluteSum / absoluteCount) - 10;
        var bin = Math.Clamp((int)((threshold + 70) * 10), 0, 899);
        double gated = 0;
        var count = 0;
        for (var i = bin; i < _energyBins.Length; i++)
        {
            gated += _energyBins[i];
            count += _countBins[i];
        }
        return count == 0 ? -70 : Lufs(gated / count);
    }

    private double[] Spectrum()
    {
        const int size = 1024;
        const int bands = 24;
        var real = new double[size];
        var imag = new double[size];
        var cursor = (int)(_sampleHead & (size - 1));
        for (var i = 0; i < size; i++)
        {
            var sample = _sampleHistory[(cursor + i) % size];
            real[i] = sample * (.5 - .5 * Math.Cos(2 * Math.PI * i / (size - 1)));
        }

        // Iterative radix-2 FFT. 10 transforms/s, off the UI thread,
        // with at most 1024 samples and 24 bars per update.
        for (var i = 1, j = 0; i < size; i++)
        {
            var bit = size >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i >= j) continue;
            (real[i], real[j]) = (real[j], real[i]);
        }
        for (var length = 2; length <= size; length <<= 1)
        {
            var angle = -2 * Math.PI / length;
            var wc = Math.Cos(angle);
            var ws = Math.Sin(angle);
            for (var start = 0; start < size; start += length)
            {
                var wr = 1.0; var wi = 0.0;
                for (var j = 0; j < length / 2; j++)
                {
                    var even = start + j;
                    var odd = even + length / 2;
                    var tr = real[odd] * wr - imag[odd] * wi;
                    var ti = real[odd] * wi + imag[odd] * wr;
                    real[odd] = real[even] - tr;
                    imag[odd] = imag[even] - ti;
                    real[even] += tr;
                    imag[even] += ti;
                    (wr, wi) = (wr * wc - wi * ws, wi * wc + wr * ws);
                }
            }
        }
        var values = new double[bands];
        for (var b = 0; b < bands; b++)
        {
            var lo = 45 * Math.Pow(16000.0 / 45, b / (double)bands);
            var hi = 45 * Math.Pow(16000.0 / 45, (b + 1.0) / bands);
            var binLo = Math.Clamp((int)Math.Ceiling(lo * size / 48000), 1, size / 2 - 1);
            var binHi = Math.Clamp((int)Math.Ceiling(hi * size / 48000), binLo + 1, size / 2);
            var energy = 0.0;
            for (var i = binLo; i < binHi; i++)
                energy = Math.Max(energy, Math.Sqrt(real[i] * real[i] + imag[i] * imag[i]));
            var db = 20 * Math.Log10(Math.Max(1e-8, energy * 4 / size));
            values[b] = Math.Clamp((db + 76) / 76, 0, 1);
        }
        return values;
    }
}
