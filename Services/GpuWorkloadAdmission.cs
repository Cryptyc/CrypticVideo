using System.Diagnostics;

namespace CrypticVideo.Services;

/// <summary>
/// Offline admission and cooperative proxy preemption. Interactive preview
/// never awaits a permit. Cancellation callbacks (including process kill)
/// run asynchronously, outside the UI caller and scheduler lock.
/// </summary>
internal sealed class GpuWorkloadAdmission
{
    internal static GpuWorkloadAdmission Shared { get; } = new();
    internal enum Work { ExplicitRender, Proxy, Cache }
    private readonly object _gate = new();
    private readonly int[] _waiting = new int[3];
    private Lease? _offlineActive;
    private int _exports;
    private PreviewPreparation? _previewPreparation;

    // Decoder lookahead is interactive work, not an offline render. It
    // may run during preview but never competes with an active export or
    // offline job, and only one reservation may exist process-wide.
    internal PreviewPreparation? TryBeginPreviewPreparation()
    {
        lock (_gate)
        {
            if (_previewPreparation is not null || _offlineActive is not null || _exports != 0 ||
                _waiting[(int)Work.ExplicitRender] != 0 ||
                (_hasPressure && Stopwatch.GetElapsedTime(_lastPressure) < TimeSpan.FromSeconds(3)))
                return null;
            return _previewPreparation = new PreviewPreparation(this);
        }
    }

    internal sealed class PreviewPreparation : IDisposable
    {
        private GpuWorkloadAdmission? _owner;
        private readonly CancellationTokenSource _cancel = new();
        private Task? _cancelling;
        internal CancellationToken Token => _cancel.Token;
        internal PreviewPreparation(GpuWorkloadAdmission owner) => _owner = owner;
        internal void CancelLocked() => _cancelling ??= _cancel.CancelAsync();
        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is null) return;
            lock (owner._gate)
            {
                if (ReferenceEquals(owner._previewPreparation, this))
                    owner._previewPreparation = null;
            }
            if (_cancelling is null) _cancel.Dispose();
            else _ = DisposeAfterAsync(_cancelling, _cancel);
        }
        private static async Task DisposeAfterAsync(Task task, CancellationTokenSource source)
        {
            try { await task.ConfigureAwait(false); }
            catch (Exception ex) { DiagnosticsLog.LogIgnored("Lookahead admission cancellation", ex); }
            finally { source.Dispose(); }
        }
    }
    private long _lastPreview;
    private long _lastPressure;
    private bool _hasPreview, _hasPressure;
    private long _proxyPreemptions;

    internal long ProxyPreemptions => Interlocked.Read(ref _proxyPreemptions);

    internal void ObserveInteractive(bool memoryPressure, bool preempt = true)
    {
        GlobalResourceManager.Shared.ObserveInteractive();
        lock (_gate)
        {
            _lastPreview = Stopwatch.GetTimestamp();
            _hasPreview = true;
            if (memoryPressure)
            {
                _lastPressure = _lastPreview;
                _hasPressure = true;
                _previewPreparation?.CancelLocked();
            }
            if (preempt || memoryPressure) PreemptLowerLocked(Work.ExplicitRender);
        }
    }

    private void PreemptLowerLocked(Work higher)
    {
        if (_offlineActive is not { } active ||
            active.Kind is not { } kind ||
            kind == Work.ExplicitRender || (int)kind <= (int)higher ||
            active.Preemption.IsCancellationRequested) return;
        active.CancelLocked();
        if (kind == Work.Proxy) Interlocked.Increment(ref _proxyPreemptions);
    }

    internal IDisposable BeginExport()
    {
        lock (_gate)
        {
            _exports++;
            _previewPreparation?.CancelLocked();
            PreemptLowerLocked(Work.ExplicitRender);
        }
        return new Lease(this, null);
    }

    internal async Task<Lease> AcquireAsync(Work work, CancellationToken token)
    {
        var index = (int)work;
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _waiting[index]++;
            if (work == Work.ExplicitRender) _previewPreparation?.CancelLocked();
            PreemptLowerLocked(work);
        }
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    var interactive = _hasPreview &&
                        Stopwatch.GetElapsedTime(_lastPreview) < TimeSpan.FromMilliseconds(500);
                    var memory = _hasPressure &&
                        Stopwatch.GetElapsedTime(_lastPressure) < TimeSpan.FromSeconds(3);
                    var higher = false;
                    for (var i = 0; i < index; i++)
                        higher |= _waiting[i] > 0;
                    if (_offlineActive is null && _previewPreparation is null && _exports == 0 &&
                        !interactive && !memory && !higher)
                    {
                        token.ThrowIfCancellationRequested();
                        var lease = new Lease(this, work);
                        _offlineActive = lease;
                        return lease;
                    }
                }
                await Task.Delay(100, token).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_gate) _waiting[index]--;
        }
    }

    private void Release(Lease lease)
    {
        lock (_gate)
        {
            if (lease.Kind is null) _exports--;
            else if (ReferenceEquals(_offlineActive, lease)) _offlineActive = null;
        }
        lease.DisposeCancellation();
    }

    internal sealed class Lease : IDisposable
    {
        private GpuWorkloadAdmission? _owner;
        private readonly CancellationTokenSource? _preemption;
        private Task? _cancel;
        internal Work? Kind { get; }
        internal CancellationToken Preemption => _preemption?.Token ?? CancellationToken.None;

        internal Lease(GpuWorkloadAdmission owner, Work? kind)
        {
            _owner = owner;
            Kind = kind;
            if (kind is Work.Proxy or Work.Cache) _preemption = new CancellationTokenSource();
        }

        // Called only with the admission gate held. CancelAsync marks the
        // token immediately but dispatches callbacks on the thread pool.
        internal void CancelLocked() => _cancel = _preemption!.CancelAsync();

        internal void DisposeCancellation()
        {
            if (_preemption is null) return;
            if (_cancel is null) _preemption.Dispose();
            else _ = DisposeAfterCancellationAsync(_cancel, _preemption);
        }

        private static async Task DisposeAfterCancellationAsync(Task cancel,
            CancellationTokenSource source)
        {
            try { await cancel.ConfigureAwait(false); }
            catch (Exception ex) { DiagnosticsLog.LogIgnored("Proxy preemption", ex); }
            finally { source.Dispose(); }
        }

        public void Dispose() =>
            Interlocked.Exchange(ref _owner, null)?.Release(this);
    }
}
