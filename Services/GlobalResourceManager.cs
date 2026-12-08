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
        new(Math.Clamp(Environment.ProcessorCount / 2, 2, 8), 3);

    internal enum Priority { Visible, Normal, Low, Idle }
    internal readonly record struct Snapshot(int CpuInUse, int DiskInUse,
        int Waiting, int Active, int CpuLimit, int DiskLimit);

    private readonly object _gate = new();
    private readonly int _cpuLimit, _diskLimit;
    private readonly List<Request> _queue = new();
    private int _cpu, _disk, _active;
    private long? _lastInteractive;
    private TaskCompletionSource _changed = NewSignal();

    private sealed record Request(Priority Priority, int Cpu, int Disk);
    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal GlobalResourceManager(int cpuLimit, int diskLimit)
    {
        if (cpuLimit < 2 || diskLimit < 2)
            throw new ArgumentOutOfRangeException(nameof(cpuLimit));
        _cpuLimit = cpuLimit;
        _diskLimit = diskLimit;
    }

    internal Snapshot GetSnapshot()
    {
        lock (_gate) return new(_cpu, _disk, _queue.Count, _active, _cpuLimit, _diskLimit);
    }

    internal void ObserveInteractive()
    {
        lock (_gate) _lastInteractive = Stopwatch.GetTimestamp();
    }

    private void SignalLocked()
    {
        var previous = _changed;
        _changed = NewSignal();
        previous.TrySetResult();
    }

    private bool InteractiveLocked() => _lastInteractive is long stamp &&
        Stopwatch.GetElapsedTime(stamp) < TimeSpan.FromMilliseconds(750);

    private bool FitsLocked(Request request)
    {
        var background = request.Priority >= Priority.Low;
        if (background && InteractiveLocked()) return false;
        // Preserve one CPU and disk slot for visible work. On a two-slot
        // machine a heavy background job still needs to make progress.
        var cpuCap = background ? Math.Max(request.Cpu, _cpuLimit - 1) : _cpuLimit;
        var diskCap = background ? Math.Max(request.Disk, _diskLimit - 1) : _diskLimit;
        if (request.Priority == Priority.Idle && _active != 0) return false;
        return _cpu + request.Cpu <= cpuCap && _disk + request.Disk <= diskCap;
    }

    internal async Task<Lease> AcquireAsync(Priority priority, int cpu, int disk,
        CancellationToken token)
    {
        if (cpu < 1 || cpu > _cpuLimit || disk < 1 || disk > _diskLimit)
            throw new ArgumentOutOfRangeException(nameof(cpu));
        token.ThrowIfCancellationRequested();
        var request = new Request(priority, cpu, disk);
        lock (_gate) { _queue.Add(request); SignalLocked(); }
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                Task changed;
                lock (_gate)
                {
                    // Stable priority order, then FIFO. A blocked higher
                    // priority request cannot be starved by smaller lower jobs.
                    var first = _queue.OrderBy(r => r.Priority).First();
                    if (ReferenceEquals(first, request) && FitsLocked(request))
                    {
                        token.ThrowIfCancellationRequested();
                        _cpu += cpu;
                        _disk += disk;
                        _active++;
                        _queue.RemoveAll(r => ReferenceEquals(r, request));
                        SignalLocked();
                        return new Lease(this, cpu, disk);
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

    private void Release(int cpu, int disk)
    {
        lock (_gate)
        {
            _cpu -= cpu;
            _disk -= disk;
            _active--;
            SignalLocked();
        }
    }

    internal sealed class Lease : IDisposable
    {
        private GlobalResourceManager? _owner;
        private readonly int _cpu, _disk;
        internal Lease(GlobalResourceManager owner, int cpu, int disk)
        { _owner = owner; _cpu = cpu; _disk = disk; }
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(_cpu, _disk);
    }
}
