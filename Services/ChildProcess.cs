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
    private CancellationTokenSource? _execution;
    private HelperWatchdog? _watchdog;
    internal CancellationToken ExecutionToken => _execution?.Token ?? CancellationToken.None;
    internal bool JobCancelled => _resourceLease?.Token.IsCancellationRequested == true;
    internal void ThrowIfStopped() => ExecutionToken.ThrowIfCancellationRequested();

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
    internal static Task<ChildProcess> StartScheduledAsync(ProcessStartInfo info,
        string description, CancellationToken token, GlobalResourceManager.Priority priority,
        int cpu = 1, int disk = 1, bool drainErrors = true, int errorLimit = ErrorTailChars,
        GlobalResourceManager? manager = null, TimeSpan? executionLimit = null) =>
        StartScheduledCoreAsync(info, null, description, token, priority, cpu, disk,
            drainErrors, errorLimit, manager, executionLimit);

    internal static Task<ChildProcess> StartScheduledTrackedAsync(Func<Process> factory,
        string description, CancellationToken token, GlobalResourceManager.Priority priority,
        int cpu = 1, int disk = 1, bool drainErrors = true, TimeSpan? executionLimit = null) =>
        StartScheduledCoreAsync(null, factory, description, token, priority, cpu, disk,
            drainErrors, ErrorTailChars, null, executionLimit);

    private static async Task<ChildProcess> StartScheduledCoreAsync(ProcessStartInfo? info,
        Func<Process>? factory, string description, CancellationToken token,
        GlobalResourceManager.Priority priority, int cpu, int disk, bool drainErrors,
        int errorLimit, GlobalResourceManager? manager, TimeSpan? executionLimit)
    {
        var lease = await (manager ?? GlobalResourceManager.Shared).AcquireAsync(priority, cpu, disk, token, description)
            .ConfigureAwait(false);
        ChildProcess? child = null;
        Process? process = null;
        CancellationTokenSource? execution = null;
        try
        {
            lease.Token.ThrowIfCancellationRequested();
            execution = CancellationTokenSource.CreateLinkedTokenSource(lease.Token);
            var timeout = executionLimit ?? (priority == GlobalResourceManager.Priority.Visible
                ? TimeSpan.FromMinutes(5) : TimeSpan.FromHours(24));
            execution.CancelAfter(timeout);
            if (factory is null)
            {
                process = StartUntracked(info!, description,execution.Token);
                Track(process);
            }
            else process = factory();
            child = new ChildProcess(process, execution.Token, drainErrors, errorLimit);
            child._resourceLease = lease;
            child._execution = execution;
            child._watchdog = new HelperWatchdog(process, execution, description);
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
            else
            {
                execution?.Dispose();
                if (process is not null)
                {
                    Kill(process);
                    await ReleaseAfterExitAsync(process, lease).ConfigureAwait(false);
                }
                else lease.Dispose();
            }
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

    private static Process StartUntracked(ProcessStartInfo info, string description,
        CancellationToken token=default)
    {
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        var masks=SoftwareMaskStreams.Prepare(info,token,out var argument,out var original);
        Process? process=null;
        try
        {
            process=Process.Start(info) ??
                throw new InvalidOperationException($"Could not start {description}.");
            masks?.Attach(process);
            return process;
        }
        catch
        {
            Kill(process);process?.Dispose();masks?.Dispose();throw;
        }
        finally
        {
            if(argument>=0)info.ArgumentList[argument]=original!;
        }
    }

    private static void Track(Process process)
    {
        ProcessJob.Assign(process);
        RendererProfiler.Register(process);
    }

    /// <summary>Exit code, after waiting for the process and its error stream.</summary>
    public async Task<int> WaitAsync(CancellationToken token = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, ExecutionToken);
        await Process.WaitForExitAsync(linked.Token);
        await Errors.WaitAsync(linked.Token);
        ThrowIfStopped();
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
            _watchdog?.Dispose();
            _registration.Dispose();
            _execution?.Dispose();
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
        try
        {
            await StopAndWaitAsync(process).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Fail closed: retain admission while an unkillable helper is
            // alive. Retry independently; never reuse its charged capacity.
            DiagnosticsLog.LogIgnored("Scheduled helper quarantined", ex);
            _ = ReapAsync(process, lease);
            throw;
        }
        FinishProcess(process, lease);
    }

    internal static async Task StopAndWaitAsync(Process process)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            Kill(process);
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) { }
        }
        throw new TimeoutException("Helper did not terminate after three attempts.");
    }

    // Shared bounded retirement for GPU helpers. On failed exit confirmation
    // transfer ownership to the reaper before publishing the failure. A
    // successful stop may release ownership even if handle disposal fails.
    internal static Task RetireOwnedAsync(ChildProcess child,IDisposable ownership,Action<Task> onDeferred) =>
        RetireOwnedAsync(()=>StopAndWaitAsync(child.Process),()=>child.DisposeAsync().AsTask(),
            ownership,()=>ReapOwnedAsync(child,ownership),onDeferred);

    // Separate the ownership transition from OS process operations so that
    // timeout, successful exit and disposal faults can be tested deterministically.
    internal static async Task RetireOwnedAsync(Func<Task> stop,Func<Task> dispose,
        IDisposable ownership,Func<Task> reap,Action<Task> onDeferred)
    {
        bool transferred=false;
        try
        {
            try { await stop().ConfigureAwait(false); }
            catch
            {
                var retirement=reap();
                transferred=true;
                onDeferred(retirement);
                throw;
            }
            await dispose().ConfigureAwait(false);
        }
        finally { if(!transferred)ownership.Dispose(); }
    }

    // For unscheduled helpers whose external admission must survive a
    // failed bounded stop. Never dispose process handles before confirmed exit.
    internal static async Task ReapOwnedAsync(ChildProcess child,IDisposable ownership)
    {
        while(true)
        {
            await Task.Delay(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            try { await StopAndWaitAsync(child.Process).ConfigureAwait(false); break; }
            catch(Exception ex) { DiagnosticsLog.LogIgnored("Retry owned helper termination",ex); }
        }
        try { await child.DisposeAsync().ConfigureAwait(false); }
        finally { ownership.Dispose(); }
    }

    private static async Task ReapAsync(Process process, GlobalResourceManager.Lease lease)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            try { await StopAndWaitAsync(process).ConfigureAwait(false); break; }
            catch (Exception ex) { DiagnosticsLog.LogIgnored("Retry helper termination", ex); }
        }
        FinishProcess(process, lease);
    }

    private static void FinishProcess(Process process, GlobalResourceManager.Lease lease)
    {
        try { RendererProfiler.Finished(process); }
        finally
        {
            try { process.Dispose(); }
            finally { lease.Dispose(); }
        }
    }

    // Long renders may legitimately run for hours. Detect an inactive helper
    // by CPU AND Windows I/O counters, not by silence on stderr or stdout.
    // If sampling is unavailable the absolute execution deadline still applies.
    private sealed class HelperWatchdog : IDisposable
    {
        private readonly Process _process;
        private readonly CancellationTokenSource _execution;
        private readonly string _description;
        private readonly Timer _timer;
        private readonly object _gate = new();
        private bool _disposed;
        private (long Cpu, ulong Read, ulong Write, ulong Other)? _last;
        private long _lastProgress = Stopwatch.GetTimestamp();

        internal HelperWatchdog(Process process, CancellationTokenSource execution, string description)
        {
            _process = process; _execution = execution; _description = description;
            _timer = new Timer(static state => ((HelperWatchdog)state!).Check(), this,
                TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        }

        private void Check()
        {
            lock (_gate)
            {
                if (_disposed || _execution.IsCancellationRequested) return;
                try
                {
                    if (_process.HasExited || !OperatingSystem.IsWindows() ||
                        !GetProcessIoCounters(_process.Handle, out var io)) return;
                    var sample = (_process.TotalProcessorTime.Ticks, io.Read, io.Write, io.Other);
                    if (_last != sample)
                    { _last = sample; _lastProgress = Stopwatch.GetTimestamp(); return; }
                    if (Stopwatch.GetElapsedTime(_lastProgress) < TimeSpan.FromMinutes(10)) return;
                    DiagnosticsLog.LogIgnored("Helper inactivity watchdog: " + _description,
                        new TimeoutException("No CPU or I/O progress for ten minutes."));
                    _execution.Cancel();
                }
                catch (Exception ex)
                {
                    // Timer callbacks must never terminate the editor.
                    DiagnosticsLog.LogIgnored("Helper watchdog sampling", ex);
                }
            }
        }

        public void Dispose()
        {
            lock (_gate) { _disposed = true; _timer.Dispose(); }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperations, WriteOperations, OtherOperations, Read, Write, Other;
        }
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters); 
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
