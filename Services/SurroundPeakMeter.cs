using NAudio.Wave;
using System.Buffers.Binary;

namespace CrypticVideo.Services;

/// <summary>Discrete 5.1 PCM monitor. FL FR FC LFE BL BR; no synthetic
/// stereo downmix is used for loudness; LFE is excluded and surrounds weighted.</summary>
internal sealed class SurroundPeakMeter : IWaveProvider
{
    private readonly IWaveProvider _source;
    private readonly Action<double, double> _report;
    private readonly Action<AudioMonitorSnapshot> _telemetry;
    private readonly AudioLiveAnalyzer _analyzer = new(6);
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
            left = Math.Max(left, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(i, 2))) / 32768d);
            right = Math.Max(right, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(i + 2, 2))) / 32768d);
        }
        if (_analyzer.AddPcm(buffer, offset, read) is { } snapshot)
            _telemetry(snapshot);
        _report(left, right);
        return read;
    }
}
