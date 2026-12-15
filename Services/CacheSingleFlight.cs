namespace CrypticVideo.Services;

/// <summary>One in-process worker for a persistent key. Each waiter can
/// cancel independently; the final departing waiter retires the worker.
/// Never retain a completed flight as a second unbounded memory cache.</summary>
internal sealed class CacheSingleFlight<T>
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Flight> _flights = new(StringComparer.Ordinal);
    private sealed class Flight
    {
        internal readonly CancellationTokenSource Stop = new();
        internal readonly TaskCompletionSource<T> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Waiters;
        internal bool Done;
        internal Task? CancelTask;
        internal readonly TaskCompletionSource<bool> Retired = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal async Task<T> RunAsync(string key, Func<CancellationToken, Task<T>> worker,
        CancellationToken token, bool waitForRetiredWorker = false)
    {
        token.ThrowIfCancellationRequested();
        Flight flight;
        bool start;
        lock (_gate)
        {
            start = !_flights.TryGetValue(key, out flight!);
            if (start) _flights[key] = flight = new();
            flight.Waiters++;
        }
        if (start) _ = ExecuteAsync(key, flight, worker);
        try { return await flight.Completion.Task.WaitAsync(token).ConfigureAwait(false); }
        finally
        {
            Task? retirement = null;
            lock (_gate)
            {
                if (--flight.Waiters == 0 && !flight.Done)
                {
                    if (_flights.TryGetValue(key, out var current) && ReferenceEquals(current, flight))
                        _flights.Remove(key);
                    // CancelAsync signals synchronously but runs callbacks
                    // outside this lock. Disposal waits for those callbacks.
                    flight.CancelTask = flight.Stop.CancelAsync();
                    if (waitForRetiredWorker) retirement = flight.Retired.Task;
                }
            }
            // Timeline admission retains the decoder slot until the last
            // cancelled flight has actually stopped, not merely until its
            // waiter has returned. Other cache callers keep the original policy.
            if (retirement is not null) await retirement.ConfigureAwait(false);
        }
    }

    private async Task ExecuteAsync(string key, Flight flight, Func<CancellationToken, Task<T>> worker)
    {
        T result = default!;
        Exception? error = null;
        try { result = await worker(flight.Stop.Token).ConfigureAwait(false); }
        catch (Exception ex) { error = ex; }

        Task? cancellation;
        lock (_gate)
        {
            flight.Done = true;
            if (_flights.TryGetValue(key, out var current) && ReferenceEquals(current, flight))
                _flights.Remove(key);
            cancellation = flight.CancelTask;
        }
        // Retire dictionary ownership BEFORE releasing waiters. A new caller
        // after completion must read the persistent product, not a stale flight.
        if (error is null) flight.Completion.TrySetResult(result);
        else if (error is OperationCanceledException && flight.Stop.IsCancellationRequested)
            flight.Completion.TrySetCanceled(flight.Stop.Token);
        else
        {
            flight.Completion.TrySetException(error);
            _ = flight.Completion.Task.Exception;
        }

        try { if (cancellation is not null) await cancellation.ConfigureAwait(false); }
        catch (Exception ex) { DiagnosticsLog.LogIgnored("Cache flight cancellation", ex); }
        finally
        {
            flight.Stop.Dispose();
            flight.Retired.TrySetResult(true);
        }
    }
}
