using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

// Strict per-case containment, unlike the editor's best-effort shared job.
// The worker waits for a start message until assignment has succeeded.
internal sealed class StressProcessJob : IDisposable
{
    private readonly SafeFileHandle _job;
    internal StressProcessJob()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Reliability stress runner requires Windows job objects.");
        _job = CreateJobObject(IntPtr.Zero, null);
        if (_job.IsInvalid) { var error = Error(); _job.Dispose(); throw error; }
        var info = new Extended { Basic = new Basic { Flags = 0x2000 } };
        if (!SetInformationJobObject(_job, 9, ref info, (uint)Marshal.SizeOf<Extended>()))
        { var error = Error(); _job.Dispose(); throw error; }
    }

    internal void Assign(Process process)
    {
        if (!AssignProcessToJobObject(_job, process.Handle)) throw Error();
    }

    internal uint Active
    {
        get
        {
            if (!QueryInformationJobObject(_job, 1, out var info, (uint)Marshal.SizeOf<Accounting>(), IntPtr.Zero))
                throw Error();
            return info.Active;
        }
    }

    internal async Task DrainAsync(TimeSpan timeout)
    {
        if (Active != 0 && !TerminateJobObject(_job, 1)) throw Error();
        using var deadline = new CancellationTokenSource(timeout);
        while (Active != 0) await Task.Delay(25, deadline.Token);
    }

    public void Dispose() => _job.Dispose();
    private static Win32Exception Error() => new(Marshal.GetLastWin32Error());

    [StructLayout(LayoutKind.Sequential)]
    private struct Basic
    {
        public long PerProcess, PerJob;
        public uint Flags;
        public UIntPtr MinWorkingSet, MaxWorkingSet;
        public uint ActiveLimit;
        public UIntPtr Affinity;
        public uint Priority, Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Io { public ulong ReadOps, WriteOps, OtherOps, Read, Write, Other; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Extended
    {
        public Basic Basic;
        public Io Io;
        public UIntPtr ProcessLimit, JobLimit, PeakProcess, PeakJob;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Accounting
    {
        public long TotalUser, TotalKernel, PeriodUser, PeriodKernel;
        public uint Faults, Total, Active, Terminated;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref Extended info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int type, out Accounting info, uint size, IntPtr returned);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint code);
}
