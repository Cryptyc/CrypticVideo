using System.Diagnostics;

namespace CrypticVideo.Services;

/// <summary>
/// Process-wide admission for expensive offline FFmpeg jobs. Interactive
/// native frames never wait for a permit. An explicit export never waits
/// behind a long background proxy; it prevents NEW background admissions.
/// One already-running offline job can finish under its existing below-normal
/// process priority. Cache cancellation remains owned by its worker.
/// </summary>
internal sealed class GpuWorkloadAdmission
{
    internal static GpuWorkloadAdmission Shared { get; } = new();
    internal enum Work { ExplicitRender, Proxy, Cache }
    private readonly object _gate = new();
    private readonly int[] _waiting = new int[3];
    private bool _offlineActive;
    private int _exports;
    private long _lastPreview;
    private long _lastPressure;
    private bool _hasPreview, _hasPressure;

    internal void ObserveInteractive(bool memoryPressure)
    {
        lock (_gate)
        {
            _lastPreview = Stopwatch.GetTimestamp();
            _hasPreview = true;
            if (memoryPressure)
            {
                _lastPressure = _lastPreview;
                _hasPressure = true;
            }
        }
    }

    internal IDisposable BeginExport()
    {
        lock (_gate) _exports++;
        return new Lease(this, true);
    }

    internal async Task<IDisposable> AcquireAsync(Work work, CancellationToken token)
    {
        var index = (int)work;
        lock (_gate) _waiting[index]++;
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
                    // Explicit render-in-place is user-requested, but must
                    // still respect an active interactive preview or export.
                    if (!_offlineActive && _exports == 0 && !interactive &&
                        !memory && !higher)
                    {
                        _offlineActive = true;
                        return new Lease(this, false);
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

    private void Release(bool export)
    {
        lock (_gate)
        {
            if (export) _exports--;
            else _offlineActive = false;
        }
    }

    private sealed class Lease : IDisposable
    {
        private GpuWorkloadAdmission? _owner;
        private readonly bool _export;
        internal Lease(GpuWorkloadAdmission owner, bool export)
        { _owner = owner; _export = export; }
        public void Dispose() =>
            Interlocked.Exchange(ref _owner, null)?.Release(_export);
    }
}
