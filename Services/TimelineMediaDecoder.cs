using System.Diagnostics;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Reads small, seekable portions of original media. No fake waveform data:
/// peaks are calculated from real decoded mono PCM samples, and thumbnails
/// come from actual decoded video frames. All decoding occurs off the UI thread.
/// </summary>
internal static class TimelineMediaDecoder
{
    public const int ThumbnailWidth = 160;
    public const int ThumbnailHeight = 90;
    public const int ThumbnailFrameBytes = ThumbnailWidth * ThumbnailHeight * 4;
    public const int ThumbnailsPerChunk = 8;
    public const double ThumbnailSeconds = 1.0;
    public const double VideoChunkSeconds = ThumbnailsPerChunk * ThumbnailSeconds;

    public const int WaveformSampleRate = 8000;
    public const int PeaksPerSecond = 20;
    public const int SamplesPerPeak = WaveformSampleRate / PeaksPerSecond;
    public const int WaveformChunkSeconds = 20;
    public const int PeaksPerChunk = WaveformChunkSeconds * PeaksPerSecond;

    /// <summary>
    /// Fast single-clip thumbnail: seek to its actual SourceIn and decode
    /// precisely ONE frame. The normal filmstrip path reads eight frames
    /// per source chunk and remains available as an explicit option.
    /// </summary>
    public static async Task<byte[]> ReadVideoFrameAsync(
        string filePath, double sourceSeconds, CancellationToken token)
    {
        var info = NewStartInfo();
        if (GraphicOverlayService.IsImageFile(filePath))
        {
            info.ArgumentList.Add("-i");
            info.ArgumentList.Add(filePath);
        }
        else
        {
            info.ArgumentList.Add("-ss");
            info.ArgumentList.Add(Invariant(sourceSeconds));
            info.ArgumentList.Add("-i");
            info.ArgumentList.Add(filePath);
        }
        foreach (var arg in new[]
        {
            "-map", "0:v:0", "-an", "-sn", "-dn",
            "-vf", $"scale={ThumbnailWidth}:{ThumbnailHeight}:force_original_aspect_ratio=decrease," +
                   $"pad={ThumbnailWidth}:{ThumbnailHeight}:(ow-iw)/2:(oh-ih)/2,setsar=1",
            "-pix_fmt", "bgra", "-frames:v", "1",
            "-f", "rawvideo", "pipe:1"
        })
            info.ArgumentList.Add(arg);

        await using var child = await ChildProcess.StartScheduledAsync(info, "the FFmpeg thumbnail decoder", token,
            GlobalResourceManager.Priority.Visible);
        token = child.ExecutionToken;
        var process = child.Process;
        var errors = child.Errors;
        var frame = new byte[ThumbnailFrameBytes];
        await process.StandardOutput.BaseStream.ReadExactlyAsync(frame, token);
        await process.WaitForExitAsync(token);
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"FFmpeg thumbnail decode failed: {(await errors).Trim()}");
        return frame;
    }

    /// <summary>Read the actual pre-qualifier raster at delivery canvas scale,
    /// in the same 16-bit RGB representation used by the software qualifier.
    /// PAM describes dimensions after aspect-preserving scale; no guess from
    /// metadata or unbounded pipe read is necessary.</summary>
    internal static async Task<SecondaryQualifierRaster> ReadQualifierRasterAsync(
        string filePath, double sourceSeconds, string filter, CancellationToken token)
    {
        var info = NewStartInfo();
        var filterFile = Path.Combine(Path.GetTempPath(), "cv-qualifier-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            await File.WriteAllTextAsync(filterFile, filter + ",format=rgba64be",
                new System.Text.UTF8Encoding(false), token);
            foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-filter_threads", "2" })
                info.ArgumentList.Add(arg);
            if (!GraphicOverlayService.IsImageFile(filePath))
                foreach (var arg in new[] { "-ss", Invariant(sourceSeconds) }) info.ArgumentList.Add(arg);
            foreach (var arg in new[] { "-i", filePath, "-map", "0:v:0", "-an", "-sn", "-dn",
                "-/vf", filterFile, "-frames:v", "1", "-c:v", "pam", "-pix_fmt", "rgba64be",
                "-f", "image2pipe", "pipe:1" })
                info.ArgumentList.Add(arg);
            await using var child = await ChildProcess.StartScheduledAsync(info, "Qualifier raster decoder",
                token, GlobalResourceManager.Priority.Visible, executionLimit: TimeSpan.FromSeconds(45));
            var raster = await SecondaryQualifierRaster.ReadPamAsync(child.Process.StandardOutput.BaseStream, child.ExecutionToken);
            await child.WaitForSuccessAsync("Qualifier raster decode failed", child.ExecutionToken);
            return raster;
        }
        finally { try { File.Delete(filterFile); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    public static async Task<byte[][]> ReadVideoChunkAsync(
        string filePath, int chunk, CancellationToken token)
    {
        var start = chunk * VideoChunkSeconds;
        var info = NewStartInfo();
        if (GraphicOverlayService.IsImageFile(filePath))
        {
            // A picture has no temporal source offset. Loop it at one frame
            // per second instead of seeking an unbounded pseudo-duration.
            foreach (var arg in new[] { "-loop", "1", "-framerate", "1",
                         "-i", filePath })
                info.ArgumentList.Add(arg);
        }
        else
        {
            foreach (var arg in new[] { "-ss", Invariant(start), "-i", filePath })
                info.ArgumentList.Add(arg);
        }
        foreach (var arg in new[]
        {
            "-map", "0:v:0", "-an", "-sn", "-dn",
            "-t", Invariant(VideoChunkSeconds),
            "-vf", $"fps=1,scale={ThumbnailWidth}:{ThumbnailHeight}:force_original_aspect_ratio=decrease," +
                   $"pad={ThumbnailWidth}:{ThumbnailHeight}:(ow-iw)/2:(oh-ih)/2,setsar=1",
            "-pix_fmt", "bgra", "-frames:v", ThumbnailsPerChunk.ToString(),
            "-f", "rawvideo", "pipe:1"
        })
            info.ArgumentList.Add(arg);

        await using var child = await ChildProcess.StartScheduledAsync(info, "the FFmpeg thumbnail decoder", token,
            GlobalResourceManager.Priority.Visible);
        token = child.ExecutionToken;
        var process = child.Process;
        var errors = child.Errors;
        var frames = new List<byte[]>(ThumbnailsPerChunk);
        while (frames.Count < ThumbnailsPerChunk)
        {
            var pixels = new byte[ThumbnailFrameBytes];
            try
            {
                await process.StandardOutput.BaseStream.ReadExactlyAsync(pixels, token);
                frames.Add(pixels);
            }
            catch (EndOfStreamException) { break; } // Short source near end.
        }

        await process.WaitForExitAsync(token);
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"FFmpeg thumbnail decode failed: {(await errors).Trim()}");
        return frames.ToArray();
    }

    public static async Task<float[]> ReadAudioChunkAsync(
        string filePath, int chunk, CancellationToken token)
    {
        var start = chunk * WaveformChunkSeconds;
        var info = NewStartInfo();
        foreach (var arg in new[]
        {
            "-ss", Invariant(start), "-i", filePath,
            "-map", "0:a:0", "-vn", "-sn", "-dn",
            "-t", Invariant(WaveformChunkSeconds),
            "-ac", "1", "-ar", WaveformSampleRate.ToString(),
            "-acodec", "pcm_s16le", "-f", "s16le", "pipe:1"
        })
            info.ArgumentList.Add(arg);

        await using var child = await ChildProcess.StartScheduledAsync(info, "the FFmpeg waveform decoder", token,
            GlobalResourceManager.Priority.Visible);
        token = child.ExecutionToken;
        var process = child.Process;
        var errors = child.Errors;
        var peaks = new float[PeaksPerChunk];
        var pcm = new byte[16384];
        var bucket = 0;
        var samplesInBucket = 0;
        var maximum = 0;
        var haveByte = false;
        byte low = 0;

        // Drain stdout through EOF even after collecting the expected
        // number of peaks, otherwise FFmpeg could block on a full pipe
        // when a codec emits trailing/padded PCM.
        while (true)
        {
            var count = await process.StandardOutput.BaseStream.ReadAsync(pcm, token);
            if (count == 0) break;
            for (var i = 0; i < count && bucket < peaks.Length; i++)
            {
                if (!haveByte)
                {
                    low = pcm[i];
                    haveByte = true;
                    continue;
                }

                var sample = unchecked((short)(low | (pcm[i] << 8)));
                var amplitude = Math.Abs((int)sample);
                haveByte = false;
                if (amplitude > maximum) maximum = amplitude;
                if (++samplesInBucket == SamplesPerPeak)
                {
                    peaks[bucket++] = Math.Min(1f, maximum / 32768f);
                    maximum = samplesInBucket = 0;
                }
            }
        }

        if (bucket < peaks.Length && samplesInBucket > 0)
            peaks[bucket] = Math.Min(1f, maximum / 32768f);
        await process.WaitForExitAsync(token);
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"FFmpeg waveform decode failed: {(await errors).Trim()}");
        return peaks;
    }

    private static ProcessStartInfo NewStartInfo() => new()
    {
        FileName = FfmpegMediaService.FindTool("ffmpeg"),
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };

    private static string Invariant(double seconds) =>
        Math.Max(0, seconds).ToString("0.######",
            System.Globalization.CultureInfo.InvariantCulture);
}
