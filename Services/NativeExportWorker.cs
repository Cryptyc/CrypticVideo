using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace CrypticVideo.Services;

/// <summary>One in-flight frame, timestamp/uniforms only. Isolates all native
/// driver calls (including open, finish and disposal) from the editor.
/// A watchdog deadline covers every handshake, frame and shutdown.</summary>
internal static class NativeExportWorker
{
    internal const string Argument = "--native-export-worker";
    private const int Magic = 0x43564541; // CVEA: extended ordered-effect descriptors
    private const byte Ack = 0xAC;
    private static readonly TimeSpan OperationLimit = TimeSpan.FromSeconds(45);

    internal static bool IsMode(string[] args) =>
        args.Length == 1 && args[0] == Argument;

    internal static ProcessStartInfo CreateStartInfo()
    {
        var host = Environment.ProcessPath ??
            throw new NotSupportedException("Cannot locate native export worker host.");
        var info = new ProcessStartInfo
        {
            FileName = host, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new System.Text.UTF8Encoding(false)
        };
        // Both the editor and the opt-in test executable dispatch this mode.
        // Framework-dependent 'dotnet app.dll' launches need the entry DLL.
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Assembly.GetEntryAssembly()?.Location ??
                throw new NotSupportedException("Cannot locate worker entry assembly."));
        info.ArgumentList.Add(Argument);
        return info;
    }

    internal static byte[] Header(IReadOnlyList<string> paths, int width, int height,
        string output, bool hevc, int numerator, int denominator, int bitrate, long count,
        int hdrProfile=0,int cll=0,int fall=0)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(paths.Count);
            writer.Write(width); writer.Write(height);
            writer.Write(output); writer.Write(hevc);
            writer.Write(numerator); writer.Write(denominator);
            writer.Write(bitrate); writer.Write(count);
            writer.Write(hdrProfile); writer.Write(cll); writer.Write(fall);
            foreach (var path in paths) writer.Write(path);
        }
        return stream.ToArray();
    }

    internal static byte[] Frame(double[] times, GpuLayerConstants[] layers)
    {
        if (times.Length != layers.Length ||
            times.Length is < 1 or > GpuCompositePlan.MaximumStages)
            throw new ArgumentException("Invalid worker stage count.");
        var timeBytes = MemoryMarshal.AsBytes(times.AsSpan());
        var layerBytes = MemoryMarshal.AsBytes(layers.AsSpan());
        var result = new byte[timeBytes.Length + layerBytes.Length];
        timeBytes.CopyTo(result.AsSpan());
        layerBytes.CopyTo(result.AsSpan(timeBytes.Length));
        return result;
    }

    internal static async Task EncodeAsync(GpuCompositePlan plan, RenderSequence sequence,
        ExportSettings settings, string path, long count,
        IProgress<RenderProgress>? progress, CancellationToken token)
    {
        using var measure = RendererProfiler.Measure("Native D3D11/NVENC export wall");
        await using var child = await ChildProcess.StartScheduledAsync(CreateStartInfo(),
            "Isolated native GPU export", token, GlobalResourceManager.Priority.Normal,
            cpu: 2, disk: 2).ConfigureAwait(false);
        var process = child.Process;
        var input = process.StandardInput.BaseStream;
        var output = process.StandardOutput.BaseStream;
        try
        {
            await ExchangeAsync(Header(plan.SourcePaths, settings.Width, settings.Height, path,
                settings.Codec == ExportVideoCodec.Hevc, sequence.FrameRate.Numerator,
                sequence.FrameRate.Denominator, settings.VideoBitrateKbps, count,
                (int)plan.NativeHdrProfile, sequence.ColourSettings?.ExportMaxCll ?? 0,
                sequence.ColourSettings?.ExportMaxFall ?? 0),
                input, output, process, child.ExecutionToken).ConfigureAwait(false);
            var report = Stopwatch.StartNew();
            for (long index = 0; index < count; index++)
            {
                child.ThrowIfStopped();
                var (times, layers) = plan.EvaluateExport(index, sequence.FrameRate);
                await ExchangeAsync(Frame(times, layers), input, output, process,
                    child.ExecutionToken).ConfigureAwait(false);
                if (report.ElapsedMilliseconds >= 250 || index + 1 == count)
                {
                    progress?.Report(new RenderProgress(.85 * (index + 1d) / count,
                        $"Native GPU video: frame {index + 1:N0} / {count:N0}"));
                    report.Restart();
                }
            }
            // EOF is explicit commit permission. A truncated input or parent
            // death during the frame loop never finalizes a delivery.
            child.ThrowIfStopped();
            process.StandardInput.Close();
            using var finish = CancellationTokenSource.CreateLinkedTokenSource(child.ExecutionToken);
            finish.CancelAfter(OperationLimit);
            using var killOnFinishTimeout = finish.Token.Register(() => ChildProcess.Kill(process));
            try
            {
                await ReadAckAsync(output, finish.Token).ConfigureAwait(false);
                await process.WaitForExitAsync(finish.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when ((ex is IOException or OperationCanceledException) &&
                finish.IsCancellationRequested && !child.ExecutionToken.IsCancellationRequested)
            {
                throw new TimeoutException("Native GPU worker did not finish and exit.");
            }
            var errors = await child.Errors.ConfigureAwait(false);
            child.ThrowIfStopped();
            if (process.ExitCode != 0)
                throw new InvalidOperationException(ChildProcess.Failure(
                    $"Native GPU worker exited with {process.ExitCode}", errors));
        }
        catch (IOException ex)
        {
            // Preserve cancellation rather than falling back after the
            // scheduler or user has stopped the worker.
            child.ThrowIfStopped();
            ChildProcess.Kill(process);
            var errors = await child.Errors.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            throw new InvalidOperationException(ChildProcess.Failure(
                "Native GPU worker pipe failed: " + ex.Message, errors), ex);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !child.JobCancelled)
        {
            throw new TimeoutException("Native GPU worker exceeded its execution budget.");
        }
        // ChildProcess disposal kills and joins the child before the export
        // coordinator deletes its temporary files or starts any fallback.
    }

    private static async Task ExchangeAsync(byte[] request, Stream input,
        Stream output, Process process, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(OperationLimit);
        // Redirected anonymous pipes can perform synchronous OS reads even
        // through ReadAsync. Kill the worker on deadline to unblock them.
        using var killOnTimeout = deadline.Token.Register(() => ChildProcess.Kill(process));
        try
        {
            await input.WriteAsync(request, deadline.Token).ConfigureAwait(false);
            await input.FlushAsync(deadline.Token).ConfigureAwait(false);
            await ReadAckAsync(output, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when ((ex is IOException or OperationCanceledException) &&
            deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException("Native GPU worker stalled on a frame or initialisation.");
        }
    }

    private static async Task ReadAckAsync(Stream output, CancellationToken token)
    {
        var buffer = new byte[1];
        await output.ReadExactlyAsync(buffer, token).ConfigureAwait(false);
        if (buffer[0] != Ack) throw new IOException("Invalid native worker acknowledgement.");
    }

    // Worker is a headless entry point, before Avalonia/normal application
    // startup. Synchronous I/O keeps the D3D11 immediate context on one thread.
    internal static int Run()
    {
        try
        {
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            using var reader = new BinaryReader(input);
            if (reader.ReadInt32() != Magic) throw new InvalidDataException("Invalid native worker protocol.");
            var stages = reader.ReadInt32();
            var width = reader.ReadInt32();
            var height = reader.ReadInt32();
            if (stages is < 1 or > GpuCompositePlan.MaximumStages)
                throw new InvalidDataException("Invalid native worker stage count.");
            var path = reader.ReadString();
            var hevc = reader.ReadBoolean();
            var numerator = reader.ReadInt32();
            var denominator = reader.ReadInt32();
            var bitrate = reader.ReadInt32();
            var count = reader.ReadInt64();
            var hdrProfile = reader.ReadInt32();
            var cll = reader.ReadInt32(); var fall = reader.ReadInt32();
            if (count is < 1 or > int.MaxValue ||
                !new Models.SequenceFrameRate(numerator, denominator).IsValid ||
                bitrate is < 500 or > 120000 || hdrProfile is < 0 or > 2 ||
                (hdrProfile != 0 && !hevc) || cll is < 0 or > 10000 || fall < 0 || fall > cll)
                throw new InvalidDataException("Invalid native worker export settings.");
            var paths = new string[stages];
            for (var i = 0; i < stages; i++) paths[i] = reader.ReadString();
            var renderer = NativeGpuCompositor.OpenPaths(paths, width, height,hdrProfile);
            try
            {
                renderer.BeginExport(path, hevc, numerator, denominator, bitrate,hdrProfile,cll,fall);
                void Ready() { output.WriteByte(Ack); output.Flush(); }
                Ready();
                var times = new double[stages];
                var layers = new GpuLayerConstants[stages];
                for (long index = 0; index < count; index++)
                {
                    input.ReadExactly(MemoryMarshal.AsBytes(times.AsSpan()));
                    input.ReadExactly(MemoryMarshal.AsBytes(layers.AsSpan()));
                    var wait = Stopwatch.StartNew();
                    while (renderer.Render(times, layers, 0, out _) ==
                        NativeGpuCompositor.FrameStatus.Busy)
                    {
                        if (wait.Elapsed > TimeSpan.FromSeconds(5))
                            throw new TimeoutException("Native export frame did not become ready.");
                        Thread.Sleep(10);
                    }
                    renderer.EncodeExportFrame(0, index);
                    Ready();
                }
                if (input.ReadByte() != -1)
                    throw new InvalidDataException("Unexpected data after native export frame count.");
                renderer.FinishExport(count);
            }
            finally { renderer.DisposeUnpooled(); }
            // Acknowledge only after releasing the encoder and decoder resources.
            output.WriteByte(Ack);
            output.Flush();
            return 0;
        }
        catch (Exception ex)
        {
            try { Console.Error.WriteLine(ex); } catch (IOException) { }
            return 1;
        }
    }
}
