using System.Diagnostics;

namespace CrypticVideo.Services;

/// <summary>Disposable derived products share one committed disk quota.
/// The exclusive lock also carries a mutation revision. Each process reuses
/// its inventory until a foreign writer, external directory change or periodic
/// reconciliation requires a rescan. No cache manifest is authoritative.</summary>
internal sealed class PersistentCacheBudget
{
    internal const long DefaultBytes = 1024L * 1024 * 1024;
    internal const int DefaultEntries = 16384;
    internal static string AnalysisDirectory => PersistentCachePreferences.Active.AnalysisDirectory;
    internal static string TimelineDirectory => PersistentCachePreferences.Active.TimelineDirectory;
    internal static PersistentCacheBudget Shared { get; } =
        new(TimelineDirectory, PersistentCachePreferences.Active.Bytes, DefaultEntries, AnalysisDirectory);

    internal readonly record struct Statistics(long Hits, long Misses, long Evictions,
        long Skipped, long Writes, long Bytes, int Entries, long Scans, long Budget);
    private long _hits, _misses, _evictions, _skipped, _writes, _scans;
    private long _reportedBytes;
    private int _reportedCount;
    internal Statistics Snapshot => new(Interlocked.Read(ref _hits), Interlocked.Read(ref _misses),
        Interlocked.Read(ref _evictions), Interlocked.Read(ref _skipped), Interlocked.Read(ref _writes),
        Interlocked.Read(ref _reportedBytes), Volatile.Read(ref _reportedCount),
        Interlocked.Read(ref _scans), _bytes);
    internal void Hit(string path) { Interlocked.Increment(ref _hits); Touch(path); }
    internal void Miss() => Interlocked.Increment(ref _misses);
    internal void Skip() => Interlocked.Increment(ref _skipped);
    internal bool CanFit(long bytes) => bytes > 0 && bytes <= _bytes;

    private static readonly string[] Suffixes =
        { ".scene.jsonl", ".visual.jsonl", ".audio.jsonl", ".dialogue.jsonl",
          ".wave.v1.bin", ".thumb.v1.bin", ".subject.v2.bin" };
    private readonly string _root;
    private readonly string[] _directories;
    private readonly long _bytes;
    private readonly int _entries;
    private static StringComparer Paths => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private sealed record Entry(long Length, DateTime Write);
    private readonly Dictionary<string, Entry> _inventory = new(Paths);
    private long _total;
    private Guid? _revision;
    private long _lastScan;
    private long[] _directoryTicks = Array.Empty<long>();
    private readonly object _touchGate = new();
    private readonly Dictionary<string, long> _touches = new(Paths);

    internal PersistentCacheBudget(string root, long bytes = DefaultBytes,
        int entries = DefaultEntries, params string[] additionalDirectories)
    {
        if (bytes <= 0 || entries <= 0) throw new ArgumentOutOfRangeException(nameof(bytes));
        _root = Path.GetFullPath(root);
        _directories = new[] { _root }.Concat(additionalDirectories.Select(Path.GetFullPath))
            .Distinct(Paths).ToArray();
        _bytes = bytes;
        _entries = entries;
    }

    internal static bool Recoverable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or System.Security.SecurityException;

    private static bool Owned(string name) => name.Length > 64 &&
        name[..64].All(Uri.IsHexDigit) && Suffixes.Contains(name[64..], StringComparer.Ordinal);

    private bool Owns(string path) => Owned(Path.GetFileName(path)) &&
        _directories.Any(d => Paths.Equals(d, Path.GetDirectoryName(path)));

