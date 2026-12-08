using System.Buffers;
using System.Diagnostics;
using NAudio.Wave;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <param name="VideoGraph">Which video compositor of a playback generation
/// produced the frame: 0 for the graph started by Play, then the number
/// returned by each FfmpegTimelinePreviewPlayer.ReplaceVideoGraph call.</param>
internal sealed record PreviewFrame(int Generation, byte[] Pixels, double TimelineTime,
    int VideoGraph = 0)
{
    public long LoopIteration { get; init; }
}

/// <summary>
/// FFmpeg preview frame pump with Windows D3D11VA decode and safe CPU fallback.
/// The decoder can use GPU surfaces, but frames are downloaded to BGRA because
/// Avalonia's current WriteableBitmap presentation requires CPU-accessible data.
/// </summary>
internal sealed class FfmpegPreviewPlayer : IDisposable
{
    private readonly object _sync = new();
    private CancellationTokenSource? _cancellation;
    private Process? _videoProcess;
    private Process? _audioProcess;
    private WaveOutEvent? _audioOutput;
    private PreviewDecodeMode _decodeMode = PreviewDecodeMode.Auto;
    private int _generation;
    private bool _playing;

    public event Func<PreviewFrame, Task>? FrameReady;
    public event Action<int, double>? SegmentFinished;
    public event Action<int, string>? PlaybackFailed;
    public event Action<int, VideoDecodeBackend, string?>? BackendChanged;

    public int Generation => Volatile.Read(ref _generation);
    public bool IsPlaying { get { lock (_sync) return _playing; } }
    public PreviewDecodeMode DecodeMode
    {
        get { lock (_sync) return _decodeMode; }
        set { lock (_sync) _decodeMode = value; }
    }

    public int Play(MediaAsset asset, double sourcePosition, double length,
        double timelinePosition, ClipEffects effects, PreviewAnimation? animation = null)
    {
        Stop();
        var cancellation = new CancellationTokenSource();
        int generation;
        PreviewDecodeMode decodeMode;
        lock (_sync)
        {
            generation = ++_generation;
            _cancellation = cancellation;
            _playing = true;
            decodeMode = _decodeMode;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await PlaySegmentAsync(asset, sourcePosition, length,
                    timelinePosition, effects, animation, decodeMode, generation, cancellation.Token);
            }
            finally
            {
                // Only the decoder task disposes the CTS: Stop() may race
                // with it, but catches ObjectDisposedException on Cancel().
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
        lock (_sync)
        {
            ++_generation;
            _playing = false;
            cancellation = _cancellation;
            _cancellation = null;
            video = _videoProcess;
            audio = _audioProcess;
            output = _audioOutput;
        }

        try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
        FfmpegMediaService.Kill(video);
        FfmpegMediaService.Kill(audio);
        // The audio device might have gone away.
        try { output?.Stop(); } catch (Exception ex) { DiagnosticsLog.LogIgnored("Preview audio device stop", ex); }
        // The asynchronous decoder task owns the cancellation and process
        // lifetime. Do not dispose them while that task can still be running.
    }

    private bool SetVideo(Process process, int generation)
    {
        lock (_sync)
        {
            if (generation != _generation) return false;
            _videoProcess = process;
            return true;
        }
    }

    private bool SetAudio(Process process, WaveOutEvent output, int generation)
    {
        lock (_sync)
        {
            if (generation != _generation) return false;
            _audioProcess = process;
            _audioOutput = output;
            return true;
        }
    }

    private async Task PlaySegmentAsync(MediaAsset asset, double sourcePosition,
        double length, double timelinePosition, ClipEffects effects,
        PreviewAnimation? animation, PreviewDecodeMode decodeMode,
        int generation, CancellationToken token)
    {
        Task? audio = null;
        var clock = new Stopwatch();
        var frameIndex = 0;
        var finished = false;
        string? gpuFailure = null;
        var hardware = decodeMode == PreviewDecodeMode.Auto &&
                       FfmpegMediaService.CanUseD3D11(asset.FilePath);

        try
        {
            while (!token.IsCancellationRequested && frameIndex / (double)FfmpegMediaService.PreviewFps < length)
            {
                var backend = hardware ? VideoDecodeBackend.Direct3D11 :
                    VideoDecodeBackend.Software;
                Process? process = null;
                Task<string>? errors = null;
                var framesOnAttempt = 0;

                try
                {
                    var source = sourcePosition +
                                 frameIndex / (double)FfmpegMediaService.PreviewFps;
                    var remaining = Math.Max(0,
                        length - frameIndex / (double)FfmpegMediaService.PreviewFps);
                    var attemptAnimation = animation is null ? null : animation with
                    {
                        LocalStart = animation.LocalStart +
                            frameIndex / (double)FfmpegMediaService.PreviewFps
                    };
                    process = FfmpegMediaService.StartVideo(asset.FilePath,
                        source, remaining, singleFrame: false,
                        effects: effects, backend: backend, animation: attemptAnimation);
                    if (!SetVideo(process, generation)) return;
                    errors = ChildProcess.ReadTailAsync(process.StandardError,
                        ChildProcess.ErrorTailChars);

                    while (!token.IsCancellationRequested)
                    {
                        var buffer = ArrayPool<byte>.Shared.Rent(FfmpegMediaService.FrameByteCount);
                        try
                        {
                            try
                            {
                                await process.StandardOutput.BaseStream.ReadExactlyAsync(
                                    buffer.AsMemory(0, FfmpegMediaService.FrameByteCount), token);
                            }
                            catch (EndOfStreamException) { break; }

                            if (token.IsCancellationRequested) break;
                            if (framesOnAttempt++ == 0)
                                BackendChanged?.Invoke(generation, backend, gpuFailure);

                            if (audio is null && asset.HasAudio)
                            {
                                audio = Task.Run(() => PlayAudioAsync(asset.FilePath,
                                    sourcePosition, length, effects.VolumeDb,
                                    animation, generation, token), token);
                            }
                            if (!clock.IsRunning) clock.Start();

                            var dueSeconds = frameIndex / (double)FfmpegMediaService.PreviewFps;
                            var remainingDelay = TimeSpan.FromSeconds(dueSeconds) - clock.Elapsed;
                            if (remainingDelay > TimeSpan.Zero)
                                await Task.Delay(remainingDelay, token);

                            // When decoding or UI presentation lags behind the
                            // sequence clock, drop stale pictures rather than
                            // filling the dispatcher with minutes of old frames.
                            // A new decoder attempt always displays its first
                            // frame to show that playback is alive.
                            var overdue = clock.Elapsed.TotalSeconds - dueSeconds;
                            if (framesOnAttempt == 1 || overdue < 0.085)
                            {
                                var onFrame = FrameReady;
                                if (generation == Generation && onFrame is not null)
                                    await onFrame(new PreviewFrame(generation, buffer,
                                        timelinePosition + dueSeconds));
                            }
                            frameIndex++;
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(buffer);
                        }
                    }

                    if (token.IsCancellationRequested) break;
                    await process.WaitForExitAsync(token);
                    var message = errors is null ? "" : await errors;
                    if (process.ExitCode != 0 || (hardware && framesOnAttempt == 0))
                        throw new InvalidOperationException(
                            $"FFmpeg {backend} decoder failed: {message.Trim()}");

                    finished = true;
                    break;
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested) break;
                    if (hardware)
                    {
                        // Force an honest CPU fallback; never label the active
                        // decoder as GPU if D3D11 output could not be produced.
                        FfmpegMediaService.RememberGpuFailure(asset.FilePath);
                        gpuFailure = ShortError(ex.Message);
                        hardware = false;
                        continue; // Restart at the first frame not yet delivered.
                    }

                    if (generation == Generation)
                        PlaybackFailed?.Invoke(generation, ex.Message);
                    break;
                }
                finally
                {
                    FfmpegMediaService.Kill(process);
                    if (errors is not null)
                    {
                        try { await errors; } catch (IOException) { }
                    }
                    lock (_sync)
                    {
                        if (ReferenceEquals(_videoProcess, process)) _videoProcess = null;
                    }
                    process?.Dispose();
                }
            }

            if (!token.IsCancellationRequested && generation == Generation &&
                (finished || frameIndex / (double)FfmpegMediaService.PreviewFps >= length))
                SegmentFinished?.Invoke(generation, timelinePosition + length);
        }
        finally
        {
            if (audio is not null)
            {
                Process? audioProcess;
                lock (_sync)
                    audioProcess = generation == _generation ? _audioProcess : null;
                FfmpegMediaService.Kill(audioProcess);
                _ = audio.ContinueWith(t => _ = t.Exception,
                    TaskContinuationOptions.OnlyOnFaulted);
            }
            lock (_sync)
            {
                if (generation == _generation)
                {
                    _videoProcess = null;
                    _playing = false;
                }
            }
        }
    }

