using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CrypticVideo.Services;

/// <summary>
/// One way to run FFmpeg/ffprobe (and other helper tools) everywhere in the
/// editor:
/// <list type="bullet">
/// <item>Every process joins a Windows job object that is closed by the OS
/// when the editor exits, including crashes and Task Manager kills, so no
/// orphaned ffmpeg.exe keeps burning CPU or holding cache/export files.</item>
/// <item>Cancelling the token kills the process tree.</item>
/// <item>Standard error is drained continuously (a full pipe would stall the
/// tool) into a bounded tail used for error messages.</item>
/// <item>Disposing kills a process that is still running.</item>
/// </list>
/// </summary>
internal sealed class ChildProcess : IDisposable, IAsyncDisposable
{
    /// <summary>Error messages need the last lines, not hours of log.</summary>
    public const int ErrorTailChars = 32 * 1024;

    private readonly CancellationTokenRegistration _registration;
    private readonly object _disposeGate = new();
    private Task? _disposeTask;
    private GlobalResourceManager.Lease? _resourceLease;

    public Process Process { get; }

    /// <summary>Bounded tail of standard error; completes when the stream ends.
    /// Empty when the caller reads standard error itself.</summary>
    public Task<string> Errors { get; }

    private ChildProcess(Process process, CancellationToken token, bool drainErrors,
        int errorLimit)
    {
        Process = process;
        Errors = drainErrors && process.StartInfo.RedirectStandardError
            ? ReadTailAsync(process.StandardError, errorLimit)
            : Task.FromResult("");
        if (token.CanBeCanceled)
            _registration = token.Register(static state => Kill((Process)state!), process);
    }

    /// <summary>
    /// Start <paramref name="info"/> as a tracked child process.
    /// <paramref name="description"/> completes "Could not start …".
    /// Pass <paramref name="drainErrors"/> false only when the caller reads
    /// standard error itself line by line (progress output). Pass a larger
    /// <paramref name="errorLimit"/> (int.MaxValue for all of it) when the
    /// tool's analysis results are written to standard error.
    /// </summary>
    public static ChildProcess Start(ProcessStartInfo info, string description,
        CancellationToken token = default, bool drainErrors = true,
        int errorLimit = ErrorTailChars)
    {
        token.ThrowIfCancellationRequested();
        var process = StartTracked(info, description);
        return new ChildProcess(process, token, drainErrors, errorLimit);
    }

