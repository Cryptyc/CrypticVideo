using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace CrypticVideo.Services;

/// <summary>
/// Phase 0 renderer measurements. Disabled unless diagnostics are visible.
/// Samples are bounded, never retain media frames, and use Stopwatch ticks
/// rather than presentation timestamps. "GPU execution ms" is intentionally
/// not inferred from GPU-assisted FFmpeg wall times.
/// </summary>
internal static class RendererProfiler
{
    internal const int SampleLimit = 512;
    private static int _enabled;
    private static readonly ConcurrentDictionary<string, Stage> Stages = new();
    private sealed record TrackedProcess(Process Handle, long CpuBaselineTicks);
    private static readonly ConcurrentDictionary<int, TrackedProcess> Children = new();
    private static readonly Process Editor = Process.GetCurrentProcess();
    private static readonly object CpuGate = new();
    private static TimeSpan _previousCpu = Editor.TotalProcessorTime;
    private static long _previousStamp = Stopwatch.GetTimestamp();
    private static double? _editorCpuPercent;
    private static double? _childCpuPercent;
    private static long _previousChildCpuTicks;
    private static long _previousChildStamp = Stopwatch.GetTimestamp();
    private static long _ffmpegCpuTicks;
    private static long _ffmpegPeakBytes;
    private static int _childStarts;
    private static long _cacheHit, _cacheMiss, _fallback;
    private static string _backend = "Unknown";
    private static int _generation = -1;
    private static int _presented, _dropped;
    private static double _maxLatenessMs;

    private sealed class Stage
    {
        private readonly Queue<double> _samples = new();
        private readonly object _gate = new();
        private long _total;
        private double _sum;
        public void Observe(double ms)
        {
            if (!double.IsFinite(ms) || ms < 0) return;
            lock (_gate)
            {
                if (_samples.Count == SampleLimit) _samples.Dequeue();
                _samples.Enqueue(ms);
                _total++;
                _sum += ms;
            }
        }
        public StageSummary Snapshot(string name)
        {
            lock (_gate)
            {
                var sorted = _samples.OrderBy(x => x).ToArray();
                double Percentile(double q)
                {
                    if (sorted.Length == 0) return 0;
                    return sorted[(int)Math.Clamp(Math.Ceiling(sorted.Length * q) - 1, 0,
                        sorted.Length - 1)];
                }
                return new StageSummary(name, _total, sorted.Length,
                    _total == 0 ? 0 : _sum / _total,
                    Percentile(.5), Percentile(.95), Percentile(.99));
            }
        }
    }

    internal sealed record StageSummary(string Stage, long TotalSamples,
        int RetainedSamples, double MeanMs, double P50Ms, double P95Ms,
        double P99Ms);

    internal sealed record Snapshot(
        DateTimeOffset TimestampUtc,
        IReadOnlyList<StageSummary> Stages,
        string Backend,
        double? EditorCpuPercent,
        double? ChildCpuPercent,
        long EditorWorkingSetBytes,
        long ChildrenWorkingSetBytes,
        long PeakChildWorkingSetBytes,
        double CumulativeChildCpuSeconds,
        int ProcessLaunches,
        int PlaybackPresented, int PlaybackDropped, double PlaybackMaxLatenessMs,
        long CacheHits, long CacheMisses, long HardwareFallbacks,
        double? GpuEngineActivityPercent,
        long? GpuDedicatedMemoryBytes,
        string GpuCoverage)
    {
        public string GpuKernelTime
        {
            get
            {
                var stage = Stages.FirstOrDefault(x =>
                    x.Stage == "Native D3D11 timestamp execution ms");
                return stage is null ? "N/A — no native timestamp samples" :
                    $"{stage.MeanMs:0.00} ms mean (native compositor only)";
            }
        }
    }

    internal readonly struct Measurement : IDisposable
    {
        private readonly string? _stage;
        private readonly long _start;
        public Measurement(string stage)
        {
            _stage = Enabled ? stage : null;
            _start = _stage is null ? 0 : Stopwatch.GetTimestamp();
        }
        public void Dispose()
        {
            if (_stage is not null)
                Observe(_stage, Stopwatch.GetElapsedTime(_start).TotalMilliseconds);
        }
    }

    public static bool Enabled => Volatile.Read(ref _enabled) == 1;
    public static Measurement Measure(string name) => new(name);

    public static void Observe(string name, double ms)
    {
        if (!Enabled) return;
        Stages.GetOrAdd(name, static _ => new Stage()).Observe(ms);
    }