    private static string ShortError(string message)
    {
        var cleaned = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return cleaned.Length <= 180 ? cleaned : cleaned[..180] + "…";
    }

    private async Task PlayAudioAsync(string path, double sourcePosition,
        double length, double volumeDb, PreviewAnimation? animation,
        int generation, CancellationToken token)
    {
        Process? process = null;
        WaveOutEvent? output = null;
        try
        {
            process = FfmpegMediaService.StartAudio(path, sourcePosition, length,
                volumeDb, animation);
            // Drain errors so a full pipe cannot stall audio; failures are not shown here.
            _ = ChildProcess.ReadTailAsync(process.StandardError, ChildProcess.ErrorTailChars);
            output = new WaveOutEvent { DesiredLatency = 120, NumberOfBuffers = 3 };
            var format = new WaveFormat(48000, 16, 2);
            var buffer = new BufferedWaveProvider(format)
            {
                BufferDuration = TimeSpan.FromSeconds(2),
                DiscardOnBufferOverflow = true
            };
            output.Init(buffer);
            if (!SetAudio(process, output, generation)) return;
            output.Play();
            var pcm = new byte[16384];
            while (!token.IsCancellationRequested)
            {
                if (buffer.BufferedBytes > format.AverageBytesPerSecond * 0.6)
                {
                    await Task.Delay(12, token);
                    continue;
                }
                var count = await process.StandardOutput.BaseStream.ReadAsync(pcm, token);
                if (count == 0) break;
                buffer.AddSamples(pcm, 0, count);
            }
            while (!token.IsCancellationRequested && buffer.BufferedBytes > 0)
                await Task.Delay(20, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && generation == Generation)
                PlaybackFailed?.Invoke(generation, $"Audio preview: {ex.Message}");
        }
        finally
        {
            FfmpegMediaService.Kill(process);
            lock (_sync)
            {
                if (generation == _generation)
                {
                    _audioProcess = null;
                    _audioOutput = null;
                }
            }
            output?.Dispose();
            process?.Dispose();
        }
    }

    public void Dispose() => Stop();
}
