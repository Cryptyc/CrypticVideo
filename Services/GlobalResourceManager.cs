using System.Diagnostics;

namespace CrypticVideo.Services;

/// <summary>
/// Application-wide admission for finite helper processes. Audio and interactive
/// playback/still decoders deliberately bypass this queue: they must never wait
/// behind an export or an analysis. GPU-specific exclusion remains owned by
/// GpuWorkloadAdmission; acquire GPU admission before a resource lease.
/// </summary>
internal sealed class GlobalResourceManager
{
    internal static GlobalResourceManager Shared { get; } =
        new(Math.Clamp(Environment.ProcessorCount / 2, 3, 8), 3);

    internal enum Priority { Visible, Normal, Low, Idle }
    internal readonly record struct Snapshot(int CpuInUse, int DiskInUse,
        int Waiting, int Active, int CpuLimit, int DiskLimit);

    private readonly object _gate = new();
    private readonly int _cpuLimit, _diskLimit;
    private readonly List<Request> _queue = new();
    private int _cpu, _disk, _active, _nonVisibleCpu, _nonVisibleDisk;
    private readonly Func<long> _timestamp;
    private long? _lastInteractive;
    private TaskCompletionSource _changed = NewSignal();

    private sealed record Request(Priority Priority, int Cpu, int Disk, long EnqueuedAt);
    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal GlobalResourceManager(int cpuLimit, int diskLimit, Func<long>? timestamp = null)
    {
        if (cpuLimit < 3 || diskLimit < 3)
            throw new ArgumentOutOfRangeException(nameof(cpuLimit));
        _cpuLimit = cpuLimit;
        _diskLimit = diskLimit;
        _timestamp = timestamp ?? Stopwatch.GetTimestamp;
    }

    internal Snapshot GetSnapshot()
    {
        lock (_gate) return new(_cpu, _disk, _queue.Count, _active, _cpuLimit, _diskLimit);
    }

    internal void ObserveInteractive()
    {
        lock (_gate) _lastInteractive = _timestamp();
    }

    private void SignalLocked()
    {
        var previous = _changed;
        _changed = NewSignal();
        previous.TrySetResult();
    }

    private bool InteractiveLocked() => _lastInteractive is long stamp &&
        Stopwatch.GetElapsedTime(stamp, _timestamp()) < TimeSpan.FromMilliseconds(750);

    private bool FitsLocked(Request request)
    {
        var background = request.Priority >= Priority.Low;
        if (background && InteractiveLocked()) return false;
        // All non-visible work, including long exports and analyses, leaves
        // one admission unit available for visible decoders and probes.
        if (request.Priority == Priority.Idle && _active != 0) return false;
        if (_cpu + request.Cpu > _cpuLimit || _disk + request.Disk > _diskLimit)
            return false;
        return request.Priority == Priority.Visible ||
            (_nonVisibleCpu + request.Cpu <= _cpuLimit - 1 &&
             _nonVisibleDisk + request.Disk <= _diskLimit - 1);
    }

    internal async Task<Lease> AcquireAsync(Priority priority, int cpu, int disk,
        CancellationToken token)
    {
        if (!Enum.IsDefined(priority)) throw new ArgumentOutOfRangeException(nameof(priority));
        var reserve = priority == Priority.Visible ? 0 : 1;
        if (cpu < 1 || cpu > _cpuLimit - reserve)
            throw new ArgumentOutOfRangeException(nameof(cpu));
        if (disk < 1 || disk > _diskLimit - reserve)
            throw new ArgumentOutOfRangeException(nameof(disk));
        token.ThrowIfCancellationRequested();
        var request = new Request(priority, cpu, disk, _timestamp());
        lock (_gate) { _queue.Add(request); SignalLocked(); }
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                Task changed;
                lock (_gate)
                {
                    // Stable priority/FIFO by default. When normal work has
                    // waited two seconds behind only visible work, let the
                    // existing visible decoders finish instead of admitting
                    // an endless stream of new ones. The normal job itself
                    // leaves the visible reserve free once admitted.
                    var oldestNormal = _nonVisibleCpu == 0
                        ? _queue.FirstOrDefault(r => r.Priority == Priority.Normal) : null;
                    var first = oldestNormal is not null &&
                        Stopwatch.GetElapsedTime(oldestNormal.EnqueuedAt, _timestamp()) >=
                            TimeSpan.FromSeconds(2)
                        ? oldestNormal : _queue.OrderBy(r => r.Priority).First();
                    if (ReferenceEquals(first, request) && FitsLocked(request))
                    {
                        token.ThrowIfCancellationRequested();
                        _cpu += cpu;
                        _disk += disk;
                        _active++;
                        if (priority != Priority.Visible)
                        {
                            _nonVisibleCpu += cpu;
                            _nonVisibleDisk += disk;
                        }
                        _queue.RemoveAll(r => ReferenceEquals(r, request));
                        SignalLocked();
                        return new Lease(this, priority, cpu, disk);
                    }
                    changed = _changed.Task;
                }
                // The timed wake also covers expiry of the interaction window.
                try { await changed.WaitAsync(TimeSpan.FromMilliseconds(100), token)
                    .ConfigureAwait(false); }
                catch (TimeoutException) { }
            }
        }
        finally
        {
            lock (_gate)
            {
                if (_queue.RemoveAll(r => ReferenceEquals(r, request)) != 0)
                    SignalLocked();
            }
        }
    }

    private void Release(Priority priority, int cpu, int disk)
    {
        lock (_gate)
        {
            _cpu -= cpu;
            _disk -= disk;
            _active--;
            if (priority != Priority.Visible)
            {
                _nonVisibleCpu -= cpu;
                _nonVisibleDisk -= disk;
            }
            SignalLocked();
        }
    }

    internal sealed class Lease : IDisposable
    {
        private GlobalResourceManager? _owner;
        private readonly int _cpu, _disk;
        private readonly Priority _priority;
        internal Lease(GlobalResourceManager owner, Priority priority, int cpu, int disk)
        { _owner = owner; _priority = priority; _cpu = cpu; _disk = disk; }
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(_priority, _cpu, _disk);
    }
}
