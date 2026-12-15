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
    internal enum Work { ExplicitRender, Proxy, Cache, Tracking }
    private readonly object _gate = new();
    private readonly int[] _waiting = new int[4];
    private Lease? _offlineActive;
    private int _exports,_nativeFrames;
    private PreviewPreparation? _previewPreparation;
    // Native ownership cannot be recovered by forcibly closing a stalled
    // driver. Quarantine is process-lifetime; software work remains admitted.
    private string? _nativeQuarantineReason;
    internal string? NativeQuarantineReason => Volatile.Read(ref _nativeQuarantineReason);
    private readonly HashSet<Task> _activeRetirements = new();
    internal bool NativeGpuAllowed
    {
        get { lock (_gate) return NativeQuarantineReason is null &&
            _offlineActive?.Kind!=Work.Tracking && _activeRetirements.All(t => t.IsCompletedSuccessfully); }
    }
    // Interactive callers withdraw tracking before testing the native gate.
    // Do not let another D3D owner enter until the child has actually exited.
    internal bool TryInteractiveNative()
    {
        lock(_gate)
        {
            _lastPreview=Stopwatch.GetTimestamp();_hasPreview=true;
            if(_offlineActive?.Kind==Work.Tracking)PreemptLowerLocked(Work.ExplicitRender);
            return NativeGpuAllowed;
        }
    }
    internal IDisposable EnterNativeFrame()
    {
        lock(_gate)
        {
            RequireNativeGpu();_nativeFrames++;
            return new NativeFrameLease(this);
        }
    }
    private sealed class NativeFrameLease(GpuWorkloadAdmission owner):IDisposable
    {
        private GpuWorkloadAdmission? _owner=owner;
        public void Dispose()
        {
            if(Interlocked.Exchange(ref _owner,null) is {} current)
                lock(current._gate)current._nativeFrames--;
        }
    }
    internal void RequireNativeGpu()
    {
        if (NativeQuarantineReason is { } reason)
            throw new NotSupportedException("Native GPU work quarantined until editor restart: " + reason);
        if (!NativeGpuAllowed)
            throw new NotSupportedException("Previous native GPU session is still retiring.");
    }

    // Register before returning the bounded UI withdrawal. A healthy close
    // permits GPU reuse; an unresponsive or faulted close releases only the
    // scheduler barrier and permanently disables new native allocations.
    internal void TrackActiveRetirement(Task drain, TimeSpan? limit = null)
    {
        lock (_gate)
        {
            if (NativeQuarantineReason is not null || drain.IsCompletedSuccessfully ||
                !_activeRetirements.Add(drain)) return;
            _previewPreparation?.CancelLocked();
        }
        _ = ObserveAsync();
        async Task ObserveAsync()
        {
            string? reason = null;
            try { await drain.WaitAsync(limit ?? TimeSpan.FromSeconds(12)).ConfigureAwait(false); }
            catch (Exception ex) { reason = "Active GPU session retirement failed or timed out: " + ex.Message; }
            lock (_gate)
            {
                if (reason is not null)
                {
                    Volatile.Write(ref _nativeQuarantineReason, NativeQuarantineReason ?? reason);
                    _previewPreparation?.CancelLocked();
                }
                _activeRetirements.Remove(drain);
            }
            if (reason is not null) DiagnosticsLog.Write(reason);
        }
    }

    private void QuarantineLocked(PreviewPreparation preparation, string reason)
    {
        if (!ReferenceEquals(_previewPreparation, preparation)) return;
        Volatile.Write(ref _nativeQuarantineReason, reason);
        // This releases only the scheduler slot, NOT the native owner.
        // All subsequent native entry points must honor the latch.
        _previewPreparation = null;
    }

    // Decoder lookahead is interactive work, not an offline render. It
    // may run during preview but never competes with an active export or
    // offline job, and only one reservation may exist process-wide.
    internal PreviewPreparation? TryBeginPreviewPreparation()
    {
        lock (_gate)
        {
            if (!NativeGpuAllowed || _previewPreparation is not null || _offlineActive is not null || _exports != 0 ||
                _waiting[(int)Work.ExplicitRender] != 0 ||
                (_hasPressure && Stopwatch.GetElapsedTime(_lastPressure) < TimeSpan.FromSeconds(3)))
                return null;
            return _previewPreparation = new PreviewPreparation(this);
        }
    }

    internal sealed class PreviewPreparation : IDisposable
    {
        private GpuWorkloadAdmission? _owner;
        private readonly GpuWorkloadAdmission _scheduler;
        private readonly CancellationTokenSource _cancel = new();
        private readonly Timer _deadline;
        private Task? _cancelling;
        private bool _retiring;
        private int _quarantined;
        internal CancellationToken Token => _cancel.Token;
        internal bool IsQuarantined => Volatile.Read(ref _quarantined) != 0;
        internal PreviewPreparation(GpuWorkloadAdmission owner)
        {
            _owner = _scheduler = owner;
            // Independent of a surface dispatcher, including after StopAsync.
            // Covers an opening that never returns as well as unused leases.
            _deadline = new Timer(_ => Quarantine("Decoder reservation lifetime exceeded."),
                null, TimeSpan.FromSeconds(12), Timeout.InfiniteTimeSpan);
        }

        private void BeginRetirementLocked()
        {
            if (_retiring) return;
            _retiring = true;
            _deadline.Change(TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
        }

        internal void CancelLocked()
        {
            BeginRetirementLocked();
            _cancelling ??= _cancel.CancelAsync();
        }

        internal void RequestWithdrawal()
        {
            lock (_scheduler._gate)
            {
                if (ReferenceEquals(_scheduler._previewPreparation, this))
                    CancelLocked();
            }
        }

        internal void Quarantine(string reason)
        {
            lock (_scheduler._gate)
            {
                if (!ReferenceEquals(_scheduler._previewPreparation, this)) return;
                Volatile.Write(ref _quarantined, 1);
                _scheduler.QuarantineLocked(this, reason);
                _cancelling ??= _cancel.CancelAsync();
            }
            DiagnosticsLog.Write("Native decoder reservation quarantined: " + reason);
        }

        // This is the only path that closes a reservation with native
        // resources. Cancellation never constitutes a close acknowledgement.
        internal async Task RetireAsync(Func<Task> close)
        {
            lock (_scheduler._gate)
            {
                if (ReferenceEquals(_scheduler._previewPreparation, this))
                    BeginRetirementLocked();
            }
            try { await close().ConfigureAwait(false); }
            catch (Exception ex)
            {
                Quarantine("Decoder reservation close failed: " + ex.Message);
                throw;
            }
            Dispose();
        }

        // Call only before native ownership is acquired, or after verified
        // retirement. A quarantined late success does not clear the latch.
        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is null) return;
            lock (owner._gate)
            {
                if (ReferenceEquals(owner._previewPreparation, this))
                    owner._previewPreparation = null;
                _deadline.Dispose();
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

    /// <summary>Call while holding the foreground export lease. BeginExport
    /// excludes new reservations and requests withdrawal; wait for confirmed
    /// close or quarantine before selecting a backend. Software can proceed
    /// after quarantine, while hardware selection observes the latched fault.</summary>
    internal async Task WaitForPreviewWithdrawalAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (NativeQuarantineReason is not null ||
                    (_previewPreparation is null && _offlineActive?.Kind!=Work.Tracking &&
                     _activeRetirements.All(t => t.IsCompletedSuccessfully))) return;
            }
            await Task.Delay(100, token).ConfigureAwait(false);
        }
    }

    internal Lease? TryAcquireTracking()
    {
        lock(_gate)
        {
            if(!NativeGpuAllowed || _offlineActive is not null || _exports!=0 || _nativeFrames!=0 || _previewPreparation is not null ||
                _waiting.Any(x=>x>0) || (_hasPreview && Stopwatch.GetElapsedTime(_lastPreview)<TimeSpan.FromMilliseconds(500)) ||
                (_hasPressure && Stopwatch.GetElapsedTime(_lastPressure)<TimeSpan.FromSeconds(3)))return null;
            return _offlineActive=new Lease(this,Work.Tracking);
        }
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
                    if (_offlineActive is null && _exports == 0 &&
                        (NativeQuarantineReason is not null ||
                         (_previewPreparation is null && _activeRetirements.All(t => t.IsCompletedSuccessfully))) &&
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
            if (kind is Work.Proxy or Work.Cache or Work.Tracking) _preemption = new CancellationTokenSource();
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