    public static void SetBackend(string name)
    {
        if (Enabled) Volatile.Write(ref _backend, name);
    }
    public static void CacheHit() { if (Enabled) Interlocked.Increment(ref _cacheHit); }
    public static void CacheMiss() { if (Enabled) Interlocked.Increment(ref _cacheMiss); }
    public static void Fallback() { if (Enabled) Interlocked.Increment(ref _fallback); }

    public static void ObservePlayback(int generation, PreviewPlaybackTelemetry sample)
    {
        if (!Enabled) return;
        if (Interlocked.CompareExchange(ref _generation, generation, generation) != generation)
        {
            Interlocked.Exchange(ref _generation, generation);
            Volatile.Write(ref _presented, 0);
            Volatile.Write(ref _dropped, 0);
        }
        Volatile.Write(ref _presented, sample.Presented);
        Volatile.Write(ref _dropped, sample.Dropped);
        Volatile.Write(ref _maxLatenessMs, sample.MaximumLatenessMs);
    }

    public static void Start()
    {
        Clear();
        Volatile.Write(ref _enabled, 1);
    }
    public static void Stop()
    {
        Volatile.Write(ref _enabled, 0);
        Children.Clear();
    }
    public static void Clear()
    {
        Stages.Clear();
        Interlocked.Exchange(ref _ffmpegCpuTicks, 0);
        Interlocked.Exchange(ref _ffmpegPeakBytes, 0);
        Interlocked.Exchange(ref _childStarts, 0);
        Interlocked.Exchange(ref _cacheHit, 0);
        Interlocked.Exchange(ref _cacheMiss, 0);
        Interlocked.Exchange(ref _fallback, 0);
        // Reset baselines for FFmpeg helpers that remain active during a
        // manual reset; report CPU time since reset, not process creation.
        foreach (var pair in Children.ToArray())
        {
            var updated = pair.Value with
            {
                CpuBaselineTicks = SafeCpu(pair.Value.Handle).Ticks
            };
            Children.TryUpdate(pair.Key, updated, pair.Value);
        }
        Interlocked.Exchange(ref _generation, -1);
        Volatile.Write(ref _presented, 0);
        Volatile.Write(ref _dropped, 0);
        Volatile.Write(ref _maxLatenessMs, 0);
        Volatile.Write(ref _backend, "Unknown");
        Interlocked.Exchange(ref _previousChildCpuTicks, 0);
        Interlocked.Exchange(ref _previousChildStamp, Stopwatch.GetTimestamp());
        _childCpuPercent = null;
        lock (CpuGate)
        {
            _previousCpu = SafeCpu(Editor);
            _previousStamp = Stopwatch.GetTimestamp();
            _editorCpuPercent = null;
        }
    }

    public static void Register(Process process)
    {
        if (!Enabled) return;
        try
        {
            // ChildProcess also launches ffprobe, transcription, etc. Only
            // attribute actual FFmpeg renderer processes to this profiler.
            if (!Path.GetFileNameWithoutExtension(process.StartInfo.FileName)
                .Equals("ffmpeg", StringComparison.OrdinalIgnoreCase)) return;
            if (Children.TryAdd(process.Id,
                new TrackedProcess(process, SafeCpu(process).Ticks)))
                Interlocked.Increment(ref _childStarts);
        }
        catch (InvalidOperationException) { }
    }

    public static void Finished(Process? process)
    {
        if (process is null || !Enabled) return;
        try
        {
            // Dispose(), the playback worker and snapshot expiry can all
            // observe the same process. Attribute its total CPU only once.
            if (!Children.TryRemove(process.Id, out var tracked)) return;
            Interlocked.Add(ref _ffmpegCpuTicks, Math.Max(0,
                SafeCpu(process).Ticks - tracked.CpuBaselineTicks));
            Max(ref _ffmpegPeakBytes, SafePeak(process));
        }
        catch (InvalidOperationException) { }
    }

    private static void Max(ref long location, long value)
    {
        long previous;
        do
        {
            previous = Interlocked.Read(ref location);
            if (previous >= value) return;
        } while (Interlocked.CompareExchange(ref location, value, previous) != previous);
    }

