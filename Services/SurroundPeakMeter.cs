using NAudio.Wave;
using System.Buffers.Binary;

namespace CrypticVideo.Services;

/// <summary>Discrete 5.1 PCM monitor. FL FR FC LFE BL BR; no synthetic
/// stereo loudness values are displayed for this mode.</summary>
internal sealed class SurroundPeakMeter : IWaveProvider
{
    private readonly IWaveProvider _source;
    private readonly Action<double, double> _report;
    private readonly Action<AudioMonitorSnapshot> _telemetry;
    private readonly double[] _peaks = new double[6];
    private int _frames;
    internal SurroundPeakMeter(IWaveProvider source, Action<double, double> report,
        Action<AudioMonitorSnapshot> telemetry)
    {
        if (source.WaveFormat.Channels != 6 || source.WaveFormat.BitsPerSample != 16 ||
            source.WaveFormat.SampleRate != 48000)
            throw new ArgumentException("Expected 48 kHz 16-bit 5.1 PCM.");
        _source = source; _report = report; _telemetry = telemetry;
    }
    public WaveFormat WaveFormat => _source.WaveFormat;
    public int Read(byte[] buffer, int offset, int count)
    {
        var read = _source.Read(buffer, offset, count);
        double left = 0, right = 0;
        for (var i = offset; i + 12 <= offset + read; i += 12)
        {
            for (var c = 0; c < 6; c++)
            {
                var value = Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(i + c * 2, 2))) / 32768d;
                _peaks[c] = Math.Max(_peaks[c], value);
                if (c == 0) left = Math.Max(left, value);
                if (c == 1) right = Math.Max(right, value);
            }
            if (++_frames == 4800)
            {
                _telemetry(new AudioMonitorSnapshot(_peaks[0], _peaks[1], -70, -70, -70,
                    Array.Empty<double>(), SurroundPeaks: (double[])_peaks.Clone()));
                Array.Clear(_peaks);
                _frames = 0;
            }
        }
        _report(left, right);
        return read;
    }
}
