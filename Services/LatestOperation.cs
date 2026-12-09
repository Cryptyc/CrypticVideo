namespace CrypticVideo.Services;

/// <summary>Owns replaceable asynchronous work. The worker holds only a
/// token-bearing identity; only its owner can cancel, publish or retire it.
/// Publication and replacement serialize on one gate; callbacks and disposal
/// are outside it. Keep publication actions short.</summary>
internal sealed class LatestOperation
{
    private readonly object _gate = new();
    private Lease? _current;
    private readonly Dictionary<Lease, State> _operations = new();

    internal sealed class Lease
    {
        internal CancellationToken Token { get; }
        internal Lease(CancellationToken token) => Token = token;
    }

    private sealed class State
    {
        internal readonly CancellationTokenSource Source = new();
        internal Task? Cancellation;
    }

    internal bool IsActive { get { lock (_gate) return _current is not null; } }

    internal Lease Start()
    {
        lock (_gate)
        {
            CancelLocked();
            var state = new State();
            var lease = new Lease(state.Source.Token);
            _operations.Add(lease, state);
            return _current = lease;
        }
    }

    internal void Cancel()
    {
        lock (_gate) CancelLocked();
    }

    private void CancelLocked()
    {
        if (_current is not { } previous) return;
        _current = null;
        var state = _operations[previous];
        // Marks cancellation synchronously without invoking callbacks here.
        state.Cancellation = state.Source.CancelAsync();
    }

    internal bool IsCurrent(Lease lease)
    {
        lock (_gate) return ReferenceEquals(_current, lease) &&
            !lease.Token.IsCancellationRequested;
    }

    internal bool TryPublish(Lease lease, Action publish)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, lease) || lease.Token.IsCancellationRequested)
                return false;
            publish();
            return true;
        }
    }

    internal void Complete(Lease lease)
    {
        State? state;
        lock (_gate)
        {
            // Foreign, forged and already retired leases have no authority.
            if (!_operations.Remove(lease, out state)) return;
            if (ReferenceEquals(_current, lease)) _current = null;
        }
        if (state.Cancellation is null) state.Source.Dispose();
        else _ = DisposeAfterCancellationAsync(state.Source, state.Cancellation);
    }

    private static async Task DisposeAfterCancellationAsync(CancellationTokenSource source, Task cancellation)
    {
        try { await cancellation.ConfigureAwait(false); }
        catch (Exception ex) { DiagnosticsLog.LogIgnored("Operation cancellation callback", ex); }
        finally { source.Dispose(); }
    }
}
