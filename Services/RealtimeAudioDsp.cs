using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Allocation-free stereo channel DSP. Coefficients are calculated
/// when publishing an immutable mixer snapshot, not on the device thread.
/// Preview uses a linked peak compressor/limiter; FFmpeg remains the final
/// export reference and the path for integrated loudness and spectral NR.</summary>
internal static class RealtimeAudioDsp
{
    public const double Rate = 48000;
    public static double Linear(double db) => Math.Pow(10, db / 20);
    public static double Smooth(double milliseconds) =>
        Math.Exp(-1 / (Rate * Math.Max(.1, milliseconds) / 1000));

    internal readonly record struct Coeff(double B0, double B1, double B2,
        double A1, double A2)
    {
        public static Coeff Identity => new(1, 0, 0, 0, 0);
        public static Coeff Eq(double frequency, double db, int type)
        {
            if (db == 0) return Identity;
            var a = Math.Pow(10, Math.Clamp(db, -24, 24) / 40);
            var w = 2 * Math.PI * frequency / Rate;
            var c = Math.Cos(w);
            var s = Math.Sin(w);
            var alpha = s / (2 * Math.Sqrt(.5));
            double b0, b1, b2, a0, a1, a2;
            if (type == 0)
            {
                var z = 2 * Math.Sqrt(a) * alpha;
                b0 = a * ((a + 1) - (a - 1) * c + z);
                b1 = 2 * a * ((a - 1) - (a + 1) * c);
                b2 = a * ((a + 1) - (a - 1) * c - z);
                a0 = (a + 1) + (a - 1) * c + z;
                a1 = -2 * ((a - 1) + (a + 1) * c);
                a2 = (a + 1) + (a - 1) * c - z;
            }
            else if (type == 2)
            {
                var z = 2 * Math.Sqrt(a) * alpha;
                b0 = a * ((a + 1) + (a - 1) * c + z);
                b1 = -2 * a * ((a - 1) + (a + 1) * c);
                b2 = a * ((a + 1) + (a - 1) * c - z);
                a0 = (a + 1) - (a - 1) * c + z;
                a1 = 2 * ((a - 1) - (a + 1) * c);
                a2 = (a + 1) - (a - 1) * c - z;
            }
            else
            {
                // One-octave peaking filter.
                alpha = s * Math.Sinh(Math.Log(2) / 2 * w / s);
                b0 = 1 + alpha * a; b1 = -2 * c; b2 = 1 - alpha * a;
                a0 = 1 + alpha / a; a1 = -2 * c; a2 = 1 - alpha / a;
            }
            return new(b0 / a0, b1 / a0, b2 / a0, a1 / a0, a2 / a0);
        }
    }

    internal sealed record Strip(Coeff Low, Coeff Mid, Coeff High, bool Compressor,
        double Threshold, double Ratio, double DuckThreshold, double DuckRatio,
        double DuckAttack, double DuckRelease)
    {
        public static Strip From(AudioTrackSettings s) => new(
            Coeff.Eq(120, s.EqLowDb, 0), Coeff.Eq(1000, s.EqMidDb, 1),
            Coeff.Eq(6000, s.EqHighDb, 2), s.CompressorEnabled,
            Linear(s.CompressorThresholdDb), Math.Max(1, s.CompressorRatio),
            Linear(s.DuckThresholdDb), Math.Max(1, s.DuckRatio),
            DetectorCoefficient(s.DuckAttackMs), DetectorCoefficient(s.DuckReleaseMs));
    }

    private struct Filter
    {
        private double _l1, _l2, _r1, _r2;
        private static double Step(double x, Coeff c, ref double z1, ref double z2)
        {
            var y = c.B0 * x + z1;
            z1 = c.B1 * x - c.A1 * y + z2;
            z2 = c.B2 * x - c.A2 * y;
            // Suppress denormals; invalid media must not poison filter state.
            if (!double.IsFinite(y) || !double.IsFinite(z1) || !double.IsFinite(z2))
            { z1 = z2 = 0; return 0; }
            if (Math.Abs(z1) < 1e-25) z1 = 0;
            if (Math.Abs(z2) < 1e-25) z2 = 0;
            return y;
        }
        public void Apply(Coeff c, ref double left, ref double right)
        {
            left = Step(left, c, ref _l1, ref _l2);
            right = Step(right, c, ref _r1, ref _r2);
        }
    }

