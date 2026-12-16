using NAudio.Wave;

namespace CrypticVideo.Services;

/// <summary>One immutable, sample-aligned loop, repeated without device
/// resets, PCM allocation, pipe waits, or silence between repetitions.</summary>
internal sealed class LoopPcmProvider : IWaveProvider
{
    public const double MaximumSeconds = 3.2;
    private readonly byte[] _pcm;
    private int _cursor;
    public WaveFormat WaveFormat { get; }

    internal static long Frames(double start, double end) =>
        (long)Math.Round(end * 48000) - (long)Math.Round(start * 48000);

    public LoopPcmProvider(byte[] pcm, WaveFormat? format = null)
    {
        WaveFormat = format ?? new WaveFormat(48000, 16, 2);
        var frameBytes = WaveFormat.BlockAlign;
        if (WaveFormat.SampleRate != 48000 || WaveFormat.BitsPerSample != 16 ||
            WaveFormat.Channels is not (2 or 6) || pcm.Length == 0 || pcm.Length % frameBytes != 0 ||
            pcm.Length > MaximumSeconds * 48000 * frameBytes)
            throw new ArgumentException("Invalid bounded PCM loop.", nameof(pcm));
        _pcm = pcm;
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        // Byte-wise wrapping also preserves a partial stereo frame should
        // an output adapter request an unusual unaligned byte count.
        for (var copied = 0; copied < count;)
        {
            var n = Math.Min(count - copied, _pcm.Length - _cursor);
            Buffer.BlockCopy(_pcm, _cursor, buffer, offset + copied, n);
            copied += n;
            _cursor = (_cursor + n) % _pcm.Length;
        }
        return count;
    }
}