    private static TimeSpan SafeCpu(Process process)
    {
        try { return process.TotalProcessorTime; }
        catch (Exception ex) when (ex is InvalidOperationException or
            System.ComponentModel.Win32Exception or ObjectDisposedException) { return TimeSpan.Zero; }
    }
    private static long SafePeak(Process process)
    {
        try { return process.PeakWorkingSet64; }
        catch (Exception ex) when (ex is InvalidOperationException or
            System.ComponentModel.Win32Exception or ObjectDisposedException) { return 0; }
    }
    private static long SafeWorkingSet(Process process)
    {
        try { return process.WorkingSet64; }
        catch (Exception ex) when (ex is InvalidOperationException or
            System.ComponentModel.Win32Exception or ObjectDisposedException) { return 0; }
    }

    public static Snapshot Capture(double? gpuActivity = null,
        long? gpuDedicatedBytes = null, string gpuCoverage = "Not sampled")
    {
        var currentStamp = Stopwatch.GetTimestamp();
        var cpu = SafeCpu(Editor);
        double? cpuPercent;
        lock (CpuGate)
        {
            var elapsed = Stopwatch.GetElapsedTime(_previousStamp, currentStamp).TotalSeconds;
            if (elapsed >= .05)
            {
                _editorCpuPercent = Math.Max(0,
                    (cpu - _previousCpu).TotalSeconds / elapsed /
                    Math.Max(1, Environment.ProcessorCount) * 100);
                _previousCpu = cpu;
                _previousStamp = currentStamp;
            }
            cpuPercent = _editorCpuPercent;
        }
        long runningCpu = 0;
        long working = 0;
        foreach (var pair in Children.ToArray())
        {
            var process = pair.Value.Handle;
            try
            {
                if (process.HasExited)
                {
                    Finished(process);
                    continue;
                }
                working += SafeWorkingSet(process);
                Max(ref _ffmpegPeakBytes, SafePeak(process));
                runningCpu += Math.Max(0,
                    SafeCpu(process).Ticks - pair.Value.CpuBaselineTicks);
            }
            catch (Exception ex) when (ex is InvalidOperationException or
                System.ComponentModel.Win32Exception or ObjectDisposedException)
            {
                Children.TryRemove(pair.Key, out _);
            }
        }
        // Finished() may have accounted for an exited process during the
        // loop. Read the cumulative total AFTER scanning to avoid omitting
        // its last CPU slice from the snapshot.
        var childCpu = Interlocked.Read(ref _ffmpegCpuTicks) + runningCpu;
        double? childPercent;
        lock (CpuGate)
        {
            var elapsed = Stopwatch.GetElapsedTime(_previousChildStamp,
                currentStamp).TotalSeconds;
            if (elapsed >= .05)
            {
                var ticks = childCpu;
                var delta = Math.Max(0, ticks - _previousChildCpuTicks);
                _childCpuPercent = delta / (double)TimeSpan.TicksPerSecond /
                    elapsed / Math.Max(1, Environment.ProcessorCount) * 100;
                _previousChildCpuTicks = ticks;
                _previousChildStamp = currentStamp;
            }
            childPercent = _childCpuPercent;
        }
        return new Snapshot(DateTimeOffset.UtcNow,
            Stages.OrderBy(x => x.Key).Select(x => x.Value.Snapshot(x.Key)).ToArray(),
            Volatile.Read(ref _backend), cpuPercent, childPercent,
            SafeWorkingSet(Editor), working, Interlocked.Read(ref _ffmpegPeakBytes),
            TimeSpan.FromTicks(childCpu).TotalSeconds,
            Volatile.Read(ref _childStarts),
            Volatile.Read(ref _presented), Volatile.Read(ref _dropped),
            Volatile.Read(ref _maxLatenessMs),
            Volatile.Read(ref _cacheHit),
            Volatile.Read(ref _cacheMiss), Volatile.Read(ref _fallback),
            gpuActivity, gpuDedicatedBytes, gpuCoverage);
    }

    public static int[] TrackedProcessIds()
    {
        var ids = new List<int> { Environment.ProcessId };
        foreach (var id in Children.Keys) ids.Add(id);
        return ids.ToArray();
    }
}

/// <summary>
/// Optional Windows PDH engine counters for the editor and tracked FFmpeg
/// children. Counters can be unavailable on virtual/remote desktops and
/// some drivers. Values are NOT GPU command-buffer execution durations.
/// A separate query is deliberately short-lived and sampled off the UI
/// thread to avoid leaking counters across FFmpeg process restarts.
/// </summary>
internal static class WindowsGpuCounters
{
    internal sealed record Sample(double? EngineActivity, long? DedicatedBytes,
        string Coverage);

    private const uint PdhMoreData = 0x800007D2;
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhFmtLarge = 0x00000400;
    private const int MaxCounters = 128;

