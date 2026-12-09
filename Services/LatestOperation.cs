namespace CrypticVideo.Services;

/// <summary>
/// Owns a replaceable asynchronous operation, not its result. Replacement
/// withdraws publication rights before requesting cancellation. The worker
/// completes its own lease; cancellation callbacks finish before its source
/// is disposed. Publication and replacement are serialized by the same gate.
/// Keep publication callbacks short and do not synchronously wait for workers.
/// </summary>
internal sealed class LatestOperation
{
    private readonly object _gate = new();
    private Lease? _current;

    internal sealed class Lease
    {
        internal readonly CancellationTokenSource Source = new();
        internal Task? Cancellation;
        internal bool Completed;
        internal CancellationToken Token { get; }
        internal Lease() => Token = Source.Token;
    }

    internal bool IsActive { get { lock (_gate) return _current is not null; } }

    internal Lease Start()
    {
        lock (_gate)
        {
            CancelLocked();
            return _current = new Lease();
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
        // CancelAsync marks the token cancelled immediately, but does not
        // execute arbitrary callbacks under the publication lock.
        previous.Cancellation = previous.Source.CancelAsync();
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
        Task? cancellation;
        lock (_gate)
        {
            if (lease.Completed) return;
            lease.Completed = true;
            if (ReferenceEquals(_current, lease)) _current = null;
            cancellation = lease.Cancellation;
        }
        if (cancellation is null) lease.Source.Dispose();
        else _ = DisposeAfterCancellationAsync(lease.Source, cancellation);
    }

    private static async Task DisposeAfterCancellationAsync(CancellationTokenSource source, Task cancellation)
    {
        try { await cancellation.ConfigureAwait(false); }
        catch (Exception ex) { DiagnosticsLog.LogIgnored("Operation cancellation callback", ex); }
        finally { source.Dispose(); }
    }
}
