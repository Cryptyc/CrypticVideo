using System.Collections.Concurrent;

namespace CrypticVideo.Services;

/// <summary>Source ownership must outlive a native session, even when its
/// retirement faults. The process retains failed owners until exit: a
/// faulted Task is not a successful native close acknowledgement.</summary>
internal static class GpuRetirementOwnership
{
    private static readonly ConcurrentBag<IDisposable> Quarantined = new();

    internal static async Task<bool> ReleaseAfterAsync(Task retirement, IDisposable owner)
    {
        try { await retirement.ConfigureAwait(false); }
        catch (Exception ex)
        {
            Quarantined.Add(owner);
            DiagnosticsLog.LogIgnored("GPU retirement failed; retaining source ownership until exit", ex);
            return false;
        }
        owner.Dispose();
        return true;
    }
}
