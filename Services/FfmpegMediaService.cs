using System.Diagnostics;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Runs local FFmpeg tools without a shell, keeping media paths safe.</summary>
internal static class FfmpegMediaService
{
    public const int PreviewWidth = 960;
    public const int PreviewHeight = 540;
    public const int PreviewFps = 30;
    public const int FrameByteCount = PreviewWidth * PreviewHeight * 4;
    // A failed GPU attempt is remembered per source, so unsupported codecs or
    // drivers don't trigger repeated startup failures on every trim/seek.
    private static readonly ConcurrentDictionary<string, byte> UnavailableGpuSources =
        new(StringComparer.OrdinalIgnoreCase);

    public static bool CanUseD3D11(string path) =>
        OperatingSystem.IsWindows() && !UnavailableGpuSources.ContainsKey(path);

    public static void RememberGpuFailure(string path) => UnavailableGpuSources[path] = 1;

    public static void RetryGpuDevices() => UnavailableGpuSources.Clear();

    public static string FindTool(string tool)
    {
        var executable = tool.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? tool : tool + ".exe";
        var directories = new List<string>();
        var configured = Environment.GetEnvironmentVariable("CRYPTICVIDEO_FFMPEG_DIR");
        if (!string.IsNullOrWhiteSpace(configured)) directories.Add(configured);
        directories.Add(AppContext.BaseDirectory);
        directories.Add(Path.Combine(AppContext.BaseDirectory, "ffmpeg"));
        directories.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));

        foreach (var directory in directories)
        {
            try
            {
                var candidate = Path.Combine(directory.Trim().Trim('"'), executable);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }

        throw new FileNotFoundException(
            $"Cannot find {executable}. Install FFmpeg and add its bin directory to PATH, " +
            "or set CRYPTICVIDEO_FFMPEG_DIR to the directory containing ffmpeg.exe and ffprobe.exe.");
    }

    public static async Task<MediaAsset> ProbeAsync(string path, CancellationToken cancellationToken = default)
    {
        var info = NewProcess(FindTool("ffprobe"));
        foreach (var argument in new[] { "-v", "error", "-show_format", "-show_streams", "-of", "json", path })
            info.ArgumentList.Add(argument);

        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start ffprobe.");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var json = await stdout;
        var error = await stderr;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"ffprobe failed for {Path.GetFileName(path)}: {error.Trim()}");

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var duration = 0.0;
        if (root.TryGetProperty("format", out var format))
            duration = GetNumber(format, "duration");

        bool video = false, audio = false;
        int width = 0, height = 0;
        double fps = 0;
        if (root.TryGetProperty("streams", out var streams))
        {
            foreach (var stream in streams.EnumerateArray())
            {
                var type = GetString(stream, "codec_type");
                if (type == "audio") audio = true;
                if (type != "video" || video) continue;
                video = true;
                width = (int)GetNumber(stream, "width");
                height = (int)GetNumber(stream, "height");
                var fraction = GetString(stream, "avg_frame_rate");
                fps = ParseRate(fraction);
                duration = Math.Max(duration, GetNumber(stream, "duration"));
            }
        }

        if (!audio && !video)
            throw new InvalidOperationException("No supported video or audio streams were found.");
        if (!(duration > 0) || !double.IsFinite(duration))
            throw new InvalidOperationException("Media has no usable finite duration (live streams are not supported).");

        return new MediaAsset
        {
            FilePath = path,
            DurationSeconds = duration,
            HasVideo = video,
            HasAudio = audio,
            Width = width,
            Height = height,
            FramesPerSecond = fps
        };
    }

    private static double GetNumber(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value)) return 0;
        if (value.ValueKind == JsonValueKind.Number) return value.TryGetDouble(out var result) ? result : 0;
        return double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? number : 0;
    }

    private static string GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) ? value.ToString() : "";

    private static double ParseRate(string value)
    {
        var parts = value.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var numerator) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var denominator) &&
            denominator > 0)
            return numerator / denominator;
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) ? rate : 0;
    }

    private static ProcessStartInfo NewProcess(string executable) => new()
    {
        FileName = executable,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        RedirectStandardInput = false
    };

    public static Process StartVideo(string path, double seekSeconds, double durationSeconds,
        bool singleFrame, ClipEffects? effects = null,
        VideoDecodeBackend backend = VideoDecodeBackend.Software)
    {
        if (backend == VideoDecodeBackend.Direct3D11 && !OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("D3D11 video decoding requires Windows.");

        var info = NewProcess(FindTool("ffmpeg"));
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin" })
            info.ArgumentList.Add(arg);

        if (backend == VideoDecodeBackend.Direct3D11)
        {
            // Keep the decoder's output in D3D11 GPU surfaces. This prevents
            // FFmpeg silently falling back to software decoding while claiming
            // that GPU acceleration was selected. hwdownload below explicitly
            // transfers to CPU memory for the Avalonia BGRA bitmap.
            foreach (var arg in new[] {
                "-hwaccel", "d3d11va", "-hwaccel_output_format", "d3d11"
            })
                info.ArgumentList.Add(arg);
        }

        foreach (var arg in new[] { "-ss", Format(seekSeconds), "-i", path, "-an", "-sn", "-dn" })
            info.ArgumentList.Add(arg);

        // D3D11 hardware frames need a transfer before software filters can
        // apply clip transforms, letterboxing and BGRA conversion. NV12 and
        // P010 cover ordinary 8-bit and 10-bit Windows hardware-decoded video.
        var download = backend == VideoDecodeBackend.Direct3D11 ?
            "hwdownload,format=nv12|p010le," : "";
        var normalise = $"{download}fps={PreviewFps},scale={PreviewWidth}:{PreviewHeight}:force_original_aspect_ratio=decrease," +
                        $"pad={PreviewWidth}:{PreviewHeight}:(ow-iw)/2:(oh-ih)/2";
        if (effects is not null && effects.HasVideoTransform)
        {
            // First normalise the source image to the monitor's aspect ratio,
            // then rotate/scale it, and overlay on a BLACK monitor canvas.
            // Using an overlay (instead of cropping the enlarged image) lets
            // negative/positive offsets reveal black space naturally.
            var angle = Signed(Math.Clamp(effects.RotationDegrees, -180, 180) * Math.PI / 180);
            var zoom = Signed(Math.Clamp(effects.Zoom, 0.25, 4));
            var x = Signed(Math.Clamp(effects.PositionX, -PreviewWidth, PreviewWidth));
            var y = Signed(Math.Clamp(effects.PositionY, -PreviewHeight, PreviewHeight));
            var preset = ClipEffectFilterBuilder.Preset(effects.EffectPreset);
            var rotation = Math.Abs(effects.RotationDegrees) > .0001
                ? $",rotate=a={angle}:ow=rotw({angle}):oh=roth({angle}):c=none"
                : "";
            var scaling = Math.Abs(effects.Zoom - 1) > .0001
                ? $",scale=w=trunc(iw*{zoom}):h=trunc(ih*{zoom})"
                : "";
            var opacity = effects.Opacity < .99999
                ? $",colorchannelmixer=aa={Signed(Math.Clamp(effects.Opacity, 0, 1))}"
                : "";
            var graph =
                $"[0:v]{normalise},setsar=1,format=rgba{preset}{rotation}{scaling}{opacity}[fg];" +
                $"color=c=black:s={PreviewWidth}x{PreviewHeight}:r={PreviewFps}[bg];" +
                $"[bg][fg]overlay=x=(W-w)/2+({x}):y=(H-h)/2+({y}):shortest=1,format=bgra[v]";
            info.ArgumentList.Add("-filter_complex");
            info.ArgumentList.Add(graph);
            info.ArgumentList.Add("-map");
            info.ArgumentList.Add("[v]");
        }
        else
        {
            // Preserve the existing lightweight path when transform is identity.
            info.ArgumentList.Add("-vf");
            info.ArgumentList.Add(normalise);
        }
        info.ArgumentList.Add("-pix_fmt");
        info.ArgumentList.Add("bgra");
        info.ArgumentList.Add("-f");
        info.ArgumentList.Add("rawvideo");
        if (singleFrame)
        {
            info.ArgumentList.Add("-frames:v");
            info.ArgumentList.Add("1");
        }
        else
        {
            info.ArgumentList.Add("-t");
            info.ArgumentList.Add(Format(durationSeconds));
        }
        info.ArgumentList.Add("pipe:1");
        return Process.Start(info) ?? throw new InvalidOperationException("Could not start FFmpeg video decoder.");
    }

    public static Process StartAudio(string path, double seekSeconds, double durationSeconds,
        double volumeDb = 0)
    {
        var info = NewProcess(FindTool("ffmpeg"));
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-ss", Format(seekSeconds),
            "-i", path, "-vn", "-sn", "-dn" })
            info.ArgumentList.Add(arg);
        if (Math.Abs(volumeDb) > 0.0001)
        {
            info.ArgumentList.Add("-af");
            info.ArgumentList.Add($"volume={Signed(Math.Clamp(volumeDb, -60, 12))}dB");
        }
        foreach (var arg in new[] { "-ar", "48000", "-ac", "2",
            "-acodec", "pcm_s16le", "-t", Format(durationSeconds), "-f", "s16le", "pipe:1" })
            info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new InvalidOperationException("Could not start FFmpeg audio decoder.");
    }

    public static async Task<byte[]?> DecodeStillAsync(string path, double seconds,
        CancellationToken token, ClipEffects? effects = null,
        PreviewDecodeMode mode = PreviewDecodeMode.Auto)
    {
        if (mode == PreviewDecodeMode.Auto && CanUseD3D11(path))
        {
            try
            {
                var pixels = await DecodeStillAttemptAsync(path, seconds, token,
                    effects, VideoDecodeBackend.Direct3D11);
                if (pixels is not null) return pixels;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                RememberGpuFailure(path);
                // A GPU/driver/filter failure must not break frame stepping.
            }
        }
        return await DecodeStillAttemptAsync(path, seconds, token,
            effects, VideoDecodeBackend.Software);
    }

    private static async Task<byte[]?> DecodeStillAttemptAsync(
        string path, double seconds, CancellationToken token,
        ClipEffects? effects, VideoDecodeBackend backend)
    {
        using var process = StartVideo(path, seconds, 0, singleFrame: true,
            effects: effects, backend: backend);
        var stderr = process.StandardError.ReadToEndAsync();
        byte[]? pixels = new byte[FrameByteCount];
        try
        {
            try { await process.StandardOutput.BaseStream.ReadExactlyAsync(pixels, token); }
            catch (EndOfStreamException) { pixels = null; }
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0)
                throw new InvalidOperationException(
                    $"FFmpeg {backend} still-frame decode failed: {(await stderr).Trim()}");
            return pixels;
        }
        finally
        {
            Kill(process);
            try { await stderr; }
            catch (IOException) { /* A canceled decoder may close its error pipe. */ }
        }
    }

    public static void Kill(Process? process)
    {
        if (process is null) return;
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static string Signed(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
    private static string Format(double value) => Math.Max(0, value).ToString("0.######", CultureInfo.InvariantCulture);
}
