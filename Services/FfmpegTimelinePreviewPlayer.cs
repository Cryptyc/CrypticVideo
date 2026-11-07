using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using NAudio.Wave;

namespace CrypticVideo.Services;

/// <summary>
/// Bounded realtime FFmpeg timeline compositor. One FFmpeg process produces
/// the layered 960x540 BGRA stream, a second produces the already mixed
/// 48kHz stereo PCM stream. The audio device is started on the same clock
/// edge as the first presented video frame.
///
/// The filter graph is shared with MP4 export, so video layering, transforms,
/// keyframes, gains and fades use the same rendering rules.
/// </summary>
internal sealed class FfmpegTimelinePreviewPlayer : IDisposable
{
    private const int Fps = FfmpegMediaService.PreviewFps;
    private const int FrameBytes = FfmpegMediaService.FrameByteCount;
    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const int BytesPerSample = 2;

    private readonly object _gate = new();
    private CancellationTokenSource? _cancel;
    private Process? _video;
    private Process? _audio;
    private WaveOutEvent? _output;
    private int _generation;
    private bool _playing;

    public event Func<PreviewFrame, Task>? FrameReady;
    public event Action<int, double>? SegmentFinished;
    public event Action<int, string>? PlaybackFailed;
    // Peak readings are taken from the actual post-master, post-limiter PCM
    // buffer consumed by the output device rather than the FFmpeg prebuffer.
    public event Action<int, double, double>? AudioLevels;
    public event Action<int, VideoDecodeBackend, string?>? BackendChanged;

    public int Generation => Volatile.Read(ref _generation);
    public bool IsPlaying { get { lock (_gate) return _playing; } }

