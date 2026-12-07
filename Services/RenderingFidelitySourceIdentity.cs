using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Content-addressed, cancelable audit identity. File metadata only keys the
/// bounded performance cache; an independent forced read at completion
/// detects media changed in place, even if size and timestamps are preserved.
/// No paths or source bytes are included in exported reports.
/// </summary>
internal static class RenderingFidelitySourceIdentity
{
    private readonly record struct CacheKey(string Path, long Bytes, long UtcTicks);
    private static readonly ConcurrentDictionary<CacheKey, string> HashCache = new();

    internal static async Task<string> FingerprintAsync(
        RenderSequence sequence, bool forceContentRead, CancellationToken cancellation)
    {
        return await FingerprintPathsAsync(TimelineNestedGraph.LeafInputs(sequence)
            .Select(clip => clip.SourcePath), forceContentRead, cancellation);
    }

    // Explicit cache callers supply the actual decoded inputs, including
    // proxies when appropriate. A batch-local memo avoids hashing the same
    // multi-gigabyte source once per neighboring tile.
    internal static async Task<string> FingerprintPathsAsync(IEnumerable<string> inputs,
        bool forceContentRead, CancellationToken cancellation,
        IDictionary<string, string>? batch = null)
    {
        var paths = inputs.Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase);
        var builder = new StringBuilder();
        foreach (var path in paths)
        {
            cancellation.ThrowIfCancellationRequested();
            if (batch is not null && batch.TryGetValue(path, out var batchHash))
            {
                builder.Append(path).Append('|').Append(batchHash).Append('\n');
                continue;
            }
            var first = new FileInfo(path);
            if (!first.Exists)
                throw new FileNotFoundException(
                    "A source media file is unavailable for the fidelity audit.", path);
            var key = new CacheKey(path, first.Length, first.LastWriteTimeUtc.Ticks);
            if (!forceContentRead && HashCache.TryGetValue(key, out var cached))
            {
                if (batch is not null) batch[path] = cached;
                builder.Append(path).Append('|').Append(cached).Append('\n');
                continue;
            }

            await using var stream = new FileStream(path, FileMode.Open,
                FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1024 * 1024,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan);
            var sha = Convert.ToHexString(
                await SHA256.HashDataAsync(stream, cancellation))
                .ToLowerInvariant();
            first.Refresh();
            if (!first.Exists || first.Length != key.Bytes ||
                first.LastWriteTimeUtc.Ticks != key.UtcTicks)
                throw new IOException(
                    "Source media was modified while the fidelity audit was hashing it.");
            if (HashCache.Count >= 128) HashCache.Clear();
            HashCache[key] = sha;
            if (batch is not null) batch[path] = sha;
            builder.Append(path).Append('|').Append(sha).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    internal static async Task<bool> InputsUnchangedAsync(
        RenderSequence sequence, string initial, CancellationToken cancellation)
    {
        var current = await FingerprintAsync(
            sequence, forceContentRead: true, cancellation);
        return string.Equals(current, initial, StringComparison.Ordinal);
    }
}
