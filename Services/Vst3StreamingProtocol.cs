using CrypticVideo.Models;

namespace CrypticVideo.Services;

// Shared by the editor and the isolated worker. All integers and IEEE float
// samples on the binary pipe are little-endian. One outstanding block per
// session, no vendor code or pipe waits on the device callback.
internal static class Vst3StreamingProtocol
{
    public const int Magic = 0x43563333; // CV33: indexed parameter deltas and per-block latency
    public const int SurroundMagic = 0x43563334; // CV34: explicit channel count and speaker mask
    public const int SurroundMask = 0x3f;
    public const int ParametersCommand = -1;
    public static int BytesPerFrame(int channels) => channels is 2 or 6 ? channels * 4 : throw new ArgumentOutOfRangeException(nameof(channels));
    public sealed record ParameterDelta(int Index, Vst3ParameterSetting[] Settings);

    public static bool SameParameters(IReadOnlyList<Vst3ParameterSetting>? a,
        IReadOnlyList<Vst3ParameterSetting>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if ((a?.Count ?? 0) != (b?.Count ?? 0)) return false;
        for (var i = 0; i < (a?.Count ?? 0); i++)
        {
            var x = a![i]; var y = b![i];
            if (x.ParameterId != y.ParameterId || x.Value != y.Value ||
                !(x.Keys ?? Array.Empty<Vst3AutomationPoint>()).SequenceEqual(
                    y.Keys ?? Array.Empty<Vst3AutomationPoint>())) return false;
        }
        return true;
    }

    public static bool SameChainParameters(IReadOnlyList<Vst3EffectInstance> previous,
        IReadOnlyList<Vst3EffectInstance> next)
    {
        if (previous.Count != next.Count) return false;
        for (var i = 0; i < next.Count; i++)
            if (!SameParameters(previous[i].Parameters, next[i].Parameters)) return false;
        return true;
    }

    public static ParameterDelta[] Deltas(IReadOnlyList<Vst3EffectInstance> previous,
        IReadOnlyList<Vst3EffectInstance> next)
    {
        if (previous.Count != next.Count) throw new InvalidDataException("VST3 chain changed.");
        return Enumerable.Range(0, next.Count)
            .Where(i => !SameParameters(previous[i].Parameters, next[i].Parameters))
            .Select(i => new ParameterDelta(i, next[i].Parameters?.ToArray() ??
                Array.Empty<Vst3ParameterSetting>())).ToArray();
    }
    public const int MaxParameterBytes = 16 * 1024 * 1024;
    public const int Rate = 48000;
    public const int BlockFrames = 512;
    public const int FrameBytes = 8;
    public const int MaxLatency = Rate * 10;

    public static int[] PrefixLatencies(IEnumerable<long> latencies)
    {
        var result = new List<int> { 0 };
        foreach (var delay in latencies)
        {
            if (delay < 0 || delay > MaxLatency - result[^1])
                throw new InvalidDataException("VST3 chain latency exceeds ten seconds.");
            result.Add(result[^1] + (int)delay);
        }
        return result.ToArray();
    }

    // Controller setters can enqueue changes that the processor applies
    // only at the next process() call. Do not negotiate the pre-edit latency
    // and immediately fail/restart forever on the first programme block.
    // Two unchanged reports after silent processing settle the initial
    // parameters. Non-convergent effects are rejected rather than guessed.
    public static void SettleInitialLatency(Func<int[]> read, Action processSilence)
    {
        var previous = read();
        var stable = 0;
        for (var i = 0; i < 8; i++)
        {
            processSilence();
            var next = read();
            stable = previous.SequenceEqual(next) ? stable + 1 : 0;
            if (stable >= 2) return;
            previous = next;
        }
        throw new InvalidOperationException("VST3 initial latency did not stabilize.");
    }

    public static double AutomationTime(double origin, long processed, int precedingLatency) =>
        origin + Math.Max(0, processed - precedingLatency) / (double)Rate;
}

/// <summary>Advance processing time, not presentation time. Remove a chain's
/// initial reported delay and flush its last delayed input with silence.
/// Each chain independently delivers exactly its original input length.</summary>
internal sealed class Vst3DelayCompensation
{
    private int _skip;
    public long Remaining { get; private set; }

    public Vst3DelayCompensation(long frames, int latency)
    {
        if (frames < 0 || latency < 0 || latency > Vst3StreamingProtocol.MaxLatency)
            throw new ArgumentOutOfRangeException(nameof(latency));
        Remaining = frames;
        _skip = latency;
    }

    public (int Offset, int Count) Take(int frames)
    {
        if (frames < 0 || frames > Vst3StreamingProtocol.BlockFrames)
            throw new ArgumentOutOfRangeException(nameof(frames));
        var skip = Math.Min(_skip, frames);
        _skip -= skip;
        var count = (int)Math.Min(Remaining, frames - skip);
        Remaining -= count;
        return (skip, count);
    }

    public int FlushFrames => Remaining == 0 ? 0 :
        (int)Math.Min(Vst3StreamingProtocol.BlockFrames, Remaining + _skip);
}