    public int Play(RenderSequence sequence, double start,
        PreviewDecodeMode mode)
    {
        Stop();
        var cancellation = new CancellationTokenSource();
        int generation;
        lock (_gate)
        {
            generation = ++_generation;
            _cancel = cancellation;
            _playing = true;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await PlayAsync(sequence, start, mode,
                    generation, cancellation.Token);
            }
            finally
            {
                cancellation.Dispose();
            }
        });
        return generation;
    }

    public void Stop()
    {
        CancellationTokenSource? cancellation;
        Process? video, audio;
        WaveOutEvent? output;
        lock (_gate)
        {
            ++_generation;
            _playing = false;
            cancellation = _cancel;
            _cancel = null;
            video = _video;
            audio = _audio;
            output = _output;
        }
        try { cancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
        FfmpegMediaService.Kill(video);
        FfmpegMediaService.Kill(audio);
        try { output?.Stop(); } catch (Exception) { }
    }

    private bool RememberVideo(Process process, int generation)
    {
        lock (_gate)
        {
            if (generation != _generation) return false;
            _video = process;
            return true;
        }
    }

    private bool RememberAudio(Process process, WaveOutEvent output, int generation)
    {
        lock (_gate)
        {
            if (generation != _generation) return false;
            _audio = process;
            _output = output;
            return true;
        }
    }

    private async Task PlayAsync(RenderSequence sequence, double start,
        PreviewDecodeMode mode, int generation, CancellationToken token)
    {
        var position = start;
        try
        {
            // Short windows bound the number of inputs opened by a single
            // FFmpeg subprocess and allow future renders to pre-cache chunks.
            var window = TimelinePreviewGraph.Slice(sequence, position);
            var frameIndex = 0;
            var clock = new Stopwatch();
            // Lightweight MPEG-4 proxy frames are already cheap to decode.
            // Avoid repeated D3D11 device/codec negotiation when a proxy is
            // present anywhere in this composite window.
            var hardware = mode == PreviewDecodeMode.Auto &&
                OperatingSystem.IsWindows() &&
                !window.Clips.Any(c => !c.IsAudio &&
                    (c.PreviewVideoPath is not null || c.IsStillImage)) &&
                window.Clips.Any(c => !c.IsAudio) &&
                window.Clips.Where(c => !c.IsAudio)
                    .All(c => FfmpegMediaService.CanUseD3D11(c.SourcePath));
            string? previousFailure = null;
            Task? audioTask = null;
            var audioReady = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var startAudio = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            try
            {
                var expectedFrames = Math.Max(1,
                    (int)Math.Ceiling(window.DurationSeconds * Fps - 0.0001));
                while (!token.IsCancellationRequested && frameIndex < expectedFrames)
                {
                    var backend = hardware
                        ? VideoDecodeBackend.Direct3D11 : VideoDecodeBackend.Software;
                    Process? process = null;
                    Task<string>? stderr = null;
                    string? script = null;
                    var currentIndex = frameIndex;
                    try
                    {
                        // If D3D11 fails after several good frames, retry
                        // from the *next* frame without rewinding audio.
                        var attempt = currentIndex == 0 ? window :
                            TimelinePreviewGraph.Slice(window,
                                currentIndex / (double)Fps,
                                window.DurationSeconds - currentIndex / (double)Fps);
                        script = await WriteScriptAsync(
                            TimelinePreviewGraph.VideoFilter(attempt, hardware), token);
                        process = StartProcess(attempt, script, video: true, hardware: hardware,
                            maxFrames: Math.Max(1, expectedFrames - currentIndex));
                        if (!RememberVideo(process, generation)) return;
                        stderr = ReadLastErrorsAsync(process.StandardError);

                        while (!token.IsCancellationRequested &&
                               frameIndex < expectedFrames)
                        {
                            var pixels = ArrayPool<byte>.Shared.Rent(FrameBytes);
                            try
                            {
                                try
                                {
                                    await process.StandardOutput.BaseStream.ReadExactlyAsync(
                                        pixels.AsMemory(0, FrameBytes), token);
                                }
                                catch (EndOfStreamException) { break; }

                                if (audioTask is null)
                                {
                                    audioTask = Task.Run(() => PumpAudioAsync(
                                        window, generation, audioReady, startAudio, token), token);
                                    // Wait briefly for a small PCM prebuffer.
                                    // Audio-device failure must not block video.
                                    try
                                    {
                                        await audioReady.Task.WaitAsync(
                                            TimeSpan.FromMilliseconds(850), token);
                                    }
                                    catch (TimeoutException) { }
                                    startAudio.TrySetResult(true);
                                    clock.Start();
                                    BackendChanged?.Invoke(generation, backend, previousFailure);
                                }

                                var due = frameIndex / (double)Fps;
                                var delay = TimeSpan.FromSeconds(due) - clock.Elapsed;
                                if (delay > TimeSpan.Zero)
                                    await Task.Delay(delay, token);
                                if (token.IsCancellationRequested ||
                                    generation != Generation) return;

                                var overdue = clock.Elapsed.TotalSeconds - due;
                                if (frameIndex == 0 || overdue < 0.095)
                                {
                                    var callback = FrameReady;
                                    if (callback is not null)
                                        await callback(new PreviewFrame(generation,
                                            pixels, position + due));
                                }
                                frameIndex++;
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(pixels);
                            }
                        }

                        if (token.IsCancellationRequested) return;
                        await process.WaitForExitAsync(token);
                        if (process.ExitCode != 0 || frameIndex == currentIndex)
                            throw new InvalidOperationException(
                                $"FFmpeg composite {backend} decoder failed: " +
                                (stderr is null ? "" : await stderr));

                        if (frameIndex < expectedFrames - 1)
                            throw new InvalidOperationException(
                                $"Composite decoder stopped early at frame {frameIndex} " +
                                $"of {expectedFrames}: " + (stderr is null ? "" : await stderr));
                        break;
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        if (hardware)
                        {
                            foreach (var clip in window.Clips.Where(c => !c.IsAudio))
                                FfmpegMediaService.RememberGpuFailure(clip.SourcePath);
                            previousFailure = ShortMessage(ex.Message);
                            hardware = false;
                            continue;
                        }
                        PlaybackFailed?.Invoke(generation, ex.Message);
                        return;
                    }
                    finally
                    {
                        FfmpegMediaService.Kill(process);
                        if (stderr is not null)
                        {
                            try { await stderr; }
                            catch (IOException) { }
                            catch (ObjectDisposedException) { }
                        }
                        lock (_gate)
                        {
                            if (ReferenceEquals(_video, process)) _video = null;
                        }
                        process?.Dispose();
                        Delete(script);
                    }
                }

                if (!token.IsCancellationRequested && generation == Generation)
                    SegmentFinished?.Invoke(generation,
                        Math.Min(sequence.DurationSeconds,
                            position + window.DurationSeconds));
            }
            finally
            {
                startAudio.TrySetResult(true);
                Process? activeAudio;
                lock (_gate) activeAudio = generation == _generation ? _audio : null;
                FfmpegMediaService.Kill(activeAudio);
                if (audioTask is not null)
                {
                    // The audio task owns its process and device. Never leak
                    // its exception into the UI SynchronizationContext.
                    _ = audioTask.ContinueWith(t => _ = t.Exception,
                        TaskContinuationOptions.OnlyOnFaulted);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && generation == Generation)
                PlaybackFailed?.Invoke(generation, ex.Message);
        }
        finally
        {
            lock (_gate)
            {
                if (generation == _generation)
                {
                    _playing = false;
                    _video = null;
                }
            }
        }
    }

    private async Task PumpAudioAsync(RenderSequence window, int generation,
        TaskCompletionSource<bool> ready, TaskCompletionSource<bool> start,
        CancellationToken token)
    {
        Process? process = null;
        WaveOutEvent? output = null;
        string? script = null;
        Task<string>? stderr = null;
        try
        {
            script = await WriteScriptAsync(
                TimelinePreviewGraph.AudioFilter(window), token);
            process = StartProcess(window, script, video: false, hardware: false, maxFrames: 0);
            stderr = ReadLastErrorsAsync(process.StandardError);
            output = new WaveOutEvent { DesiredLatency = 90, NumberOfBuffers = 3 };
            var format = new WaveFormat(SampleRate, 16, Channels);
            var pcm = new BufferedWaveProvider(format)
            {
                BufferDuration = TimeSpan.FromSeconds(2),
                DiscardOnBufferOverflow = true,
                ReadFully = true
            };
            output.Init(new StereoPeakMeter(pcm, (left, right) =>
                AudioLevels?.Invoke(generation, left, right)));
            if (!RememberAudio(process, output, generation)) return;

            var block = new byte[16384];
            var begin = false;
            while (!token.IsCancellationRequested)
            {
                if (!begin &&
                    pcm.BufferedBytes >= format.AverageBytesPerSecond * 0.20)
                {
                    ready.TrySetResult(true);
                    await start.Task.WaitAsync(token);
                    output.Play();
                    begin = true;
                }
                if (begin &&
                    pcm.BufferedBytes >= format.AverageBytesPerSecond * .55)
                {
                    await Task.Delay(10, token);
                    continue;
                }

                var count = await process.StandardOutput.BaseStream.ReadAsync(block, token);
                if (count == 0) break;
                pcm.AddSamples(block, 0, count);
            }
            if (!begin)
            {
                ready.TrySetResult(true);
                await start.Task.WaitAsync(token);
                output.Play();
            }
            // Wait until queued samples have been delivered to the device.
            while (!token.IsCancellationRequested && pcm.BufferedBytes > 0)
                await Task.Delay(20, token);

            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0)
                throw new InvalidOperationException(
                    "FFmpeg audio mixer failed: " + (stderr is null ? "" : await stderr));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && generation == Generation)
                PlaybackFailed?.Invoke(generation, "Audio preview: " + ex.Message);
        }
        finally
        {
            ready.TrySetResult(false);
            FfmpegMediaService.Kill(process);
            lock (_gate)
            {
                if (ReferenceEquals(_audio, process)) _audio = null;
                if (ReferenceEquals(_output, output)) _output = null;
            }
            try { output?.Stop(); } catch (Exception) { }
            output?.Dispose();
            if (stderr is not null)
            {
                try { await stderr; }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }
            process?.Dispose();
            Delete(script);
        }
    }

    private static Process StartProcess(RenderSequence slice, string filterScript,
        bool video, bool hardware, int maxFrames)
    {
        var info = new ProcessStartInfo
        {
            FileName = FfmpegMediaService.FindTool("ffmpeg"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in new[] {
            "-hide_banner", "-loglevel", "error", "-nostdin",
            "-filter_complex_threads", "2"
        })
            info.ArgumentList.Add(arg);

        foreach (var clip in slice.Clips)
        {
            // Preview only: the video renderer can read the time-aligned
            // low-resolution proxy. The separate audio mixer always opens
            // original media, and the final exporter never sees this path.
            var input = video && !clip.IsAudio && clip.PreviewVideoPath is { Length: > 0 }
                ? clip.PreviewVideoPath : clip.SourcePath;
            if (video && hardware && !clip.IsAudio)
            {
                info.ArgumentList.Add("-hwaccel");
                info.ArgumentList.Add("d3d11va");
                info.ArgumentList.Add("-hwaccel_output_format");
                info.ArgumentList.Add("d3d11");
            }
            info.ArgumentList.Add("-threads");
            info.ArgumentList.Add("2");
            if (clip.IsStillImage)
            {
                info.ArgumentList.Add("-loop");
                info.ArgumentList.Add("1");
                info.ArgumentList.Add("-framerate");
                info.ArgumentList.Add(slice.FramesPerSecond.ToString(
                    CultureInfo.InvariantCulture));
            }
            else
            {
                info.ArgumentList.Add("-ss");
                info.ArgumentList.Add(clip.SourceIn.ToString("0.######",
                    CultureInfo.InvariantCulture));
            }
            info.ArgumentList.Add("-t");
            info.ArgumentList.Add(clip.Duration.ToString("0.######",
                CultureInfo.InvariantCulture));
            info.ArgumentList.Add("-i");
            info.ArgumentList.Add(input);
        }

        info.ArgumentList.Add("-/filter_complex");
        info.ArgumentList.Add(filterScript);
        info.ArgumentList.Add("-map");
        info.ArgumentList.Add(video ? "[vout]" : "[aout]");
        if (video)
        {
            foreach (var arg in new[]
            {
                "-an", "-pix_fmt", "bgra", "-frames:v", maxFrames.ToString(),
                "-f", "rawvideo", "pipe:1"
            }) info.ArgumentList.Add(arg);
        }
        else
        {
            foreach (var arg in new[]
            {
                "-vn", "-ar", "48000", "-ac", "2",
                "-acodec", "pcm_s16le", "-f", "s16le", "pipe:1"
            }) info.ArgumentList.Add(arg);
        }

        return Process.Start(info) ??
            throw new InvalidOperationException("Could not launch FFmpeg timeline compositor.");
    }

    /// <summary>One exact composite frame for paused scrubbing.</summary>
    public static async Task<byte[]?> DecodeStillAsync(RenderSequence sequence,
        double position, PreviewDecodeMode mode, CancellationToken token)
    {
        var frameWindow = TimelinePreviewGraph.Slice(sequence, position, 1.0 / Fps);
        var tryHardware = mode == PreviewDecodeMode.Auto &&
            OperatingSystem.IsWindows() &&
            !frameWindow.Clips.Any(c => !c.IsAudio &&
                (c.PreviewVideoPath is not null || c.IsStillImage)) &&
            frameWindow.Clips.Any(c => !c.IsAudio) &&
            frameWindow.Clips.Where(c => !c.IsAudio)
                .All(c => FfmpegMediaService.CanUseD3D11(c.SourcePath));
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var hardware = tryHardware && attempt == 0;
            if (!tryHardware && attempt > 0) break;
            Process? process = null;
            Task<string>? stderr = null;
            string? script = null;
            try
            {
                script = await WriteScriptAsync(
                    TimelinePreviewGraph.VideoFilter(frameWindow, hardware), token);
                process = StartProcess(frameWindow, script, video: true, hardware: hardware, maxFrames: 1);
                using var registration = token.Register(() => FfmpegMediaService.Kill(process));
                stderr = ReadLastErrorsAsync(process.StandardError);
                var pixels = new byte[FrameBytes];
                try
                {
                    await process.StandardOutput.BaseStream.ReadExactlyAsync(pixels, token);
                }
                catch (EndOfStreamException) { pixels = Array.Empty<byte>(); }
                await process.WaitForExitAsync(token);
                if (process.ExitCode != 0 || pixels.Length != FrameBytes)
                    throw new InvalidOperationException(
                        $"Composite still decoder failed: " +
                        (stderr is null ? "" : await stderr));
                return pixels;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) when (hardware && !token.IsCancellationRequested)
            {
                foreach (var clip in frameWindow.Clips.Where(c => !c.IsAudio))
                    FfmpegMediaService.RememberGpuFailure(clip.SourcePath);
                // Retry in CPU mode, keeping the same exact timeline position.
            }
            finally
            {
                FfmpegMediaService.Kill(process);
                if (stderr is not null)
                {
                    try { await stderr; }
                    catch (IOException) { }
                    catch (ObjectDisposedException) { }
                }
                process?.Dispose();
                Delete(script);
            }
        }
        return null;
    }

    private static async Task<string> WriteScriptAsync(string contents,
        CancellationToken token)
    {
        var path = Path.Combine(Path.GetTempPath(),
            $"crypticvideo-live-{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(path, contents, token);
            return path;
        }
        catch
        {
            Delete(path);
            throw;
        }
    }

    private static async Task<string> ReadLastErrorsAsync(StreamReader stream)
    {
        var messages = new Queue<string>();
        string? line;
        while ((line = await stream.ReadLineAsync()) is not null)
        {
            if (messages.Count == 16) messages.Dequeue();
            messages.Enqueue(line);
        }
        return string.Join(Environment.NewLine, messages);
    }

    private static string ShortMessage(string error)
    {
        var line = error.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return line.Length <= 170 ? line : line[..170] + "…";
    }

    private static void Delete(string? path)
    {
        try { if (path is not null && File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose() => Stop();
}
