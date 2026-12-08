using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CrypticVideo.Services;

/// <summary>Conservative attribution, not proof of causation. Input wait
/// includes FFmpeg demux/seek and filesystem caching. PDH is system-wide;
/// without corroborating counters the reason remains unclassified.</summary>
internal enum PreviewBottleneck
{
    Unknown, Healthy, GpuMemory, GpuExecution, Cpu, Storage, InputWait,
    DecodeOrScheduling
}

internal sealed record HostLoad(double? CpuPercent, double? DiskBusyPercent,
    double? DiskLatencyMs, long Timestamp)
{
    internal static readonly HostLoad Unknown = new(null, null, null, 0);
    internal bool IsFresh => Timestamp != 0 &&
        Stopwatch.GetElapsedTime(Timestamp) < TimeSpan.FromSeconds(5);
}

internal static class PreviewBottleneckPolicy
{
    private static bool AtLeast(double? value, double threshold) =>
        value is { } v && double.IsFinite(v) && v >= threshold;

    internal static PreviewBottleneck Classify(double wallMs, double frameBudgetMs,
        double? gpuMs, double? inputWaitMs, bool memoryPressure, HostLoad host,
        bool transportSlow = false, bool nativeFrame = false)
    {
        if (memoryPressure) return PreviewBottleneck.GpuMemory;
        if (!double.IsFinite(frameBudgetMs) || frameBudgetMs <= 0)
            return PreviewBottleneck.Unknown;
        if (!transportSlow && (!double.IsFinite(wallMs) || wallMs < 0))
            return PreviewBottleneck.Unknown;
        if (!transportSlow && wallMs < frameBudgetMs * 1.15)
            return PreviewBottleneck.Healthy;
        if (AtLeast(gpuMs, frameBudgetMs * .85))
            return PreviewBottleneck.GpuExecution;
        bool nativeInputEvidence = AtLeast(inputWaitMs, frameBudgetMs * .45);
        bool diskPressure = AtLeast(host.DiskBusyPercent, 85) &&
            AtLeast(host.DiskLatencyMs, 15);
        bool cpuPressure = AtLeast(host.CpuPercent, 85);
        // Software transport pressure has no per-source demux measurement;
        // its CPU/disk diagnoses are explicitly correlations only.
        if (diskPressure && (nativeInputEvidence || transportSlow && !nativeFrame && inputWaitMs is null)
            && !cpuPressure) return PreviewBottleneck.Storage;
        if (cpuPressure && !diskPressure && !nativeInputEvidence)
            return PreviewBottleneck.Cpu;
        if (nativeInputEvidence && !cpuPressure && !diskPressure)
            return PreviewBottleneck.InputWait;
        return PreviewBottleneck.DecodeOrScheduling;
    }

    internal static string Describe(PreviewBottleneck cause) => cause switch
    {
        PreviewBottleneck.Healthy => "Within frame budget",
        PreviewBottleneck.GpuMemory => "GPU memory pressure",
        PreviewBottleneck.GpuExecution => "GPU execution pressure",
        PreviewBottleneck.Cpu => "Suspected CPU contention",
        PreviewBottleneck.Storage => "Suspected storage contention",
        PreviewBottleneck.InputWait => "Demux / input wait (storage unconfirmed)",
        PreviewBottleneck.DecodeOrScheduling => "Decode, scheduling or mixed pressure",
        _ => "Not measured"
    };
}

/// <summary>Demand-driven, single-flight Windows host sampling. Never
/// performs PDH calls on the UI/render threads; stale results are unknown.
/// No persistent counter handles and no background work when not requested.</summary>
internal static class PreviewHostCounters
{
    private static readonly object Gate = new();
    private static HostLoad _last = HostLoad.Unknown;
    private static long _requestedAt;
    private static bool _sampling;
    private static PreviewBottleneck _cause;
    private static long _causeAt;
    internal static HostLoad Current
    {
        get
        {
            lock (Gate) return _last.IsFresh ? _last : HostLoad.Unknown;
        }
    }