    private struct EqState
    {
        private Filter _low, _mid, _high;
        public void Apply(Strip s, ref double l, ref double r)
        {
            _low.Apply(s.Low, ref l, ref r);
            _mid.Apply(s.Mid, ref l, ref r);
            _high.Apply(s.High, ref l, ref r);
        }
    }

    internal sealed class Channel
    {
        private const int Fade = 240;
        private static readonly double Attack = DetectorCoefficient(20), Release = DetectorCoefficient(250);
        private EqState _eq, _oldEq;
        private Strip? _current, _old;
        private int _fade;
        private double _energy;

        public void Set(Strip next)
        {
            if (_current == next) return;
            if (_current is not null &&
                (_current.Low != next.Low || _current.Mid != next.Mid || _current.High != next.High))
            {
                _old = _current;
                _oldEq = _eq;
                _fade = Fade;
            }
            _current = next;
        }

        public void Process(ref double l, ref double r)
        {
            if (_current is not { } s) return;
            var oldL = l; var oldR = r;
            _eq.Apply(s, ref l, ref r);
            if (_fade > 0 && _old is { } old)
            {
                _oldEq.Apply(old, ref oldL, ref oldR);
                var mix = (Fade - _fade + 1) / (double)Fade;
                l = oldL + (l - oldL) * mix;
                r = oldR + (r - oldR) * mix;
                if (--_fade == 0) _old = null;
            }
            _energy = Detect(_energy, l, r, Attack, Release);
            var gain = s.Compressor ? SoftKneeGain(_energy, s.Threshold, s.Ratio) : 1;
            l *= gain;
            r *= gain;
        }
    }

    // FFmpeg acompressor/sidechaincompress defaults: average channel link,
    // RMS detector, 2.82843 linear knee, 4000/(rate*ms) detector coefficient.
    // Both preview and the shared filter builder keep these choices.
    internal static double DetectorCoefficient(double ms) =>
        Math.Min(1, 4000 / (Rate * Math.Max(.01, ms)));
    internal static double Detect(double state, double left, double right, double attack, double release)
    {
        var average = (Math.Abs(left) + Math.Abs(right)) * .5;
        var energy = average * average;
        return state + (energy - state) * (energy > state ? attack : release);
    }
    internal static double SoftKneeGain(double energy, double threshold, double ratio)
    {
        if (energy <= 0 || ratio <= 1) return 1;
        var level = Math.Sqrt(energy);
        const double halfKnee = .5198603854199589; // log(sqrt(8))/2
        if (level <= threshold * .5946035575013605) return 1;
        var relative = Math.Log(level / Math.Max(1e-12, threshold));
        var compressed = relative >= halfKnee ? relative :
            (relative + halfKnee) * (relative + halfKnee) / (4 * halfKnee);
        return Math.Exp((1 / ratio - 1) * compressed);
    }
    internal static double Approach(double current, double target, double attack, double release) =>
        target + (current - target) * (target < current ? attack : release);

    internal sealed class Duck
    {
        private double _energy;
        public double Process(double l, double r, Strip settings)
        {
            _energy = Detect(_energy, l, r, settings.DuckAttack, settings.DuckRelease);
            return SoftKneeGain(_energy, settings.DuckThreshold, settings.DuckRatio);
        }
        public void Reset() => _energy = 0;
    }

    internal sealed class Limiter
    {
        private double _gain = 1;
        private static readonly double Release = Smooth(50);
        public void Process(bool enabled, double ceiling, ref double l, ref double r)
        {
            var peak = Math.Max(Math.Abs(l), Math.Abs(r));
            var target = enabled && peak > ceiling ? ceiling / peak : 1;
            // Instant linked attack guarantees the sample peak ceiling.
            // Smooth release avoids gain pumping; no hidden lookahead delay.
            _gain = !enabled ? 1 : target < _gain ? target : Approach(_gain, target, 0, Release);
            l *= _gain;
            r *= _gain;
        }
    }
}
