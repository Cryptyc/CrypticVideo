namespace CrypticVideo.Services;

/// <summary>
/// Single disk-budget owner for disposable source-derived data. Publication
/// and eviction are serialized across editor instances using an exclusive
/// file handle. Readers never hold the writer lock and see complete files.
/// </summary>
internal sealed class PersistentCacheBudget
{
    internal const long DefaultBytes = 1024L * 1024 * 1024;
    internal const int DefaultEntries = 16384;
    internal static string AnalysisDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "MediaSearch", "v3");
    internal static string TimelineDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "DerivedCache", "v1");
    internal static PersistentCacheBudget Shared { get; } =
        new(TimelineDirectory, DefaultBytes, DefaultEntries, AnalysisDirectory);

    private static readonly string[] Suffixes =
        { ".scene.jsonl", ".visual.jsonl", ".audio.jsonl", ".dialogue.jsonl",
          ".wave.v1.bin", ".thumb.v1.bin" };
    private readonly string _root;
    private readonly string[] _directories;
    private readonly long _bytes;
    private readonly int _entries;

    internal PersistentCacheBudget(string root, long bytes = DefaultBytes,
        int entries = DefaultEntries, params string[] additionalDirectories)
    {
        if (bytes <= 0 || entries <= 0) throw new ArgumentOutOfRangeException(nameof(bytes));
        _root = Path.GetFullPath(root);
        _directories = new[] { _root }.Concat(additionalDirectories.Select(Path.GetFullPath))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _bytes = bytes;
        _entries = entries;
    }

    internal bool CanFit(long bytes) => bytes > 0 && bytes <= _bytes;

    internal static bool Recoverable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or System.Security.SecurityException;

    private static bool Owned(string name) => name.Length > 64 &&
        name[..64].All(Uri.IsHexDigit) && Suffixes.Contains(name[64..], StringComparer.Ordinal);

    private static bool Same(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    internal static void Touch(string path)
    {
        try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); }
        catch (Exception ex) when (Recoverable(ex)) { }
    }

    private async Task<FileStream> AcquireAsync(CancellationToken token)
    {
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

    private static bool IsStage(string name, string extension)
    {
        if (!name.EndsWith(extension, StringComparison.Ordinal)) return false;
        var end = name.Length - extension.Length;
        return end > 33 && name[end - 33] == '.' &&
            name[(end - 32)..end].All(Uri.IsHexDigit) && Owned(name[..(end - 33)]);
    }

    private List<FileInfo> EnumerateAndRecover(CancellationToken token)
    {
        var files = new List<FileInfo>();
        foreach (var directory in _directories)
        {
            if (!Directory.Exists(directory)) continue;
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
            {
                token.ThrowIfCancellationRequested();
                if (Owned(file.Name)) files.Add(file);
                // Every .cvstage writer holds this same lock; after acquiring
                // it no such file can belong to an in-progress publication.
                // Older search versions did not take the lock, so only clean
                // their legacy temporary files after a full day.
                else if (IsStage(file.Name, ".cvstage") ||
                    IsStage(file.Name, ".tmp") && file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1))
                    TryDelete(file.FullName);
            }
        }
        return files;
    }

    internal async Task PublishAsync(string destination, byte[] data, Func<bool> current,
        CancellationToken token)
    {
        destination = Path.GetFullPath(destination);
        if (!Owned(Path.GetFileName(destination)) ||
            !_directories.Any(d => Same(d, Path.GetDirectoryName(destination)!)))
            throw new ArgumentException("Not an owned derived cache path.", nameof(destination));
        if (!CanFit(data.LongLength))
            throw new InvalidDataException("Derived cache entry exceeds the budget.");

        using var lease = await AcquireAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!current()) throw new InvalidDataException("Source changed before cache publication.");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var files = EnumerateAndRecover(token);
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
            // Account for replacement only once in the final committed budget.
            // The bounded staging file may temporarily add one entry's bytes.
            var candidates = files.Where(f => !Same(f.FullName, destination)).ToArray();
            long total = candidates.Sum(f => f.Length);
            int count = candidates.Length;
            foreach (var file in candidates.OrderBy(f => f.LastAccessTimeUtc)
                         .ThenBy(f => f.LastWriteTimeUtc).ThenBy(f => f.FullName, StringComparer.Ordinal))
            {
                if (total <= _bytes - data.LongLength && count < _entries) break;
                token.ThrowIfCancellationRequested();
                var length = file.Length;
                if (TryDelete(file.FullName)) { total -= length; count--; }
            }
            if (total > _bytes - data.LongLength || count >= _entries)
                throw new IOException("Derived cache budget is full or files are locked.");
            token.ThrowIfCancellationRequested();
            if (!current()) throw new InvalidDataException("Source changed before cache commit.");
            File.Move(temporary, destination, overwrite: true);
            Touch(destination);
        }
        finally { TryDelete(temporary); }
    }

    private static bool TryDelete(string path)
    {
        try { File.Delete(path); return true; }
        catch (Exception ex) when (Recoverable(ex)) { return false; }
    }
}
