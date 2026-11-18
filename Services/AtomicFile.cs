using System.Text;

namespace CrypticVideo.Services;

/// <summary>
/// Crash-safe replacement of small files (settings, presets, history).
///
/// File.WriteAllText truncates the target first, so a crash, kill or power
/// cut mid-write leaves an empty or half-written file and the setting is
/// lost. Here the new contents go to a uniquely named temporary file in the
/// same folder, are flushed to disk, and then replace the target in one
/// rename. Readers see either the old file or the new one, never a mix.
/// </summary>
internal static class AtomicFile
{
    /// <summary>UTF-8 without a byte-order mark, like File.WriteAllText.</summary>
    private static readonly Encoding DefaultEncoding = new UTF8Encoding(false);

    public static void WriteAllText(string path, string contents, Encoding? encoding = null)
    {
        var temp = Prepare(path);
        try
        {
            using (var stream = OpenTemp(temp))
            {
                Write(stream, contents, encoding);
                stream.Flush(flushToDisk: true);
            }
            Replace(temp, path);
        }
        finally { TryDelete(temp); }
    }

    public static async Task WriteAllTextAsync(string path, string contents,
        CancellationToken token = default, Encoding? encoding = null)
    {
        var temp = Prepare(path);
        try
        {
            await WriteFlushedAsync(temp, contents, token, encoding);
            token.ThrowIfCancellationRequested();
            Replace(temp, path);
        }
        finally { TryDelete(temp); }
    }

    /// <summary>
    /// Write a new file and force it to disk before returning. For callers
    /// that do their own rename (project save, with backup rotation in
    /// between): without the flush, a power cut after the rename can leave
    /// the renamed file empty.
    /// </summary>
    public static async Task WriteFlushedAsync(string path, string contents,
        CancellationToken token = default, Encoding? encoding = null)
    {
        await using var stream = OpenTemp(path);
        await stream.WriteAsync(Encode(contents, encoding), token);
        await stream.FlushAsync(token);
        stream.Flush(flushToDisk: true);
    }

    /// <summary>
    /// The rename fails while anything holds the target open without delete
    /// sharing: a virus scanner, a backup tool, another editor instance
    /// reading its settings. Those holds last milliseconds, so retry briefly
    /// (about 0.3 s at most) before reporting the failure.
    /// </summary>
    private static void Replace(string temp, string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 4 &&
                ex is IOException or UnauthorizedAccessException && File.Exists(temp))
            {
                Thread.Sleep(20 << attempt);
            }
        }
    }

    private static string Prepare(string path)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        // Same folder, so the final rename never crosses volumes. A unique
        // name keeps two writers (or two editor instances) apart.
        return full + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
    }

    private static FileStream OpenTemp(string temp) =>
        new(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 16 * 1024, FileOptions.Asynchronous);

    private static void Write(FileStream stream, string contents, Encoding? encoding) =>
        stream.Write(Encode(contents, encoding));

    /// <summary>Includes the encoding's preamble, as File.WriteAllText does.</summary>
    private static byte[] Encode(string contents, Encoding? encoding)
    {
        encoding ??= DefaultEncoding;
        var preamble = encoding.GetPreamble();
        var body = encoding.GetBytes(contents);
        if (preamble.Length == 0) return body;
        var all = new byte[preamble.Length + body.Length];
        preamble.CopyTo(all, 0);
        body.CopyTo(all, preamble.Length);
        return all;
    }

    private static void TryDelete(string temp)
    {
        try { if (File.Exists(temp)) File.Delete(temp); }
        catch (IOException) { }                 // Locked by a scanner; removed next time.
        catch (UnauthorizedAccessException) { }
    }
}
