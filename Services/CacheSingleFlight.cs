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
    }

    internal async Task<T> RunAsync(string key, Func<CancellationToken, Task<T>> worker,
        CancellationToken token)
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
            lock (_gate)
            {
                if (--flight.Waiters == 0 && !flight.Done)
                {
                    if (_flights.TryGetValue(key, out var current) && ReferenceEquals(current, flight))
                        _flights.Remove(key);
                    // CancelAsync signals synchronously but runs callbacks
                    // outside this lock. Disposal waits for those callbacks.
                    flight.CancelTask = flight.Stop.CancelAsync();
                }
            }
        }
    }

    private async Task ExecuteAsync(string key, Flight flight, Func<CancellationToken, Task<T>> worker)
    {
        try { flight.Completion.TrySetResult(await worker(flight.Stop.Token).ConfigureAwait(false)); }
        catch (OperationCanceledException) when (flight.Stop.IsCancellationRequested)
        { flight.Completion.TrySetCanceled(flight.Stop.Token); }
        catch (Exception ex)
        {
            flight.Completion.TrySetException(ex);
            _ = flight.Completion.Task.Exception;
        }
        finally
        {
            Task? cancellation;
            lock (_gate)
            {
                flight.Done = true;
                if (_flights.TryGetValue(key, out var current) && ReferenceEquals(current, flight))
                    _flights.Remove(key);
                cancellation = flight.CancelTask;
            }
            try { if (cancellation is not null) await cancellation.ConfigureAwait(false); }
            catch (Exception ex) { DiagnosticsLog.LogIgnored("Cache flight cancellation", ex); }
            finally { flight.Stop.Dispose(); }
        }
    }
}
