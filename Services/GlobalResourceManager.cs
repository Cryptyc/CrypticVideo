using System.Diagnostics;

namespace CrypticVideo.Services;

/// <summary>Application-wide admission for finite helpers and managed jobs.
/// Interactive audio/playback never waits here. GPU admission precedes this
/// manager; a resource lease must not nest another scheduled resource lease.</summary>
internal sealed class GlobalResourceManager
{
    internal static GlobalResourceManager Shared { get; } =
        new(Math.Clamp(Environment.ProcessorCount / 2, 3, 8), 3, sampleHost: true);

    internal enum Priority { Visible, Normal, Low, Idle }
    internal readonly record struct Snapshot(int CpuInUse, int DiskInUse,
        int Waiting, int Active, int CpuLimit, int DiskLimit);
    internal sealed record Job(long Id, string Name, Priority Priority, int Cpu,
        int Disk, bool Active, bool Cancelling, double Seconds);
    private readonly object _gate = new();
    private readonly int _cpuLimit, _diskLimit;
    private readonly List<Request> _queue = new();
    private readonly Dictionary<long, Request> _running = new();
    private int _cpu, _disk, _nonVisibleCpu, _nonVisibleDisk;
    private int _effectiveCpu, _effectiveDisk;
    private long _nextId;
    private readonly Func<long> _timestamp;
    private readonly bool _sampleHost;
    private readonly Timer _wake;
    private long? _lastInteractive;
    private bool _pressure;
    private long? _lastHostSample;

