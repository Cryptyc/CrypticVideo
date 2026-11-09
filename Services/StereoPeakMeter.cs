using NAudio.Wave;

namespace CrypticVideo.Services;

/// <summary>
/// Stereo 16-bit PCM peak detector wrapped around the actual playback source.
/// The soundcard reads this provider on its audio thread, so readings track
/// audible playback rather than FFmpeg's lookahead/prebuffer position.
/// </summary>
internal sealed class StereoPeakMeter : IWaveProvider
{
    private readonly IWaveProvider _source;
    private readonly Action<double, double> _report;
    private readonly Action<AudioMonitorSnapshot>? _telemetry;
    private readonly AudioLiveAnalyzer? _analyzer;

    public StereoPeakMeter(IWaveProvider source, Action<double, double> report,
        Action<AudioMonitorSnapshot>? telemetry = null)
    {
        if (source.WaveFormat.BitsPerSample != 16 ||
            source.WaveFormat.Channels != 2)
            throw new ArgumentException("Audio metering expects 16-bit stereo PCM.", nameof(source));
        _source = source;
        _report = report;
        _telemetry = telemetry;
        if (telemetry is not null && source.WaveFormat.SampleRate == 48000)
            _analyzer = new AudioLiveAnalyzer();
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public int Read(byte[] buffer, int offset, int count)
    {
        var read = _source.Read(buffer, offset, count);
        var left = 0;
        var right = 0;
        for (var i = offset; i + 3 < offset + read; i += 4)
        {
            var l = (short)(buffer[i] | (buffer[i + 1] << 8));
            var r = (short)(buffer[i + 2] | (buffer[i + 3] << 8));
            left = Math.Max(left, Math.Abs((int)l));
            right = Math.Max(right, Math.Abs((int)r));
        }
        _report(Math.Min(1, left / 32768.0), Math.Min(1, right / 32768.0));
        // Real-time analysis runs against bytes already consumed by the
        // audio device, never FFmpeg's lookahead PCM queue.
        if (_analyzer?.AddPcm(buffer, offset, read) is { } snapshot)
            _telemetry?.Invoke(snapshot);
        return read;
    }
}
