using System.Security.Cryptography;

namespace CrypticVideo.Services;

/// <summary>Reject a probe if the destination changed between inspection
/// and publication. This is a fast filesystem identity, not a content hash.</summary>
internal readonly record struct MediaSourceFileStamp(string Path, long Size, long LastWriteTicks, string? SampleHash = null)
{
    public static MediaSourceFileStamp Capture(string path)
    {
        var info = new FileInfo(System.IO.Path.GetFullPath(path));
        if (!info.Exists) throw new FileNotFoundException("Media disappeared during inspection.", path);
        return new MediaSourceFileStamp(info.FullName, info.Length, info.LastWriteTimeUtc.Ticks);
    }

    // Persistent products add a bounded content fingerprint. Small sources
    // are read completely; large sources sample evenly spaced windows.
    // Ordinary metadata-only probe callers retain their original cost.
    public static MediaSourceFileStamp CapturePersistent(string path)
    {
        var stamp = Capture(path);
        using var file = new FileStream(stamp.Path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
        if (file.Length != stamp.Size) throw new IOException("Source changed during fingerprinting.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[4096];
        if (stamp.Size <= 5L * buffer.Length)
        {
            long remaining = stamp.Size;
            while (remaining > 0)
            {
                int count = (int)Math.Min(remaining, buffer.Length);
                file.ReadExactly(buffer.AsSpan(0, count));
                hash.AppendData(buffer, 0, count);
                remaining -= count;
            }
        }
        else
        {
            long span = stamp.Size - buffer.Length;
            for (int i = 0; i < 5; i++)
            {
                file.Position = (span / 4) * i + (i == 4 ? span % 4 : 0);
                file.ReadExactly(buffer);
                hash.AppendData(buffer);
            }
        }
        if (!stamp.Matches(path)) throw new IOException("Source changed during fingerprinting.");
        return stamp with { SampleHash = Convert.ToHexString(hash.GetHashAndReset()) };
    }

    public bool Matches(string path)
    {
        try
        {
            var now = SampleHash is null ? Capture(path) : CapturePersistent(path);
            return string.Equals(Path, now.Path, StringComparison.OrdinalIgnoreCase) &&
                Size == now.Size && LastWriteTicks == now.LastWriteTicks && SampleHash == now.SampleHash;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
