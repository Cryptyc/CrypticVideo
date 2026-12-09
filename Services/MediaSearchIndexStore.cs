using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Independent atomically published source components. The first line
/// contains lightweight text tags; the second contains optional vectors or
/// the generated source transcript. Text searches never deserialize vectors.</summary>
internal sealed class MediaSearchIndexStore
{
    internal const int Version = 3;
    private const int MaxBytes = 8 * 1024 * 1024, MaxHeader = 1024 * 1024;
    private const long DefaultBudget = 1024L * 1024 * 1024;
    private const int MaxResident = 64;
    internal static readonly string[] Kinds = { "scene", "visual", "audio", "dialogue" };
    internal static MediaSearchIndexStore Shared { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "MediaSearch", "v3"));
    internal sealed record Header(int Schema, MediaSourceFileStamp Stamp, string Generation,
        string Kind, string Model, IntelligentMediaSearch.Observation[] Items, string Publication);
    internal sealed record Payload(float[]?[]? Vectors = null, SourceTranscript? Transcript = null);
    internal sealed record Component(Header Header, Payload Payload);
    private sealed record Resident(long Size, long Ticks, Header Header, long Access);
    private readonly string _directory;
    private readonly long _budget;
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly object _gate = new();
    private readonly Dictionary<string, Resident> _resident = new(StringComparer.OrdinalIgnoreCase);
    private long _access;
    internal MediaSearchIndexStore(string directory, long budget = DefaultBudget)
    {
        _directory = directory; _budget = budget;
    }

    internal string PathFor(MediaAsset asset, string kind)
    {
        if (!Kinds.Contains(kind)) throw new ArgumentException("Invalid component kind.", nameof(kind));
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            Path.GetFullPath(asset.FilePath).ToUpperInvariant() + "\n" + asset.SourceGeneration)));
        return Path.Combine(_directory, key + "." + kind + ".jsonl");
    }

    internal static bool HeaderValid(Header? h, MediaAsset asset, string kind, MediaSourceFileStamp stamp) =>
        h is not null && h.Schema == Version && h.Generation == asset.SourceGeneration &&
        h.Stamp == stamp && h.Kind == kind && h.Model is { Length: > 0 and <= 128 } &&
        h.Publication is { Length: 32 } && h.Items is { Length: <= 512 } &&
        h.Items.All(i => i is not null && i.Kind == kind && i.Vector is null &&
            i.Text is { Length: <= 2048 } && double.IsFinite(i.Time) && i.Time >= 0 &&
            i.Time <= asset.DurationSeconds + .05) && (kind != "dialogue" || h.Items.Length == 0);

    internal static bool ComponentValid(Component? c, MediaAsset asset, string kind, MediaSourceFileStamp stamp)
    {
        if (c is null || !HeaderValid(c.Header, asset, kind, stamp) || c.Payload is null) return false;
        if (kind == "dialogue")
            return c.Payload.Vectors is null && c.Payload.Transcript is { } t &&
                t.Generation == asset.SourceGeneration && t.RecordingStamp == new TranscriptRecordingStamp(stamp.Size, stamp.LastWriteTicks) &&
                SourceTranscript.Valid(t, asset.DurationSeconds, asset.HasAudio);
        if (c.Payload.Transcript is not null) return false;
        return kind == "visual"
            ? c.Payload.Vectors is { } v && v.Length == c.Header.Items.Length && v.All(x => x is not null && IntelligentMediaSearch.ValidVector(x))
            : c.Payload.Vectors is null;
    }

    internal static Component Create(MediaAsset asset, MediaSourceFileStamp stamp, string kind,
        string model, IntelligentMediaSearch.Observation[] items, SourceTranscript? transcript = null) =>
        new(new Header(Version, stamp, asset.SourceGeneration, kind, model,
            items.Select(i => i with { Vector = null }).ToArray(), Guid.NewGuid().ToString("N")),
            new Payload(kind == "visual" ? items.Select(i => i.Vector).ToArray() : null, transcript));

    private static bool Recoverable(Exception ex) => ex is IOException or UnauthorizedAccessException
        or JsonException or ArgumentException or NotSupportedException;

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.Read | FileShare.Delete, 16384, FileOptions.Asynchronous | FileOptions.SequentialScan);

    internal async Task<Header?> ReadHeaderAsync(MediaAsset asset, string kind,
        MediaSourceFileStamp stamp, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var path = PathFor(asset, kind);
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length > MaxBytes) return null;
            long size = fi.Length, ticks = fi.LastWriteTimeUtc.Ticks;
            lock (_gate)
            {
                if (_resident.TryGetValue(path, out var r) && r.Size == size && r.Ticks == ticks &&
                    HeaderValid(r.Header, asset, kind, stamp))
                {
                    _resident[path] = r with { Access = ++_access };
                    return r.Header;
                }
            }
            using var stream = Open(path);
            if (stream.Length > MaxBytes) return null;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
            if (line is null || line.Length > MaxHeader) return null;
            var h = JsonSerializer.Deserialize<Header>(line);
            if (!HeaderValid(h, asset, kind, stamp)) return null;
            fi.Refresh();
            if (fi.Exists && fi.Length == size && fi.LastWriteTimeUtc.Ticks == ticks)
            {
                lock (_gate)
                {
                    _resident[path] = new(size, ticks, h!, ++_access);
                    if (_resident.Count > MaxResident)
                        _resident.Remove(_resident.MinBy(x => x.Value.Access).Key);
                }
            }
            return h;
        }
        catch (Exception ex) when (Recoverable(ex)) { return null; }
    }

    internal async Task<Component?> ReadAsync(MediaAsset asset, string kind,
        MediaSourceFileStamp stamp, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            using var stream = Open(PathFor(asset, kind));
            if (stream.Length > MaxBytes) return null;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
            if (line is null || line.Length > MaxHeader) return null;
            var h = JsonSerializer.Deserialize<Header>(line);
            if (!HeaderValid(h, asset, kind, stamp)) return null;
            var payload = await reader.ReadLineAsync(token).ConfigureAwait(false);
            if (payload is null) return null;
            var data = JsonSerializer.Deserialize<Payload>(payload);
            var c = data is null ? null : new Component(h!, data);
            return ComponentValid(c, asset, kind, stamp) ? c : null;
        }
        catch (Exception ex) when (Recoverable(ex)) { return null; }
    }

    internal async Task PublishAsync(MediaAsset asset, Component c, CancellationToken token)
    {
        var h = c.Header;
        if (!ComponentValid(c, asset, h.Kind, h.Stamp) || !h.Stamp.Matches(asset.FilePath))
            throw new InvalidDataException("Invalid or stale media analysis.");
        var header = JsonSerializer.Serialize(h);
        var contents = header + "\n" + JsonSerializer.Serialize(c.Payload);
        var bytes = Encoding.UTF8.GetByteCount(contents);
        if (header.Length > MaxHeader || bytes > MaxBytes || bytes > _budget)
            throw new InvalidDataException("Media search component exceeds cache limits.");
        await _writes.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_directory);
            var destination = PathFor(asset, h.Kind);
            // Enforce a process-wide on-disk budget before writing. Only
            // files owned by this cache are eligible for eviction.
            var existing = new DirectoryInfo(_directory).EnumerateFiles("*.jsonl")
                .Where(f => Kinds.Any(k => f.Name.EndsWith("." + k + ".jsonl", StringComparison.Ordinal)) &&
                    f.Name.Length > 64 && f.Name[..64].All(Uri.IsHexDigit)).ToArray();
            long total = existing.Sum(f => f.Length);
            // Remove old generations first when space is needed, oldest publication first.
            foreach (var f in existing.Where(f => !string.Equals(f.FullName, destination, StringComparison.OrdinalIgnoreCase))
                         .OrderBy(f => f.LastWriteTimeUtc))
            {
                if (total + bytes <= _budget) break;
                token.ThrowIfCancellationRequested();
                try { long len = f.Length; f.Delete(); total -= len; lock (_gate) _resident.Remove(f.FullName); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (total + bytes > _budget)
                throw new IOException("Media search cache is full; free disk space or clear the derived cache.");
            var temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temp, contents, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!h.Stamp.Matches(asset.FilePath)) throw new InvalidDataException("Recording changed during analysis.");
                File.Move(temp, destination, overwrite: true);
                lock (_gate) _resident.Remove(destination);
            }
            finally { try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }
        finally { _writes.Release(); }
    }
}
