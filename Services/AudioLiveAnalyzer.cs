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
    double IntegratedLufs, double[] Spectrum,
    double? LoudnessRangeLu = null, double SessionPeak = 0, double TruePeakEstimate = 0, double[]? SurroundPeaks = null);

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

    private readonly Biquad[] _shelves, _highPasses;
    private readonly int _channels;
    private readonly double[] _peaks;
    private static readonly double[] SurroundWeights = { 1, 1, 1, 0, 1.41, 1.41 };
    private readonly double[] _shortBlocks = new double[30];
    private int _shortHead, _shortCount, _lraHop;
    private readonly double[] _lraEnergy = new double[900];
    private readonly long[] _lraCounts = new long[900];
    private readonly double[] _fftReal = new double[1024], _fftImag = new double[1024];
    private static readonly double[] Hann = Enumerable.Range(0, 1024)
        .Select(i => .5 - .5 * Math.Cos(2 * Math.PI * i / 1023)).ToArray();
    private double _sessionPeak;
    private readonly AudioTruePeakMeter _truePeak;
    private readonly double[] _energyBins = new double[900];
    private readonly long[] _countBins = new long[900];
    private readonly double[] _sampleHistory = new double[1024];
    private double _shortSum, _blockEnergy;
    private int _blockSamples;
    // At 48 kHz an int sample counter wraps after about 12.4 hours.
    // 24-hour timelines must not access a negative ring-buffer index.
    private long _sampleHead;
    internal AudioLiveAnalyzer(int channels = 2)
    {
        if (channels is not (2 or 6)) throw new ArgumentOutOfRangeException(nameof(channels));
        _channels = channels;
        _peaks = new double[channels];
        _shelves = Enumerable.Range(0, channels).Select(_ => Shelf()).ToArray();
        _highPasses = Enumerable.Range(0, channels).Select(_ => HighPass()).ToArray();
        _truePeak = new AudioTruePeakMeter(channels);
    }

    public AudioMonitorSnapshot? AddPcm(byte[] buffer, int offset, int count)
    {
        AudioMonitorSnapshot? result = null;
        var frameBytes = _channels * 2;
        Span<double> samples = stackalloc double[6];
        for (var i = offset; i + frameBytes <= offset + count; i += frameBytes)
        {
            for (var c = 0; c < _channels; c++)
            {
                var at = i + c * 2;
                var x = (short)(buffer[at] | buffer[at + 1] << 8) / 32768.0;
                samples[c] = x;
                _peaks[c] = Math.Max(_peaks[c], Math.Abs(x));
                _sessionPeak = Math.Max(_sessionPeak, Math.Abs(x));
                var weight = _channels == 6 ? SurroundWeights[c] : 1;
                if (weight == 0) continue;
                var weighted = _highPasses[c].Process(_shelves[c].Process(x));
                _blockEnergy += weight * weighted * weighted;
            }
            _truePeak.Add(samples[.._channels]);
            // Spectrum represents the front pair, not a surround downmix.
            _sampleHistory[(int)(_sampleHead++ & 1023)] = (samples[0] + samples[1]) * .5;
            _blockSamples++;
            if (_blockSamples < 4800) continue; // 100 ms of 48 kHz PCM
            var energy = _blockEnergy / _blockSamples;
            if (_shortCount == _shortBlocks.Length)
                _shortSum -= _shortBlocks[_shortHead];
            else _shortCount++;
            _shortBlocks[_shortHead] = energy;
            _shortHead = (_shortHead + 1) % _shortBlocks.Length;
            _shortSum += energy;

            double momentaryEnergy = 0;
            if (_shortCount >= 4)
            {
                for (var n = 1; n <= 4; n++)
                    momentaryEnergy += _shortBlocks[(_shortHead + 30 - n) % 30];
                momentaryEnergy /= 4;
                if (momentaryEnergy > AbsoluteGate)
                {
                    var bucket = Bucket(momentaryEnergy);
                    _energyBins[bucket] += momentaryEnergy;
                    _countBins[bucket]++;
                }
            }
            var shortEnergy = _shortCount == 30 ? Math.Max(0, _shortSum / 30) : 0;
            // LRA uses complete three-second windows at a one-second hop.
            if (_shortCount == 30 && _lraHop++ % 10 == 0 && shortEnergy > AbsoluteGate)
            {
                var bucket = Bucket(shortEnergy);
                _lraEnergy[bucket] += shortEnergy;
                _lraCounts[bucket]++;
            }
            var m = Lufs(momentaryEnergy);
            var st = Lufs(shortEnergy);
            result = new AudioMonitorSnapshot(_peaks[0], _peaks[1],
                m, st, Integrated(), Spectrum(), LoudnessRange(), _sessionPeak, _truePeak.Peak,
                _channels == 6 ? (double[])_peaks.Clone() : null);
            Array.Clear(_peaks);
            _blockEnergy = 0;
            _blockSamples = 0;
        }
        return result;
    }

    private static double Lufs(double energy) =>
        energy <= 1e-12 ? -70 :
            Math.Max(-70, -.691 + 10 * Math.Log10(energy));

    private static readonly double AbsoluteGate = Math.Pow(10, (-70 + .691) / 10);
    private static int Bucket(double energy) => Math.Clamp((int)Math.Floor((Lufs(energy) + 70) * 10), 0, 899);

    // Histogram estimate of EBU Tech 3342 loudness range, with a relative
    // -20 LU gate and the 10th/95th percentiles of gated short-term levels.
    private double? LoudnessRange()
    {
        long total = 0;
        double energy = 0;
        for (var i = 0; i < _lraCounts.Length; i++)
        {
            total += _lraCounts[i];
            energy += _lraEnergy[i];
        }
        if (total < 2) return null;
        var first = Math.Clamp((int)Math.Ceiling((Lufs(energy / total) - 20 + 70) * 10), 0, 899);
        long gated = 0;
        for (var i = first; i < _lraCounts.Length; i++) gated += _lraCounts[i];
        if (gated < 2) return null;
        var low = Percentile(.10);
        var high = Percentile(.95);
        return (high - low) / 10d;

        int Percentile(double fraction)
        {
            var rank = (long)Math.Ceiling(fraction * gated);
            long count = 0;
            for (var i = first; i < _lraCounts.Length; i++)
            {
                count += _lraCounts[i];
                if (count >= rank) return i;
            }
            return _lraCounts.Length - 1;
        }
    }

    private double Integrated()
    {
        double absoluteSum = 0;
        long absoluteCount = 0;
        for (var i = 0; i < _energyBins.Length; i++)
        {
            absoluteSum += _energyBins[i];
            absoluteCount += _countBins[i];
        }
        if (absoluteCount == 0) return -70;
        var threshold = Lufs(absoluteSum / absoluteCount) - 10;
        var bin = Math.Clamp((int)Math.Ceiling((threshold + 70) * 10), 0, 899);
        double gated = 0;
        long count = 0;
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
        var real = _fftReal;
        var imag = _fftImag;
        Array.Clear(imag);
        var cursor = (int)(_sampleHead & (size - 1));
        for (var i = 0; i < size; i++)
        {
            var sample = _sampleHistory[(cursor + i) % size];
            real[i] = sample * Hann[i];
        }

        // Iterative radix-2 FFT. 10 transforms/s, off the UI thread,
        // with at most 1024 samples and 24 bars per update.
        for (int i = 1, j = 0; i < size; i++)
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