/// <summary>Map each wet block to its reported programme sample range.
/// Repeated samples after an increased delay are discarded. A short gap
/// after a decrease is concealed by interpolation, without shifting the
/// timeline or recreating the native chain. Larger holes require re-prime:
/// a vendor's missing wet history cannot be reconstructed from timestamps.</summary>
internal sealed class Vst3AdaptiveDelay
{
    internal const int MaximumConcealment = 240;
    internal const int MaximumRecoveryGap = 4800, MaximumRecoveryTotal = 48000;
    private readonly long _length;
    private readonly int _channels, _frameBytes;
    private readonly Func<long, int, byte[]>? _dryRecovery;
    private readonly float[] _last, _from;
    private long _processed, _emitted;
    private int _latency, _fade;
    public long Remaining => _length - _emitted;
    public long Processed => _processed;
    public long RecoveredFrames { get; private set; }

    // Only an explicitly degraded offline preview may supply original dry
    // samples for an unrecoverable wet gap. Strict streaming/export reject it.
    public Vst3AdaptiveDelay(long length, int latency, int channels = 2,
        Func<long, int, byte[]>? dryRecovery = null)
    {
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
        if (channels is not (2 or 6)) throw new ArgumentOutOfRangeException(nameof(channels));
        _length = length; Validate(latency); _latency = latency;
        _channels = channels; _frameBytes = channels * 4;
        _last = new float[channels]; _from = new float[channels]; _dryRecovery = dryRecovery;
    }

    private static void Validate(int latency)
    {
        if (latency < 0 || latency > Vst3StreamingProtocol.MaxLatency)
            throw new InvalidDataException("Invalid VST3 block latency.");
    }
    public int FlushFrames => Remaining <= 0 ? 0 :
        (int)Math.Min(Vst3StreamingProtocol.BlockFrames, Math.Max(1, _length + _latency - _processed));

    public byte[] Map(byte[] block, int latency)
    {
        Validate(latency);
        var frames = block.Length / _frameBytes;
        if (frames <= 0 || frames > Vst3StreamingProtocol.BlockFrames || block.Length % _frameBytes != 0)
            throw new InvalidDataException("Invalid wet PCM block.");
        var start = _processed - latency;
        _processed += frames;
        var gap = (int)Math.Min(Remaining, Math.Max(0, start - _emitted));
        byte[]? bridge = null;
        if (gap > MaximumConcealment)
        {
            if (_dryRecovery is null || gap > MaximumRecoveryGap ||
                RecoveredFrames + gap > MaximumRecoveryTotal)
                throw new Vst3LatencyChangedException(_latency, latency);
            bridge = _dryRecovery(_emitted, gap);
            if (bridge.Length != checked(gap * _frameBytes))
                throw new InvalidDataException("Invalid offline VST3 recovery samples.");
            RecoveredFrames += gap;
        }
        if (latency != _latency)
        {
            Array.Copy(_last, _from, _channels);
            _fade = MaximumConcealment;
            _latency = latency;
        }
        var skip = (int)Math.Clamp(_emitted - start, 0, frames);
        var count = (int)Math.Min(Remaining - gap, frames - skip);
        if (count + gap == 0) return Array.Empty<byte>();
        var output = new byte[checked((count + gap) * _frameBytes)];
        float Read(byte[] data, int frame, int channel)
        {
            var sample = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(
                data.AsSpan(frame * _frameBytes + channel * 4, 4));
            return float.IsFinite(sample) ? sample : 0;
        }
        void Write(int frame, int c, double sample)
        {
            _last[c] = double.IsFinite(sample) ? (float)Math.Clamp(sample, -float.MaxValue, float.MaxValue) : 0;
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(
                output.AsSpan(frame * _frameBytes + c * 4, 4), _last[c]);
        }
        static double Blend(float from, float to, double t) => (1 - t) * from + t * to;
        Span<float> previous = stackalloc float[6];
        _last.AsSpan().CopyTo(previous);
        for (var i = 0; i < gap; i++)
        {
            for (var c = 0; c < _channels; c++)
            {
                var next = count > 0 ? Read(block, skip, c) : previous[c];
                if (bridge is null) Write(i, c, Blend(previous[c], next, (i + 1d) / (gap + 1)));
                else
                {
                    var dry = Read(bridge, i, c);
                    var edge = Math.Min(MaximumConcealment, gap / 2);
                    var value = i < edge ? Blend(previous[c], dry, (i + 1d) / (edge + 1)) :
                        i >= gap - edge ? Blend(dry, next, (i - (gap - edge) + 1d) / (edge + 1)) : dry;
                    Write(i, c, value);
                }
            }
        }
        if (gap > 0) _fade = 0;
        for (var i = 0; i < count; i++)
        {
            var gain = _fade > 0 ? (MaximumConcealment - _fade + 1d) / MaximumConcealment : 1;
            for (var c = 0; c < _channels; c++)
            {
                var value = Read(block, skip + i, c);
                Write(gap + i, c, _fade > 0 ? Blend(_from[c], value, gain) : value);
            }
            if (_fade > 0) _fade--;
        }
        _emitted += count + gap;
        return output;
    }
}

internal sealed class Vst3LatencyChangedException : InvalidOperationException
{
    public Vst3LatencyChangedException(int before, int after)
        : base($"VST3 latency changed ({before} → {after} samples); preview must re-prime.") { }
}
