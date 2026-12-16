using CrypticVideo.Models;

namespace CrypticVideo.Services;

// Shared by the editor and the isolated worker. All integers and IEEE float
// samples on the binary pipe are little-endian. One outstanding block per
// session, no vendor code or pipe waits on the device callback.
internal static class Vst3StreamingProtocol
{
    public const int Magic = 0x43563333; // CV33: indexed parameter deltas and per-block latency
    public const int ParametersCommand = -1;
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
    private readonly long _length;
    private long _processed, _emitted;
    private int _latency;
    private float _left, _right;
    private int _fade;
    private float _fromLeft, _fromRight;
    public long Remaining => _length - _emitted;
    public long Processed => _processed;
    public Vst3AdaptiveDelay(long length, int latency)
    {
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
        _length = length; Validate(latency); _latency = latency;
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
        const int bytes = Vst3StreamingProtocol.FrameBytes;
        var frames = block.Length / bytes;
        if (frames <= 0 || frames > Vst3StreamingProtocol.BlockFrames || block.Length % bytes != 0)
            throw new InvalidDataException("Invalid wet PCM block.");
        var start = _processed - latency;
        _processed += frames;
        var gap = Math.Min(Remaining, Math.Max(0, start - _emitted));
        if (gap > MaximumConcealment)
            throw new Vst3LatencyChangedException(_latency, latency);
        if (latency != _latency)
        {
            _fromLeft = _left; _fromRight = _right;
            _fade = MaximumConcealment;
            _latency = latency;
        }
        var skip = (int)Math.Clamp(_emitted - start, 0, frames);
        var count = (int)Math.Min(Remaining - gap, frames - skip);
        if (count + gap == 0) return Array.Empty<byte>();
        var output = new byte[checked((int)(count + gap) * bytes)];
        float Read(int frame, int channel)
        {
            var sample = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(
                block.AsSpan(frame * bytes + channel * 4, 4));
            return float.IsFinite(sample) ? sample : 0;
        }
        void Write(int frame, float left, float right)
        {
            _left = float.IsFinite(left) ? left : 0;
            _right = float.IsFinite(right) ? right : 0;
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(output.AsSpan(frame * bytes, 4), _left);
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(output.AsSpan(frame * bytes + 4, 4), _right);
        }
        var oldLeft = _left; var oldRight = _right;
        var nextLeft = count > 0 ? Read(skip, 0) : oldLeft;
        var nextRight = count > 0 ? Read(skip, 1) : oldRight;
        for (var i = 0; i < gap; i++)
        {
            var fraction = (i + 1f) / (gap + 1);
            Write(i, (float)((1d - fraction) * oldLeft + fraction * nextLeft),
                (float)((1d - fraction) * oldRight + fraction * nextRight));
        }
        if (gap > 0) _fade = 0;
        for (var i = 0; i < count; i++)
        {
            var left = Read(skip + i, 0); var right = Read(skip + i, 1);
            if (_fade > 0)
            {
                var gain = (MaximumConcealment - _fade + 1f) / MaximumConcealment;
                left = (float)((1d - gain) * _fromLeft + gain * left);
                right = (float)((1d - gain) * _fromRight + gain * right);
                _fade--;
            }
            Write((int)gap + i, left, right);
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