    internal GlobalResourceManager(int cpuLimit, int diskLimit, Func<long>? timestamp = null,
        bool sampleHost = false)
    {
        if (cpuLimit < 3 || diskLimit < 3) throw new ArgumentOutOfRangeException(nameof(cpuLimit));
        _cpuLimit = _effectiveCpu = cpuLimit;
        _diskLimit = _effectiveDisk = diskLimit;
        _timestamp = timestamp ?? Stopwatch.GetTimestamp;
        _sampleHost = sampleHost;
        _wake = new Timer(static state => ((GlobalResourceManager)state!).OnWake(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private sealed class Request(long id, string name, Priority priority, int cpu, int disk,
        long enqueuedAt, CancellationTokenSource cancellation)
    {
        internal readonly long Id = id;
        internal readonly string Name = name;
        internal readonly Priority Priority = priority;
        internal readonly int Cpu = cpu, Disk = disk;
        internal readonly long EnqueuedAt = enqueuedAt;
        internal readonly CancellationTokenSource Cancellation = cancellation;
        internal readonly TaskCompletionSource<Lease> Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? CancelTask;
        internal CancellationTokenRegistration Registration;
        internal void DisposeCancellation()
        {
            Registration.Dispose();
            if (CancelTask is null) Cancellation.Dispose();
            else _ = FinishCancellationAsync(CancelTask, Cancellation);
        }
        private static async Task FinishCancellationAsync(Task task, CancellationTokenSource source)
        {
            try { await task.ConfigureAwait(false); }
            catch (Exception ex) { DiagnosticsLog.LogIgnored("Resource job cancellation", ex); }
            finally { source.Dispose(); }
        }
    }

    internal Snapshot GetSnapshot()
    {
        lock (_gate) return new(_cpu, _disk, _queue.Count, _running.Count,
            _effectiveCpu, _effectiveDisk);
    }

    internal IReadOnlyList<Job> GetJobs()
    {
        lock (_gate) return _running.Values.Select(r => View(r, true))
            .Concat(_queue.Select(r => View(r, false))).ToArray();
    }

    private Job View(Request r, bool active) => new(r.Id, r.Name, r.Priority,
        r.Cpu, r.Disk, active, r.Cancellation.IsCancellationRequested,
        Math.Max(0, Stopwatch.GetElapsedTime(r.EnqueuedAt, _timestamp()).TotalSeconds));

    internal bool Cancel(long id)
    {
        lock (_gate)
        {
            var r = _running.GetValueOrDefault(id) ?? _queue.FirstOrDefault(x => x.Id == id);
            if (r is null || r.Cancellation.IsCancellationRequested) return false;
            // Mark cancelled synchronously, but run user callbacks off the UI
            // and outside the scheduler lock.
            r.CancelTask = r.Cancellation.CancelAsync();
            DispatchLocked();
            return true;
        }
    }

    internal void ObserveInteractive()
    {
        lock (_gate)
        {
            _lastInteractive = _timestamp();
            if (_queue.Count != 0) ScheduleWakeLocked();
        }
    }

    // Host counters are sampled on the existing single-flight PDH worker.
    // Pressure never revokes a live lease or reduces the effective budget
    // below one heavy normal job plus one visible unit.
    internal void ApplyPressure(bool cpu, bool memory, bool disk)
    {
        lock (_gate)
        {
            UpdatePressureLocked(cpu, memory, disk);
            DispatchLocked();
        }
    }

    private void UpdatePressureLocked(bool cpu, bool memory, bool disk)
    {
        _pressure = cpu || memory || disk;
        _effectiveCpu = cpu || memory ? 3 : _cpuLimit;
        _effectiveDisk = disk || memory ? 2 : _diskLimit;
    }

    private void OnWake()
    {
        var host = HostLoad.Unknown;
        bool memory = false;
        if (_sampleHost)
        {
            try
            {
                PreviewHostCounters.Request();
                host = PreviewHostCounters.Current;
                memory = AdaptivePreviewPolicy.HighMemoryPressure();
            }
            catch (Exception ex) { DiagnosticsLog.LogIgnored("Resource pressure sampling", ex); }
        }
        lock (_gate)
        {
            if (_sampleHost)
            {
                _lastHostSample = _timestamp();
                UpdatePressureLocked(host.CpuPercent >= 85, memory,
                    host.DiskBusyPercent >= 85 && host.DiskLatencyMs >= 15);
            }
            DispatchLocked();
        }
    }

    private bool InteractiveLocked() => _lastInteractive is long stamp &&
        Stopwatch.GetElapsedTime(stamp, _timestamp()) < TimeSpan.FromMilliseconds(750);

    private bool FitsLocked(Request r)
    {
        if (r.Priority >= Priority.Low && (InteractiveLocked() || _pressure)) return false;
        if (r.Priority == Priority.Idle && _running.Count != 0) return false;
        // Allow a previously valid larger normal request to run alone even
        // during pressure; otherwise a shrink could permanently strand it.
        var cpuCap = r.Priority == Priority.Visible ? _cpuLimit : Math.Max(_effectiveCpu, r.Cpu + 1);
        var diskCap = r.Priority == Priority.Visible ? _diskLimit : Math.Max(_effectiveDisk, r.Disk + 1);
        if (_cpu + r.Cpu > cpuCap || _disk + r.Disk > diskCap) return false;
        return r.Priority == Priority.Visible ||
            (_nonVisibleCpu + r.Cpu <= cpuCap - 1 && _nonVisibleDisk + r.Disk <= diskCap - 1);
    }

    internal async Task<Lease> AcquireAsync(Priority priority, int cpu, int disk,
        CancellationToken token, string name = "Managed workload")
    {
        if (!Enum.IsDefined(priority)) throw new ArgumentOutOfRangeException(nameof(priority));
        var reserve = priority == Priority.Visible ? 0 : 1;
        if (cpu < 1 || cpu > _cpuLimit - reserve) throw new ArgumentOutOfRangeException(nameof(cpu));
        if (disk < 1 || disk > _diskLimit - reserve) throw new ArgumentOutOfRangeException(nameof(disk));
        token.ThrowIfCancellationRequested();
        var source = CancellationTokenSource.CreateLinkedTokenSource(token);
        var r = new Request(Interlocked.Increment(ref _nextId), name, priority, cpu, disk,
            _timestamp(), source);
        // Register before queueing. If already cancelled, DispatchLocked
        // observes the token and completes the request without admitting it.
        r.Registration = source.Token.Register(() =>
        {
            lock (_gate) DispatchLocked();
        });
        if (_sampleHost) PreviewHostCounters.Request();
        lock (_gate)
        {
            _queue.Add(r);
            DispatchLocked();
        }
        try { return await r.Completion.Task.ConfigureAwait(false); }
        catch { r.DisposeCancellation(); throw; }
    }

    private void DispatchLocked()
    {
        for (int i = _queue.Count - 1; i >= 0; i--)
        {
            var r = _queue[i];
            if (!r.Cancellation.IsCancellationRequested) continue;
            _queue.RemoveAt(i);
            r.Completion.TrySetCanceled(r.Cancellation.Token);
        }
        while (_queue.Count != 0)
        {
            var normal = _nonVisibleCpu == 0
                ? _queue.FirstOrDefault(r => r.Priority == Priority.Normal) : null;
            var first = normal is not null &&
                Stopwatch.GetElapsedTime(normal.EnqueuedAt, _timestamp()) >= TimeSpan.FromSeconds(2)
                ? normal : _queue.OrderBy(r => r.Priority).First();
            if (!FitsLocked(first)) break;
            _queue.Remove(first);
            _cpu += first.Cpu; _disk += first.Disk;
            if (first.Priority != Priority.Visible)
            { _nonVisibleCpu += first.Cpu; _nonVisibleDisk += first.Disk; }
            _running.Add(first.Id, first);
            first.Completion.TrySetResult(new Lease(this, first.Id, first.Cancellation.Token));
        }
        ScheduleWakeLocked();
    }

    // One timer per manager, not a polling task per waiter. Only deadlines
    // and host-pressure refresh need a wake; release/enqueue/cancel dispatch
    // synchronously and complete only the admitted/cancelled requests.
    private void ScheduleWakeLocked()
    {
        if (_queue.Count == 0 && (!_sampleHost || _running.Count == 0))
        { _wake.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); return; }
        // Do not slide the host deadline forward with each scrub event.
        if (_sampleHost) _lastHostSample ??= _timestamp();
        double ms = _sampleHost && _lastHostSample is long sampled
            ? Math.Max(1, 2000 - Stopwatch.GetElapsedTime(sampled, _timestamp()).TotalMilliseconds)
            : double.PositiveInfinity;
        if (_lastInteractive is long stamp && _queue.Any(r => r.Priority >= Priority.Low))
        {
            var remaining = 750 - Stopwatch.GetElapsedTime(stamp, _timestamp()).TotalMilliseconds;
            if (remaining > 0) ms = Math.Min(ms, remaining);
        }
        if (_nonVisibleCpu == 0 && _queue.FirstOrDefault(r => r.Priority == Priority.Normal) is { } normal)
        {
            var remaining = 2000 - Stopwatch.GetElapsedTime(normal.EnqueuedAt, _timestamp()).TotalMilliseconds;
            if (remaining > 0) ms = Math.Min(ms, remaining);
        }
        _wake.Change(double.IsFinite(ms) ? TimeSpan.FromMilliseconds(Math.Max(1, ms)) :
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private void Release(long id)
    {
        Request? r;
        lock (_gate)
        {
            if (!_running.Remove(id, out r)) return;
            _cpu -= r.Cpu; _disk -= r.Disk;
            if (r.Priority != Priority.Visible)
            { _nonVisibleCpu -= r.Cpu; _nonVisibleDisk -= r.Disk; }
            DispatchLocked();
        }
        r.DisposeCancellation();
    }

    internal sealed class Lease : IDisposable
    {
        private GlobalResourceManager? _owner;
        private readonly long _id;
        internal CancellationToken Token { get; }
        internal Lease(GlobalResourceManager owner, long id, CancellationToken token)
        { _owner = owner; _id = id; Token = token; }
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(_id);
    }
}
