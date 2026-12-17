using System.Diagnostics;
using System.Text;

namespace CrypticVideo.Services;

/// <summary>Opt-in binary AAF conversion via a locally configured Python/OTIO
/// environment. Never installs software, searches PATH or invokes a shell.
/// The native project and interchange plan remain owned by CrypticVideo.</summary>
internal static class AafInterchangeBridge
{
    private const long MaxBytes = 64L * 1024 * 1024;
    private static readonly byte[] Signature = { 0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1 };
    private const string Script = """
        import sys
        import opentimelineio as otio
        direction, source, destination = sys.argv[1:]
        if direction == "import":
            timeline = otio.adapters.read_from_file(source, adapter_name="AAF",
                                                     media_linker_name="__do_not_link_media")
            otio.adapters.write_to_file(timeline, destination, adapter_name="otio_json")
        elif direction == "export":
            timeline = otio.adapters.read_from_file(source, adapter_name="otio_json",
                                                     media_linker_name="__do_not_link_media")
            otio.adapters.write_to_file(timeline, destination, adapter_name="AAF",
                                        use_empty_mob_ids=True)
        else:
            raise ValueError("Unknown conversion direction")
        """;

    internal static bool IsAaf(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> signature = stackalloc byte[8];
        return stream.Read(signature) == signature.Length && signature.SequenceEqual(Signature);
    }

    public static async Task<string> ImportAsync(string path)
    {
        path = Path.GetFullPath(path);
        CheckSize(path);
        if (!IsAaf(path)) throw new InvalidDataException("Not a supported binary AAF compound file.");
        var directory = Directory.CreateTempSubdirectory("cryptic-aaf-");
        try
        {
            var output = Path.Combine(directory.FullName, "timeline.otio");
            await ConvertAsync("import", path, output);
            CheckSize(output);
            return await File.ReadAllTextAsync(output);
        }
        finally { Cleanup(directory); }
    }

    public static async Task ExportAsync(string path, string otio)
    {
        if (Encoding.UTF8.GetByteCount(otio) > MaxBytes)
            throw new InvalidDataException("AAF exchange timeline exceeds 64 MiB.");
        path = Path.GetFullPath(path);
        var directory = Directory.CreateTempSubdirectory("cryptic-aaf-");
        // Publish in the destination directory only after conversion succeeds.
        string staged = Path.Combine(Path.GetDirectoryName(path)!,
            ".cryptic-aaf-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var input = Path.Combine(directory.FullName, "timeline.otio");
            var output = Path.Combine(directory.FullName, "timeline.aaf");
            await File.WriteAllTextAsync(input, otio, new UTF8Encoding(false));
            await ConvertAsync("export", input, output);
            CheckSize(output);
            if (!IsAaf(output)) throw new InvalidDataException("AAF adapter did not produce a binary compound file.");
            File.Copy(output, staged, overwrite: false);
            File.Move(staged, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(staged); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            Cleanup(directory);
        }
    }

    private static void CheckSize(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length is <= 0 or > MaxBytes)
            throw new InvalidDataException("AAF adapter input/output is missing, empty or exceeds 64 MiB.");
    }

    private static async Task ConvertAsync(string direction, string input, string output)
    {
        var python = Environment.GetEnvironmentVariable("CRYPTICVIDEO_AAF_PYTHON");
        if (string.IsNullOrWhiteSpace(python) || !Path.IsPathFullyQualified(python) ||
            !File.Exists(python) || !string.Equals(Path.GetFileName(python), "python.exe",
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Configure CRYPTICVIDEO_AAF_PYTHON with the absolute path to a trusted Python environment containing opentimelineio and otio-aaf-adapter.");
        var info = new ProcessStartInfo(python)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(output)!
        };
        foreach (var arg in new[] { "-I", "-c", Script, direction, input, output })
            info.ArgumentList.Add(arg);
        info.Environment.Remove("OTIO_PLUGIN_MANIFEST_PATH");
        using var process = new Process { StartInfo = info };
        try
        {
            if (!process.Start()) throw new InvalidOperationException("Could not start AAF adapter.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException("Could not start configured AAF Python environment.", ex);
        }
        // Drain both streams concurrently but retain at most a small diagnostic.
        var stdout = DrainAsync(process.StandardOutput);
        var stderr = DrainAsync(process.StandardError);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new InvalidOperationException("AAF adapter exceeded the two-minute conversion limit.");
        }
        var diagnostic = await stderr;
        await stdout;
        if (process.ExitCode != 0)
            throw new InvalidOperationException("AAF adapter failed: " + diagnostic.Trim());
    }

    private static async Task<string> DrainAsync(StreamReader reader)
    {
        char[] buffer = new char[4096];
        var text = new StringBuilder();
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory())) != 0)
            if (text.Length < 8192) text.Append(buffer, 0, Math.Min(count, 8192 - text.Length));
        return text.ToString();
    }

    private static void Cleanup(DirectoryInfo directory)
    {
        try { directory.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
