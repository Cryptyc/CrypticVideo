using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CrypticVideo.Services;

/// <summary>
/// A journal for each editor process. A clean shutdown removes its journal;
/// a crash retains the last validated autosave path. Independent journals
/// avoid treating an alive second instance as a crashed session.
/// </summary>
internal sealed record RecoverySession(
    string Id, int ProcessId, string? ProjectPath, string AutosavePath,
    DateTimeOffset Started, DateTimeOffset LastSeen);

internal static class RecoveryJournal
{
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "Recovery");
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, PropertyNameCaseInsensitive = true
    };
    private static readonly object Gate = new();

    private static string SessionFile(string id) =>
        Path.Combine(Folder, "session-" + id + ".json");

    internal static RecoverySession Start(string? projectPath)
    {
        var entry = new RecoverySession(Guid.NewGuid().ToString("N"),
            Environment.ProcessId, projectPath,
            ProjectFileService.AutosavePath(projectPath),
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        Write(entry);
        return entry;
    }

    internal static RecoverySession Update(RecoverySession session, string? projectPath)
    {
        var next = session with
        {
            ProjectPath = projectPath,
            AutosavePath = ProjectFileService.AutosavePath(projectPath),
            LastSeen = DateTimeOffset.UtcNow
        };
        Write(next);
        return next;
    }

    private static void Write(RecoverySession entry)
    {
        lock (Gate)
        {
            AtomicFile.WriteAllText(SessionFile(entry.Id), JsonSerializer.Serialize(entry, Json));
        }
    }

    private static bool Alive(RecoverySession session)
    {
        try
        {
            using var process = Process.GetProcessById(session.ProcessId);
            if (process.HasExited) return false;
            // Windows can recycle process IDs. A new process started after
            // the journal was created cannot own this older session.
            return process.StartTime.ToUniversalTime() <=
                session.Started.UtcDateTime.AddSeconds(5);
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        // On restricted Windows hosts prefer preserving a journal rather
        // than misclassifying a running editor as crashed.
        catch (System.ComponentModel.Win32Exception) { return true; }
    }

    internal static IReadOnlyList<RecoverySession> Abandoned(string currentId)
    {
        if (!Directory.Exists(Folder)) return Array.Empty<RecoverySession>();
        var found = new List<RecoverySession>();
        foreach (var path in Directory.EnumerateFiles(Folder, "session-*.json"))
        {
            try
            {
                var entry = JsonSerializer.Deserialize<RecoverySession>(
                    File.ReadAllText(path), Json);
                if (entry is not null &&
                    Guid.TryParseExact(entry.Id, "N", out _) &&
                    entry.Id != currentId && !Alive(entry))
                    found.Add(entry);
            }
            catch (Exception ex) when (ex is IOException or JsonException
                or UnauthorizedAccessException) { }
        }
        return found.OrderByDescending(x => x.LastSeen).Take(20).ToArray();
    }

    internal static void Finish(RecoverySession? session)
    {
        if (session is null) return;
        try
        {
            lock (Gate)
            {
                var file = SessionFile(session.Id);
                if (File.Exists(file)) File.Delete(file);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static void Dismiss(RecoverySession session) => Finish(session);

    /// <summary>Track a bounded series of prior *valid* project/autosave
    /// documents beside the original. Keeping siblings preserves relative
    /// media references during restore without rewriting project JSON.</summary>
    internal static async Task SnapshotPreviousAsync(string path,
        CancellationToken token = default, Action? copied = null)
    {
        if (!File.Exists(path)) return;
        try
        {
            // Only preserve valid old files, not corrupt bytes that would
            // crowd out the last usable recovery version. A file this process
            // saved and nothing has touched since is valid already: reading
            // and checking a large project again took longer than saving it.
            if (!ProjectFileService.IsUnchangedSinceSaved(path))
                await ProjectFileService.ReadAsync(path, token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or InvalidDataException or JsonException) { return; }

        for (var n = 3; n >= 2; n--)
        {
            var older = path + ".recovery" + (n - 1);
            var newer = path + ".recovery" + n;
            if (File.Exists(older)) CopySnapshot(older, newer);
        }
        CopySnapshot(path, path + ".recovery1");

        void CopySnapshot(string source, string destination)
        {
            token.ThrowIfCancellationRequested();
            var staging = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(source, staging);
                token.ThrowIfCancellationRequested();
                File.Move(staging, destination, overwrite: true);
                copied?.Invoke();
            }
            finally { if (File.Exists(staging)) File.Delete(staging); }
        }
    }

    internal static IEnumerable<string> CandidatePaths(string? projectPath)
    {
        var current = ProjectFileService.AutosavePath(projectPath);
        yield return current;
        for (var i = 1; i <= 3; i++) yield return current + ".recovery" + i;
        if (projectPath is not null)
        {
            yield return projectPath;
            for (var i = 1; i <= 3; i++) yield return projectPath + ".recovery" + i;
        }
    }

    internal static async Task<(string Path, ProjectFile Document)?> FirstValidAsync(
        string? projectPath, CancellationToken token = default)
    {
        foreach (var path in CandidatePaths(projectPath)
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc))
        {
            if (!File.Exists(path)) continue;
            try
            {
                var document = await ProjectFileService.ReadAsync(path, token);
                // Structural JSON validity is necessary but not sufficient:
                // restoration must also be able to construct every sequence,
                // clip and media record before offering the snapshot.
                ProjectFileService.ToModel(document, path);
                return (path, document);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException
                or UnauthorizedAccessException or JsonException or
                ArgumentException or InvalidOperationException)
            {
                DiagnosticsLog.Write("Recovery candidate rejected", ex);
            }
        }
        return null;
    }
}

/// <summary>Bounded local diagnostics; no network transmission or telemetry.</summary>
internal static class DiagnosticsLog
{
    private static readonly object Gate = new();
    private static string Folder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "Diagnostics");
    internal static string LogFile => Path.Combine(Folder, "editor.log");

    private static readonly Dictionary<string, (DateTime Last, int Suppressed)> Ignored = new();
    private static readonly TimeSpan IgnoredWindow = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Record an error that is deliberately not shown or rethrown (cleanup,
    /// best-effort background work), so silent failures stay diagnosable.
    /// Throttled per context: the first occurrence is logged with its stack,
    /// then at most once a minute with a count of the ones skipped.
    /// </summary>
    internal static void LogIgnored(string context, Exception error)
    {
        if (error is OperationCanceledException) return;
        int skipped;
        lock (Ignored)
        {
            var now = DateTime.UtcNow;
            if (Ignored.TryGetValue(context, out var entry) && now - entry.Last < IgnoredWindow)
            {
                Ignored[context] = (entry.Last, entry.Suppressed + 1);
                return;
            }
            skipped = entry.Suppressed;
            if (Ignored.Count > 500) Ignored.Clear();
            Ignored[context] = (now, 0);
        }
        Write(skipped > 0 ? $"Ignored: {context} (+{skipped} similar in the last minute)"
            : $"Ignored: {context}", error, includeStack: skipped == 0);
    }

    internal static void Write(string context, Exception? error = null,
        bool includeStack = false)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Folder);
                if (File.Exists(LogFile) && new FileInfo(LogFile).Length > 2_000_000)
                {
                    File.Move(LogFile, Path.Combine(Folder, "editor.previous.log"), true);
                }
                var detail = error is null ? "" :
                    " • " + error.GetType().Name + ": " +
                    error.Message.Replace('\r', ' ').Replace('\n', ' ');
                var stack = includeStack && error is not null ? StackText(error) : "";
                File.AppendAllText(LogFile,
                    $"{DateTimeOffset.UtcNow:O} • {context}{detail}\n{stack}");
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Indented stack and inner exceptions, bounded so one failure cannot flood the log.</summary>
    private static string StackText(Exception error)
    {
        var builder = new StringBuilder();
        var current = error;
        for (var depth = 0; current is not null && depth < 4; depth++, current = current.InnerException)
        {
            if (depth > 0)
                builder.Append("    inner ").Append(current.GetType().Name).Append(": ")
                    .Append(current.Message.Replace('\r', ' ').Replace('\n', ' ')).Append('\n');
            foreach (var line in (current.StackTrace ?? "").Split('\n').Take(40))
                if (line.Trim().Length > 0)
                    builder.Append("    ").Append(line.Trim()).Append('\n');
        }
        return builder.Length > 8000 ? builder.ToString(0, 8000) + "    ...\n" : builder.ToString();
    }

    internal static string Report(string? path, string? recoveryPath,
        IEnumerable<string> warnings)
    {
        var builder = new StringBuilder();
        builder.AppendLine("CrypticVideo local diagnostics")
            .AppendLine("UTC: " + DateTimeOffset.UtcNow.ToString("O"))
            .AppendLine("App: " + typeof(RecoveryJournal).Assembly.GetName().Version)
            .AppendLine("OS: " + System.Runtime.InteropServices.RuntimeInformation.OSDescription)
            .AppendLine("Runtime: " + Environment.Version)
            .AppendLine("Project: " + (path ?? "(untitled)"))
            .AppendLine("Autosave: " + (recoveryPath ?? "(none)"))
            .AppendLine("Warnings:");
        foreach (var warning in warnings.Take(200))
            builder.AppendLine(" • " + warning);
        builder.AppendLine().AppendLine("Local diagnostic log:")
            .AppendLine(File.Exists(LogFile) ?
                File.ReadAllText(LogFile) : "(no log)");
        return builder.ToString();
    }
}
