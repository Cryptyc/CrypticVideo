using System.Diagnostics;
using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>One exact transparent composition frame from the same production
/// graph as delivery. The fast browser animation is deliberately separate;
/// this user-requested inspection never silently scales to thumbnail size.</summary>
internal static class MotionFullResolutionPreview
{
    private const int MaxPixels = 33_554_432;
    private const int MaxPngBytes = 160 * 1024 * 1024;
    private static readonly SemaphoreSlim Slot = new(1, 1);

    internal static async Task<byte[]> RenderAsync(TitleGraphic title, SequenceSettings settings,
        double time, CancellationToken token, string? ffmpeg = null)
    {
        if (title.Composition is not { } recipe || !SequenceSettings.IsValid(settings) ||
            (long)settings.Width * settings.Height > MaxPixels || !double.IsFinite(time))
            throw new NotSupportedException("Exact composition inspection requires a bounded authored canvas.");
        await Slot.WaitAsync(token).ConfigureAwait(false);
        string? script = null;
        try
        {
            // Raster preparation can be expensive; do not execute on Avalonia's
            // dispatcher. Capture consumes an immutable detached draft.
            var detached = MotionCompositionService.Detach(title);
            var child = await Task.Run(() => MotionCompositionService.Capture(detached,
                settings, recipe.SourceDuration, "motion-inspect"), token).ConfigureAwait(false);
            var frame = Math.Clamp(SequenceTimecode.FrameAt(Math.Max(0, time), child.FrameRate),
                0L, Math.Max(0, NativeGpuExportService.FrameCount(child) - 1));
            // Slice on the rational frame lattice. The existing window code
            // carries original keys, mask clock and fade lead into the slice.
            child = TimelinePreviewGraph.Slice(child, SequenceTimecode.SecondsAt(frame, child.FrameRate),
                1 / child.FramesPerSecond);
            var output = new ExportSettings("motion-inspection.png", "png",
                settings.Width, settings.Height, 1000);
            var graph = TimelineRenderService.BuildPlainFilterGraph(child, output,
                includeVideo: true, includeAudio: false, transparent: true);
            graph = graph.TrimEnd().TrimEnd(';') + ";[vout]format=rgba[inspect]";
            script = Path.Combine(Path.GetTempPath(), "cv-motion-inspect-" + Guid.NewGuid().ToString("N") + ".ffgraph");
            await File.WriteAllTextAsync(script, graph, token).ConfigureAwait(false);
            using var sources = new NativeGpuExportService.SourceReadLease(child, token);
            var info = new ProcessStartInfo(ffmpeg ?? FfmpegMediaService.FindTool("ffmpeg"))
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin",
                "-filter_complex_threads", "2" }) info.ArgumentList.Add(arg);
            TimelineRenderService.AppendExportInputs(info, child);
            foreach (var arg in new[] { "-/filter_complex", script, "-map", "[inspect]", "-an",
                "-frames:v", "1", "-fps_mode", "passthrough", "-threads", "1",
                "-c:v", "png", "-pix_fmt", "rgba", "-f", "image2pipe", "pipe:1" })
                info.ArgumentList.Add(arg);
            await using var process = await ChildProcess.StartScheduledAsync(info,
                "Full-resolution motion graphics inspection", token, GlobalResourceManager.Priority.Visible,
                cpu: 2, disk: 1, executionLimit: TimeSpan.FromMinutes(2)).ConfigureAwait(false);
            using var data = new MemoryStream();
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var n = await process.Process.StandardOutput.BaseStream.ReadAsync(buffer,
                    process.ExecutionToken).ConfigureAwait(false);
                if (n == 0) break;
                if (data.Length + n > MaxPngBytes)
                    throw new IOException("Composition inspection exceeded its memory allowance.");
                data.Write(buffer, 0, n);
            }
            await process.Process.WaitForExitAsync(process.ExecutionToken).ConfigureAwait(false);
            var errors = await process.Errors.ConfigureAwait(false);
            process.ThrowIfStopped();
            if (process.Process.ExitCode != 0) throw new IOException("Composition inspection failed: " + errors);
            var png = data.ToArray();
            if (png.Length < 33 || !png.AsSpan(0, 8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}) ||
                !png.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
                System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)) != settings.Width ||
                System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)) != settings.Height ||
                png[25] != 6)
                throw new InvalidDataException("Composition inspection lost its resolution or alpha.");
            token.ThrowIfCancellationRequested();
            return png;
        }
        finally
        {
            try { if (script is not null) File.Delete(script); }
            catch (IOException ex) { DiagnosticsLog.LogIgnored("Motion inspection cleanup", ex); }
            catch (UnauthorizedAccessException ex) { DiagnosticsLog.LogIgnored("Motion inspection cleanup", ex); }
            finally { Slot.Release(); }
        }
    }
}