    /// <summary>Start a finite helper after application-wide admission.
    /// Never use for latency-critical audio or interactive preview.</summary>
    internal static async Task<ChildProcess> StartScheduledAsync(ProcessStartInfo info,
        string description, CancellationToken token, GlobalResourceManager.Priority priority,
        int cpu = 1, int disk = 1, bool drainErrors = true, int errorLimit = ErrorTailChars,
        GlobalResourceManager? manager = null)
    {
        var lease = await (manager ?? GlobalResourceManager.Shared).AcquireAsync(priority, cpu, disk, token)
            .ConfigureAwait(false);
        ChildProcess? child = null;
        Process? process = null;
        try
        {
            token.ThrowIfCancellationRequested();
            process = StartUntracked(info, description);
            Track(process);
            child = new ChildProcess(process, token, drainErrors, errorLimit);
            child._resourceLease = lease;
            if (priority >= GlobalResourceManager.Priority.Low)
            {
                try { child.Process.PriorityClass = ProcessPriorityClass.BelowNormal; }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception
                    or PlatformNotSupportedException) { }
            }
            return child;
        }
        catch
        {
            if (child is not null) await child.DisposeAsync().ConfigureAwait(false);
            else if (process is not null)
            {
                Kill(process);
                await ReleaseAfterExitAsync(process, lease).ConfigureAwait(false);
            }
            else lease.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Start a long-lived process whose lifetime the caller manages (streaming
    /// decoders and preview players). It still joins the job object.
    /// </summary>
    public static Process StartTracked(ProcessStartInfo info, string description)
    {
        var process = StartUntracked(info, description);
        try
        {
            Track(process);
            return process;
        }
        catch
        {
            Kill(process);
            process.Dispose();
            throw;
        }
    }

    private static Process StartUntracked(ProcessStartInfo info, string description)
    {
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        return Process.Start(info) ??
            throw new InvalidOperationException($"Could not start {description}.");
    }

    private static void Track(Process process)
    {
        ProcessJob.Assign(process);
        RendererProfiler.Register(process);
    }

    /// <summary>Exit code, after waiting for the process and its error stream.</summary>
    public async Task<int> WaitAsync(CancellationToken token = default)
    {
        await Process.WaitForExitAsync(token);
        await Errors.WaitAsync(token);
        return Process.ExitCode;
    }

    /// <summary>Wait, then throw with the error tail when the exit code is not zero.</summary>
    public async Task WaitForSuccessAsync(string failure, CancellationToken token = default)
    {
        if (await WaitAsync(token) == 0) return;
        token.ThrowIfCancellationRequested();
        throw new InvalidOperationException(Failure(failure, await Errors));
    }

    /// <summary>"<paramref name="failure"/>: last error lines", or just the failure.</summary>
    public static string Failure(string failure, string errors)
    {
        errors = errors.Trim();
        return errors.Length == 0 ? failure : $"{failure}: {errors}";
    }

    /// <summary>Kill the process tree if it is still running; never throws.</summary>
    public static void Kill(Process? process)
    {
        if (process is null) return;
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { } // Exited, never started, or disposed.
        catch (Win32Exception) { }            // Exiting, or access denied while exiting.
        catch (NotSupportedException) { }
    }

    public void Dispose() => _ = BeginDispose();

    // Scheduled consumers await cleanup before deleting staging files or
    // relinquishing their outer GPU/worker lease.
    public ValueTask DisposeAsync() => new(BeginDispose());

    private Task BeginDispose()
    {
        lock (_disposeGate)
        {
            if (_disposeTask is not null) return _disposeTask;
            _registration.Dispose();
            Kill(Process);
            var lease = Interlocked.Exchange(ref _resourceLease, null);
            if (lease is null)
            {
                RendererProfiler.Finished(Process);
                Process.Dispose();
                return _disposeTask = Task.CompletedTask;
            }
            return _disposeTask = ReleaseAfterExitAsync(Process, lease);
        }
    }

    private static async Task ReleaseAfterExitAsync(Process process,
        GlobalResourceManager.Lease lease)
    {
        try { await process.WaitForExitAsync().ConfigureAwait(false); }
        catch (Exception ex) { DiagnosticsLog.LogIgnored("Scheduled process cleanup", ex); }
        finally
        {
            try { RendererProfiler.Finished(process); }
            finally
            {
                try { process.Dispose(); }
                finally { lease.Dispose(); }
            }
        }
    }

    /// <summary>Drain a stream completely, keeping only its last <paramref name="limit"/> characters.</summary>
    public static async Task<string> ReadTailAsync(StreamReader reader, int limit)
    {
        var tail = new StringBuilder();
        var buffer = new char[4096];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer, CancellationToken.None)) > 0)
            {
                tail.Append(buffer, 0, read);
                if (limit < int.MaxValue / 2 && tail.Length > limit * 2)
                    tail.Remove(0, tail.Length - limit);
            }
        }
        catch (ObjectDisposedException) { }  // Process disposed while draining.
        catch (IOException) { }              // Pipe broken by a kill.
        if (tail.Length > limit) tail.Remove(0, tail.Length - limit);
        return tail.ToString();
    }
}

/// <summary>
/// A Windows job object with "kill on close". The editor holds the only
/// handle, so when the editor process ends for any reason, Windows closes
/// the handle and terminates every child still in the job.
/// </summary>
internal static class ProcessJob
{
    private static readonly Lazy<SafeFileHandle?> Job = new(Create);
    private static int _reportedFailure;

    public static void Assign(Process process)
    {
        if (!OperatingSystem.IsWindows()) return;
        var job = Job.Value;
        if (job is null) return;
        try
        {
            if (!AssignProcessToJobObject(job, process.Handle))
                ReportOnce("Could not add a helper process to the cleanup job",
                    new Win32Exception(Marshal.GetLastWin32Error()));
        }
        catch (InvalidOperationException) { } // Exited before it could be assigned.
    }

    private static SafeFileHandle? Create()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid)
        {
            ReportOnce("Could not create the helper-process cleanup job",
                new Win32Exception(Marshal.GetLastWin32Error()));
            return null;
        }
        var limits = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = KillOnJobClose
            }
        };
        if (!SetInformationJobObject(job, ExtendedLimitInformationClass, ref limits,
                (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
        {
            ReportOnce("Could not configure the helper-process cleanup job",
                new Win32Exception(Marshal.GetLastWin32Error()));
            job.Dispose();
            return null;
        }
        return job;
    }

    private static void ReportOnce(string context, Exception error)
    {
        if (Interlocked.Exchange(ref _reportedFailure, 1) == 0)
            DiagnosticsLog.Write(context, error);
    }

    private const int ExtendedLimitInformationClass = 9;
    private const uint KillOnJobClose = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass,
        ref JobObjectExtendedLimitInformation info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
}