    [StructLayout(LayoutKind.Explicit)]
    private struct FormattedValue
    {
        [FieldOffset(0)] public uint Status;
        [FieldOffset(8)] public double Double;
        [FieldOffset(8)] public long Large;
    }

    [DllImport("pdh.dll", EntryPoint = "PdhOpenQueryW", CharSet = CharSet.Unicode)]
    private static extern uint OpenQuery(string? source, IntPtr userData,
        out IntPtr query);
    [DllImport("pdh.dll", EntryPoint = "PdhCloseQuery")]
    private static extern uint CloseQuery(IntPtr query);
    [DllImport("pdh.dll", EntryPoint = "PdhExpandWildCardPathW", CharSet = CharSet.Unicode)]
    private static extern uint ExpandPath(string? source, string path,
        [Out] char[]? expanded, ref uint size, uint flags);
    [DllImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", CharSet = CharSet.Unicode)]
    private static extern uint AddEnglishCounter(IntPtr query, string path,
        IntPtr userData, out IntPtr counter);
    [DllImport("pdh.dll", EntryPoint = "PdhCollectQueryData")]
    private static extern uint Collect(IntPtr query);
    [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterValue")]
    private static extern uint GetValue(IntPtr counter, uint format,
        out uint type, out FormattedValue value);

    private static string[] Paths(string path, HashSet<int> pids)
    {
        uint size = 0;
        var status = ExpandPath(null, path, null, ref size, 0);
        if (status != PdhMoreData || size == 0 || size > 131072)
            return Array.Empty<string>();
        // PDH returns MULTI_SZ. StringBuilder marshaling would truncate at
        // the first NUL and miss all but the first engine. Use a raw buffer.
        var buffer = new char[(int)size];
        status = ExpandPath(null, path, buffer, ref size, 0);
        if (status != 0) return Array.Empty<string>();
        return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(p =>
            {
                var match = Regex.Match(p, @"pid_(\d+)_",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                return match.Success && int.TryParse(match.Groups[1].Value, out var id)
                    && pids.Contains(id);
            })
            .Take(MaxCounters).ToArray();
    }

    public static Sample Read(IReadOnlyCollection<int> processIds)
    {
        if (!OperatingSystem.IsWindows())
            return new(null, null, "Windows GPU counters unavailable on this OS");
        IntPtr query = IntPtr.Zero;
        try
        {
            if (OpenQuery(null, IntPtr.Zero, out query) != 0 || query == IntPtr.Zero)
                return new(null, null, "Windows GPU performance counters unavailable");
            var pids = processIds.ToHashSet();
            var engine = new List<IntPtr>();
            var memory = new List<IntPtr>();
            foreach (var path in Paths(@"\GPU Engine(*)\Utilization Percentage", pids))
                if (AddEnglishCounter(query, path, IntPtr.Zero, out var counter) == 0)
                    engine.Add(counter);
            foreach (var path in Paths(@"\GPU Process Memory(*)\Dedicated Usage", pids))
                if (AddEnglishCounter(query, path, IntPtr.Zero, out var counter) == 0)
                    memory.Add(counter);
            if (engine.Count == 0 && memory.Count == 0)
                return new(null, null, "No matching GPU engine/process-memory counters");
            if (Collect(query) != 0)
                return new(null, null, "GPU counter collection failed");
            // Engine utilisation is rate-based and requires two samples.
            Thread.Sleep(100);
            if (Collect(query) != 0)
                return new(null, null, "GPU counter collection failed");
            double activity = 0;
            var active = 0;
            foreach (var counter in engine)
                if (GetValue(counter, PdhFmtDouble, out _, out var value) == 0 &&
                    (value.Status is 0 or 1) && double.IsFinite(value.Double))
                {
                    activity += Math.Max(0, value.Double);
                    active++;
                }
            long dedicated = 0;
            var measured = 0;
            foreach (var counter in memory)
                if (GetValue(counter, PdhFmtLarge, out _, out var value) == 0 &&
                    (value.Status is 0 or 1) && value.Large >= 0)
                {
                    dedicated += value.Large;
                    measured++;
                }
            return new(active == 0 ? null : activity,
                measured == 0 ? null : dedicated,
                "Per-process GPU engines summed across editor/FFmpeg; " +
                "may exceed 100%; dedicated memory is process-attributed");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException
            or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new(null, null, "GPU counters unavailable: " + ex.GetType().Name);
        }
        finally
        {
            if (query != IntPtr.Zero) CloseQuery(query);
        }
    }
}
