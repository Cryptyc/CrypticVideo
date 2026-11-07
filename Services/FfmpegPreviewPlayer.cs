using System.Diagnostics;
using NAudio.Wave;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal sealed record PreviewFrame(int Generation, byte[] Pixels, double TimelineTime);

/// <summary>
/// Preview decoder for one timeline segment. FFmpeg provides BGRA video and PCM audio;
/// NAudio sends PCM to the default Windows playback device.
/// This is a CPU preview, not the final compositor or a sample-accurate A/V clock.
/// </summary>
internal sealed class FfmpegPreviewPlayer : IDisposable
{
    private readonly object _sync = new();
    private CancellationTokenSource? _cancellation;
    private Process? _videoProcess;
    private Process? _audioProcess;
    private WaveOutEvent? _audioOutput;
    private int _generation;
    private bool _playing;

    public event Func<PreviewFrame, Task>? FrameReady;
    public event Action<int, double>? SegmentFinished;
    public event Action<int, string>? PlaybackFailed;

    public int Generation => Volatile.Read(ref _generation);
    public bool IsPlaying { get { lock (_sync) return _playing; } }

    public int Play(MediaAsset asset, double sourcePosition, double length, double timelinePosition, ClipEffects effects)
    {
        Stop();
        var cancellation = new CancellationTokenSource();
        int generation;
        lock (_sync)
        {
            generation = ++_generation;
            _cancellation = cancellation;
            _playing = true;
        }
        _ = Task.Run(() => PlaySegmentAsync(asset, sourcePosition, length, timelinePosition,
            effects, generation, cancellation.Token));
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
        try { output?.Stop(); } catch (Exception) { /* Device may have been removed. */ }
        // Running decoding tasks own Process and WaveOutEvent disposal.
        // Do not dispose cancellation here: running tasks may still inspect its token.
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

    private async Task PlaySegmentAsync(MediaAsset asset, double sourcePosition, double length,
        double timelinePosition, ClipEffects effects, int generation, CancellationToken token)
    {
        Process? process = null;
        Task? audio = null;
        var naturalEnd = false;
        try
        {
            process = FfmpegMediaService.StartVideo(asset.FilePath, sourcePosition, length, singleFrame: false, effects: effects);
            if (!SetVideo(process, generation)) return;
            var errors = process.StandardError.ReadToEndAsync();
            var clock = Stopwatch.StartNew();
            var frameIndex = 0;
            while (!token.IsCancellationRequested)
            {
                var buffer = new byte[FfmpegMediaService.FrameByteCount];
                try { await process.StandardOutput.BaseStream.ReadExactlyAsync(buffer, token); }
                catch (EndOfStreamException) { break; }
                if (token.IsCancellationRequested) break;

                var due = TimeSpan.FromSeconds(frameIndex / (double)FfmpegMediaService.PreviewFps) - clock.Elapsed;
                if (due > TimeSpan.Zero) await Task.Delay(due, token);
                if (frameIndex == 0 && asset.HasAudio)
                    audio = Task.Run(() => PlayAudioAsync(asset.FilePath, sourcePosition, length, effects.VolumeDb, generation, token), token);
                var onFrame = FrameReady;
                if (generation == Generation && onFrame is not null)
                    await onFrame(new PreviewFrame(generation, buffer,
                        timelinePosition + frameIndex / (double)FfmpegMediaService.PreviewFps));
                frameIndex++;
            }

            if (!token.IsCancellationRequested)
            {
                await process.WaitForExitAsync(token);
                var errorText = await errors;
                if (process.ExitCode != 0)
                    throw new InvalidOperationException($"FFmpeg video decoder failed: {errorText.Trim()}");
                naturalEnd = true;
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
            FfmpegMediaService.Kill(process);
            process?.Dispose();
            if (audio is not null)
            {
                // Kill the audio decoder after the video segment ends; do not delay clip switching.
                Process? audioProcess;
                // A previous segment may finish after a new one has begun.
                // Never terminate the newer segment's audio decoder.
                lock (_sync) audioProcess = generation == _generation ? _audioProcess : null;
                FfmpegMediaService.Kill(audioProcess);
                // Observe exceptions, if any, without blocking the UI.
                _ = audio.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
            lock (_sync)
            {
                if (generation == _generation)
                {
                    _videoProcess = null;
                    _playing = false;
                }
            }
            if (naturalEnd && generation == Generation)
                SegmentFinished?.Invoke(generation, timelinePosition + length);
        }
    }

    private async Task PlayAudioAsync(string path, double sourcePosition, double length,
        double volumeDb, int generation, CancellationToken token)
    {
        Process? process = null;
        WaveOutEvent? output = null;
        try
        {
            process = FfmpegMediaService.StartAudio(path, sourcePosition, length, volumeDb);
            _ = process.StandardError.ReadToEndAsync();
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