    private void Touch(string path)
    {
        var now = Stopwatch.GetTimestamp();
        lock (_touchGate)
        {
            if (_touches.TryGetValue(path, out var last) &&
                Stopwatch.GetElapsedTime(last, now) < TimeSpan.FromSeconds(30)) return;
            if (_touches.Count >= 4096) _touches.Clear();
            _touches[path] = now;
        }
        try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); }
        catch (Exception ex) when (Recoverable(ex)) { }
    }

    private async Task<FileStream> AcquireAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, ".publish.lock");
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 49)
            { await Task.Delay(40, token).ConfigureAwait(false); }
        }
    }

    private static Guid? ReadRevision(FileStream lease)
    {
        if (lease.Length != 16) return null;
        lease.Position = 0;
        Span<byte> bytes = stackalloc byte[16];
        lease.ReadExactly(bytes);
        return new Guid(bytes);
    }

    // Mark before any mutation, including recovery and deletion. If a
    // process crashes after this write, every other inventory is invalid.
    private Guid BeginMutation(FileStream lease)
    {
        _revision = null;
        var next = Guid.NewGuid();
        lease.Position = 0;
        lease.Write(next.ToByteArray());
        lease.SetLength(16);
        lease.Flush(flushToDisk: true);
        return next;
    }

    private long[] DirectoryTicks() => _directories.Select(d =>
        Directory.Exists(d) ? Directory.GetLastWriteTimeUtc(d).Ticks : -1).ToArray();

    private static bool IsStage(string name, string extension)
    {
        if (!name.EndsWith(extension, StringComparison.Ordinal)) return false;
        var end = name.Length - extension.Length;
        return end > 33 && name[end - 33] == '.' &&
            name[(end - 32)..end].All(Uri.IsHexDigit) && Owned(name[..(end - 33)]);
    }

    private void Reconcile(FileStream lease, CancellationToken token, bool force = false)
    {
        var revision = ReadRevision(lease);
        if (!force && revision is not null && revision == _revision &&
            _directoryTicks.SequenceEqual(DirectoryTicks()) &&
            Stopwatch.GetElapsedTime(_lastScan) < TimeSpan.FromSeconds(30)) return;
        _revision = null;
        var next = revision ?? BeginMutation(lease);
        bool recoveryMarked = revision is null;
        _inventory.Clear();
        _total = 0;
        foreach (var directory in _directories)
        {
            if (!Directory.Exists(directory)) continue;
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
            {
                token.ThrowIfCancellationRequested();
                if (Owned(file.Name))
                {
                    _inventory[file.FullName] = new(file.Length, file.LastWriteTimeUtc);
                    _total += file.Length;
                }
                else if (IsStage(file.Name, ".cvstage") ||
                    IsStage(file.Name, ".tmp") && file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1))
                {
                    if (!recoveryMarked) { next = BeginMutation(lease); recoveryMarked = true; }
                    TryDelete(file.FullName);
                }
            }
        }
        Interlocked.Increment(ref _scans);
        _lastScan = Stopwatch.GetTimestamp();
        FinishMutation(next);
    }

    private void FinishMutation(Guid revision)
    {
        _directoryTicks = DirectoryTicks();
        Interlocked.Exchange(ref _reportedBytes, _total);
        Volatile.Write(ref _reportedCount, _inventory.Count);
        _revision = revision;
    }

    private void Remove(string path)
    {
        if (_inventory.Remove(path, out var old)) _total -= old.Length;
    }

    private void MakeRoom(string? destination, long bytes, int newEntries, CancellationToken token)
    {
        var replacement = destination is not null && _inventory.TryGetValue(destination, out var old)
            ? old.Length : 0;
        int replaced = destination is not null && _inventory.ContainsKey(destination) ? 1 : 0;
        bool Fits() => _total - replacement <= _bytes - bytes &&
            _inventory.Count - replaced <= _entries - newEntries;
        if (Fits()) return;
        // Access times can change in any reader process without invalidating
        // the inventory. Read them only when an actual eviction is needed.
        foreach (var path in _inventory.Keys.Where(p => !Paths.Equals(p, destination))
                     .OrderBy(p => File.GetLastAccessTimeUtc(p))
                     .ThenBy(p => _inventory[p].Write).ToArray())
        {
            if (Fits()) break;
            token.ThrowIfCancellationRequested();
            if (TryDelete(path)) { Remove(path); Interlocked.Increment(ref _evictions); }
        }
        if (!Fits()) throw new IOException("Derived cache budget is full or files are locked.");
    }

    internal async Task MaintainAsync(CancellationToken token, bool force = false)
    {
        using var lease = await AcquireAsync(token).ConfigureAwait(false);
        Reconcile(lease, token, force);
        if (_total <= _bytes && _inventory.Count <= _entries) return;
        var next = BeginMutation(lease);
        MakeRoom(null, 0, 0, token);
        FinishMutation(next);
    }

    internal async Task<int> ClearAsync(CancellationToken token)
    {
        using var lease = await AcquireAsync(token).ConfigureAwait(false);
        Reconcile(lease, token, force: true);
        var next = BeginMutation(lease);
        foreach (var path in _inventory.Keys.ToArray())
        {
            token.ThrowIfCancellationRequested();
            if (TryDelete(path)) Remove(path);
        }
        FinishMutation(next);
        return _inventory.Count;
    }

    internal static void StartMaintenance()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                // Startup recovery must not block window creation. Normal
                // writes will also reconcile if this attempt cannot run.
                await Shared.MaintainAsync(deadline.Token, force: true).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { DiagnosticsLog.LogIgnored("Derived cache startup maintenance", ex); }
        });
    }

    internal async Task PublishAsync(string destination, byte[] data, Func<bool> current,
        CancellationToken token)
    {
        destination = Path.GetFullPath(destination);
        if (!Owns(destination)) throw new ArgumentException("Not an owned derived cache path.", nameof(destination));
        if (!CanFit(data.LongLength)) throw new InvalidDataException("Derived cache entry exceeds the budget.");
        using var lease = await AcquireAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!current()) throw new InvalidDataException("Source changed before cache publication.");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        Reconcile(lease, token);
        var next = BeginMutation(lease);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".cvstage";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 16384, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(data, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            if (!current()) throw new InvalidDataException("Source changed during cache publication.");
            MakeRoom(destination, data.LongLength, 1, token);
            token.ThrowIfCancellationRequested();
            if (!current()) throw new InvalidDataException("Source changed before cache commit.");
            File.Move(temporary, destination, overwrite: true);
            Remove(destination);
            _inventory[destination] = new(data.LongLength, DateTime.UtcNow);
            _total += data.LongLength;
            Interlocked.Increment(ref _writes);
            FinishMutation(next);
        }
        finally { TryDelete(temporary); }
    }

    private static bool TryDelete(string path)
    {
        try { File.Delete(path); return true; }
        catch (Exception ex) when (Recoverable(ex)) { return false; }
    }
}
