namespace CrypticVideo.Services;

// Shared by the editor and the isolated worker. All integers and IEEE float
// samples on the binary pipe are little-endian. One outstanding block per
// session, no vendor code or pipe waits on the device callback.
internal static class Vst3StreamingProtocol
{
    public const int Magic = 0x43563332; // CV32
    public const int ParametersCommand = -1;
    public const int LatencyChangedResponse = -2;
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