    internal static void Request()
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (Gate)
        {
            if (_sampling || _requestedAt != 0 &&
                Stopwatch.GetElapsedTime(_requestedAt) < TimeSpan.FromSeconds(2)) return;
            _sampling = true;
            _requestedAt = Stopwatch.GetTimestamp();
        }
        _ = Task.Run(() =>
        {
            var sample = HostLoad.Unknown;
            try { sample = Read(); }
            catch (Exception ex) { DiagnosticsLog.LogIgnored("Host workload counters", ex); }
            finally
            {
                lock (Gate)
                {
                    _last = sample;
                    _sampling = false;
                }
            }
        });
    }

    internal static void Publish(PreviewBottleneck cause)
    {
        lock (Gate)
        {
            _cause = cause;
            _causeAt = Stopwatch.GetTimestamp();
        }
    }

    internal static string Description
    {
        get
        {
            lock (Gate)
            {
                var cause = _causeAt != 0 &&
                    Stopwatch.GetElapsedTime(_causeAt) < TimeSpan.FromSeconds(3)
                    ? _cause : PreviewBottleneck.Unknown;
                var host = _last.IsFresh ? _last : HostLoad.Unknown;
                static string F(double? n, string suffix) =>
                    n is { } value ? $"{value:0.0}{suffix}" : "N/A";
                return $"{PreviewBottleneckPolicy.Describe(cause)} · host CPU {F(host.CpuPercent, "%")}" +
                    $" · disk busy {F(host.DiskBusyPercent, "%")} · disk transfer latency {F(host.DiskLatencyMs, " ms")}";
            }
        }
    }

    private const uint FormatDouble = 0x200;
    [StructLayout(LayoutKind.Explicit)]
    private struct Formatted
    {
        [FieldOffset(0)] public uint Status;
        [FieldOffset(8)] public double Value;
    }
    [DllImport("pdh.dll", EntryPoint = "PdhOpenQueryW", CharSet = CharSet.Unicode)]
    private static extern uint Open(string? source, IntPtr data, out IntPtr query);
    [DllImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", CharSet = CharSet.Unicode)]
    private static extern uint Add(IntPtr query, string path, IntPtr data, out IntPtr counter);
    [DllImport("pdh.dll", EntryPoint = "PdhCollectQueryData")]
    private static extern uint Collect(IntPtr query);
    [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterValue")]
    private static extern uint Value(IntPtr counter, uint format, out uint type, out Formatted value);
    [DllImport("pdh.dll", EntryPoint = "PdhCloseQuery")]
    private static extern uint Close(IntPtr query);

    private static HostLoad Read()
    {
        if (Open(null, IntPtr.Zero, out var query) != 0 || query == IntPtr.Zero)
            return HostLoad.Unknown;
        try
        {
            IntPtr Counter(string path) =>
                Add(query, path, IntPtr.Zero, out var counter) == 0 ? counter : IntPtr.Zero;
            var cpu = Counter(@"\Processor(_Total)\% Processor Time");
            var idle = Counter(@"\PhysicalDisk(_Total)\% Idle Time");
            var latency = Counter(@"\PhysicalDisk(_Total)\Avg. Disk sec/Transfer");
            if (Collect(query) != 0) return HostLoad.Unknown;
            Thread.Sleep(250);
            if (Collect(query) != 0) return HostLoad.Unknown;
            static double? ReadValue(IntPtr counter) =>
                counter != IntPtr.Zero &&
                Value(counter, FormatDouble, out _, out var result) == 0 &&
                result.Status is 0 or 1 && double.IsFinite(result.Value) &&
                result.Value >= 0 ? result.Value : null;
            var idlePercent = ReadValue(idle);
            return new HostLoad(ReadValue(cpu), idlePercent is { } i ?
                Math.Clamp(100 - i, 0, 100) : null,
                ReadValue(latency) * 1000, Stopwatch.GetTimestamp());
        }
        finally { Close(query); }
    }
}
