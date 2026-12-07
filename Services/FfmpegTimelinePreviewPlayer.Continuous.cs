using System.Buffers;
using System.Diagnostics;
using System.Threading.Channels;
using NAudio.Wave;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Presentation-clock observations, not decoded input FPS. Values
/// reset for each Play generation and never count invalidated angle frames.</summary>
internal sealed record PreviewPlaybackTelemetry(
    int Presented, int Dropped, double MaximumLatenessMs, double ElapsedSeconds);

/// <summary>
/// Continuous sequence playback with bounded lookahead. FFmpeg subprocesses
/// can be replaced at window boundaries without restarting the soundcard or
/// the presentation clock. Audio PCM is generated ahead, while video frames
/// are queued in a bounded channel to pre-open the next decoder window.
/// </summary>
internal sealed partial class FfmpegTimelinePreviewPlayer
{
    // The bounded queue's capacity is selected at playback startup based on
    // current memory pressure. Existing 960x540 BGRA frames are ~2 MiB each.
    private const double AudioPrimeSeconds = .35;
    private const double AudioLookAheadSeconds = 2.5;

    private async Task PlayContinuouslyAsync(RenderSequence sequence, double start,
        PreviewDecodeMode mode, int generation, bool gpuFirst, CancellationToken token,
        double? endAt)
    {
        var playbackEnd = endAt ?? sequence.DurationSeconds;
        var strictAudio = endAt.HasValue;
        var origin = Math.Round(start * sequence.FramesPerSecond) / sequence.FramesPerSecond;
        Channel<PreviewFrame> NewVideoQueue() =>
            Channel.CreateBounded<PreviewFrame>(
                new BoundedChannelOptions(AdaptivePreviewPolicy.VideoQueueFrames())
                {
                    SingleReader = true, SingleWriter = true,
                    FullMode = BoundedChannelFullMode.Wait
                });
        var channel = NewVideoQueue();
        var audioFormat = new WaveFormat(SampleRate, BytesPerSample * 8, Channels);
        var pcm = new BufferedWaveProvider(audioFormat)
        {
            BufferDuration = TimeSpan.FromSeconds(4),
            DiscardOnBufferOverflow = false,
            ReadFully = true
        };
        using var workersCancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var audioCancel = CancellationTokenSource.CreateLinkedTokenSource(
            workersCancel.Token);
        var audioPrimed = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var videoCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            workersCancel.Token);
        lock (_gate)
            if (generation == _generation)
                _videoCancellation = videoCancellation;
        // Both backends use this one audio-master clock and bounded video
        // deadline queue. GPU-first produces ONLY timestamp tokens (zero BGRA
        // allocations, no software video FFmpeg process or frame pipe).
        var videoWorker = gpuFirst
            ? Task.Run(() => ProduceGpuFrameTimesAsync(sequence, origin,
                generation, channel.Writer, videoCancellation.Token, playbackEnd))
            : Task.Run(() => ProduceVideoAsync(sequence, origin,
                mode, generation, channel.Writer, videoCancellation.Token, playbackEnd));

        // A truly video-only (or completely muted) timeline needs neither
        // an FFmpeg audio mixer nor a WaveOut device. Driving its playhead
        // from the fallback Stopwatch avoids generating/consuming millions
        // of silent PCM samples just to maintain playback timing.
        var hasAudibleAudio = TimelinePreviewGraph.ForAudio(sequence).Clips.Any(c =>
            c.Start < playbackEnd && c.Start + c.Duration > origin);
        if (!hasAudibleAudio) audioPrimed.TrySetResult(false);
        var audioWorker = hasAudibleAudio
            ? Task.Run(() => ProduceAudioAsync(sequence, origin,
                pcm, audioPrimed, generation, audioCancel.Token, playbackEnd))
            : Task.CompletedTask;

        WaveOutEvent? output = null;
        DeviceAudioClock? audioClock = null;
        var fallbackClock = new Stopwatch();
        var clockStarted = false;
        var shownFrames = 0;
        var droppedFrames = 0;
        // Graph number of the producer currently feeding the channel.
        var videoGraph = 0;
        var maxLatenessMs = 0.0;
        var reportedPresented = 0;
        var reportedDropped = 0;
        var telemetryWatch = Stopwatch.StartNew();
        try
        {
            while (!token.IsCancellationRequested)
            {
              await foreach (var frame in channel.Reader.ReadAllAsync(token))
              {
                try
                {
                    // Old lookahead frames are stale after an angle switch.
                    // Drain them to the pool; audio continues on its own
                    // undisturbed PCM clock.
                    if (HasVideoSwitchAt(frame.TimelineTime)) continue;
                    if (!clockStarted)
                    {
                        // The first decoded video frame establishes the
                        // playback start. Do not begin the output device until
                        // at least a small audio prebuffer has been decoded,
                        // or a bounded startup timeout has elapsed.
                        var ready = false;
                        try
                        {
                            ready = await audioPrimed.Task.WaitAsync(
                                TimeSpan.FromMilliseconds(strictAudio ? 8000 : 1800), token);
                        }
                        catch (TimeoutException)
                        {
                            if (strictAudio && hasAudibleAudio)
                                throw new InvalidOperationException("Audio preview: trim loop audio preparation timed out.");
                        }
                        if (strictAudio && hasAudibleAudio && !ready)
                            throw new InvalidOperationException("Audio preview: trim loop audio could not be prepared.");

                        if (ready)
                        {
                            try
                            {
                                output = new WaveOutEvent
                                {
                                    DesiredLatency = 90,
                                    NumberOfBuffers = 3
                                };
                                output.Init(new StereoPeakMeter(pcm,
                                    (left, right) =>
                                    {
                                        if (generation == Generation)
                                            AudioLevels?.Invoke(generation, left, right);
                                    },
                                    snapshot =>
                                    {
                                        if (generation == Generation)
                                            AudioTelemetry?.Invoke(generation, snapshot);
                                    }));
                                if (!RememberOutput(output, generation)) return;
                                audioClock = new DeviceAudioClock(output,
                                    audioFormat.AverageBytesPerSecond);
                                output.Play();
                            }
                            catch (Exception ex)
                            {
                                PlaybackFailed?.Invoke(generation,
                                    "Audio preview: " + ex.Message);
                                try { output?.Stop(); } catch (Exception stopError) { DiagnosticsLog.LogIgnored("Timeline audio device stop after start failure", stopError); }
                                output?.Dispose();
                                output = null;
                                audioClock = null;
                                audioCancel.Cancel();
                                if (strictAudio) throw new InvalidOperationException(
                                    "Audio preview: trim loop audio device could not start.", ex);
                            }
                        }
                        else
                            audioCancel.Cancel();

                        fallbackClock.Start();
                        clockStarted = true;
                    }

                    var due = Math.Max(0, frame.TimelineTime - origin);
                    double Elapsed()
                    {
                        var seconds = audioClock?.Seconds ?? fallbackClock.Elapsed.TotalSeconds;
                        if (strictAudio && audioClock?.DeviceUnavailable == true)
                            throw new InvalidOperationException("Audio preview: trim loop lost the audio clock.");
                        return seconds;
                    }

                    // WaveOut's output position (bytes played at 48 kHz) is
                    // the master clock. Backpressure on the video producer
                    // holds memory use down without stretching the audio.
                    while (!token.IsCancellationRequested &&
                           !HasVideoSwitchAt(frame.TimelineTime))
                    {
                        var remaining = due - Elapsed();
                        if (remaining <= .002) break;
                        await Task.Delay(TimeSpan.FromMilliseconds(
                            Math.Clamp(remaining * 1000, 1, 16)), token);
                    }

                    if (token.IsCancellationRequested || generation != Generation)
                        return;
                    if (HasVideoSwitchAt(frame.TimelineTime)) continue;
                    var late = Elapsed() - due;
                    // When the video decoder stalls, drop stale frames and
                    // catch up to the audible clock instead of letting the
                    // audio run increasingly ahead of the image.
                    if (shownFrames == 0 || late < .095)
                    {
                        using var present = RendererProfiler.Measure("Frame delivery to UI");
                        if (gpuFirst)
                        {
                            // The native compositor owns all GPU surfaces. A
                            // false result means the bounded GPU pool was busy;
                            // count this as a drop without delaying audio.
                            var native = GpuFrameDue;
                            if (native is not null &&
                                await native(generation, frame.TimelineTime))
                                shownFrames++;
                            else droppedFrames++;
                        }
                        else
                        {
                            var callback = FrameReady;
                            if (callback is not null)
                                await callback(videoGraph == 0
                                    ? frame : frame with { VideoGraph = videoGraph });
                            shownFrames++;
                        }
                    }
                    else droppedFrames++;
                    if (RendererProfiler.Enabled)
                        RendererProfiler.Observe("Playback lateness (ms)",
                            Math.Max(0, late * 1000));
                    maxLatenessMs = Math.Max(maxLatenessMs, Math.Max(0, late * 1000));
                    if (telemetryWatch.Elapsed >= TimeSpan.FromSeconds(1))
                    {
                        ObservePreviewInterval(shownFrames - reportedPresented,
                            droppedFrames - reportedDropped);
                        reportedPresented = shownFrames;
                        reportedDropped = droppedFrames;
                        PlaybackTelemetry?.Invoke(generation, new PreviewPlaybackTelemetry(
                            shownFrames, droppedFrames, maxLatenessMs,
                            Math.Max(0, Elapsed())));
                        telemetryWatch.Restart();
                        maxLatenessMs = 0;
                    }
                }
                finally
                {
                    if (!gpuFirst) ArrayPool<byte>.Shared.Return(frame.Pixels);
                }
              }

              var request = ConsumeVideoSwitch(generation);
              if (request is null) break;
              videoGraph = request.Graph;
              try { await videoWorker; }
              catch (OperationCanceledException) { }
              catch (Exception ex) { DiagnosticsLog.LogIgnored("Timeline video producer (angle switch)", ex); }
              videoCancellation.Dispose();
              channel = NewVideoQueue();
              videoCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                  workersCancel.Token);
              lock (_gate)
                  if (generation == _generation)
                      _videoCancellation = videoCancellation;
              videoWorker = Task.Run(() => ProduceVideoAsync(
                  request.Sequence, request.Time, mode, generation,
                  channel.Writer, videoCancellation.Token, playbackEnd));
              // A second angle click may have arrived while awaiting the
              // previous producer. Do not strand that newer request behind
              // a full decoder window.
              if (Volatile.Read(ref _videoSwitch) is not null)
                  videoCancellation.Cancel();
            }

            if (!clockStarted && !token.IsCancellationRequested && generation == Generation)
                throw new InvalidOperationException("Playback decoder returned no video frames.");

            // The last video frame is before the final PCM sample. Keep
            // the device open until the actual playback clock reaches the
            // sequence end, so the last audio tail is not truncated.
            if (clockStarted)
            {
                var end = Math.Max(0, playbackEnd - origin);
                double Elapsed()
                {
                    var seconds = audioClock?.Seconds ?? fallbackClock.Elapsed.TotalSeconds;
                    if (strictAudio && audioClock?.DeviceUnavailable == true)
                        throw new InvalidOperationException("Audio preview: trim loop lost the audio clock.");
                    return seconds;
                }
                while (!token.IsCancellationRequested &&
                       generation == Generation && Elapsed() < end)
                    await Task.Delay(TimeSpan.FromMilliseconds(
                        Math.Clamp((end - Elapsed()) * 1000, 1, 15)), token);
            }

            if (!token.IsCancellationRequested && generation == Generation)
            {
                // PCM is bounded to the requested end; stop the output before
                // notifying the UI, rather than waiting for its dispatcher.
                try { output?.Stop(); }
                catch (Exception ex) { DiagnosticsLog.LogIgnored("Timeline audio boundary stop", ex); }
                SegmentFinished?.Invoke(generation, playbackEnd);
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
            workersCancel.Cancel();
            audioCancel.Cancel();
            // Stop may have already killed the active FFmpeg children.
            // Wait for both producers so no old-generation task can keep
            // writing PCM or touching a process after the output is disposed.
            try { await videoWorker; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { DiagnosticsLog.LogIgnored("Timeline video producer", ex); }
            videoCancellation.Dispose();
            try { await audioWorker; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { DiagnosticsLog.LogIgnored("Timeline audio producer", ex); }

            while (channel.Reader.TryRead(out var frame))
                if (!gpuFirst) ArrayPool<byte>.Shared.Return(frame.Pixels);

            try { output?.Stop(); } catch (Exception ex) { DiagnosticsLog.LogIgnored("Timeline audio device stop", ex); }
            output?.Dispose();
            lock (_gate)
            {
                if (generation == _generation)
                {
                    _playing = false;
                    _gpuFirst = false;
                    _video = null;
                    _audio = null;
                    _output = null;
                    _videoCancellation = null;
                    _videoSwitch = null;
                }
            }
        }
    }

    /// <summary>
    /// Produce frame deadlines without decoding or copying pixels. The
    /// consumer sleeps against the shared WaveOut/Stopwatch clock and
    /// requests native D3D11/HLSL presentation at the same rational frame
    /// times as the software compositor. The channel bounds lookahead and
    /// cancellation drains any old generation without retaining buffers.
    /// </summary>
    private static async Task ProduceGpuFrameTimesAsync(RenderSequence sequence,
        double origin, int generation, ChannelWriter<PreviewFrame> writer,
        CancellationToken token, double playbackEnd)
    {
        try
        {
            var rate = sequence.FrameRate;
            var firstFrame = SequenceTimecode.FrameAt(origin, rate);
            var count = GpuFirstFrameSchedule.LastExclusive(
                playbackEnd, rate);
            for (var frame = firstFrame; frame < count; frame++)
            {
                token.ThrowIfCancellationRequested();
                await writer.WriteAsync(new PreviewFrame(generation,
                    Array.Empty<byte>(), SequenceTimecode.SecondsAt(frame, rate)), token);
            }
            writer.TryComplete();
        }
        catch (OperationCanceledException) { writer.TryComplete(); }
        catch (Exception ex) { writer.TryComplete(ex); }
        finally { writer.TryComplete(); }
    }

    private async Task ProduceVideoAsync(RenderSequence sequence, double start,
        PreviewDecodeMode mode, int generation,
        ChannelWriter<PreviewFrame> writer, CancellationToken token, double playbackEnd)
    {
        try
        {
            var position = start;
            while (!token.IsCancellationRequested &&
                   position < playbackEnd - .25 / sequence.FramesPerSecond)
            {
                // Cached tiles are frame-accurate, lossless FFV1. Prefer
                // them to rebuilding FFmpeg's full multi-input effect graph.
                // Failed cache reads invalidate the tile and resume live.
                if (RenderCache is { } cache &&
                    cache.TryGet(sequence, position, out var segment,
                        out var frameOffset) && segment is not null)
                {
                    var frames = Math.Min(segment.FrameCount - frameOffset,
                        Math.Max(1, (int)Math.Ceiling(
                            (playbackEnd - position) * sequence.FramesPerSecond - .0001)));
                    RendererProfiler.CacheHit();
                    var played = await ProduceCachedFramesAsync(cache,
                        segment, frameOffset, position, frames, generation,
                        writer, token);
                    if (played > 0)
                        position = Math.Round((position + played / (double)sequence.FramesPerSecond)
                            * sequence.FramesPerSecond) / sequence.FramesPerSecond;
                    if (played == frames || position >= playbackEnd - .25 / sequence.FramesPerSecond) continue;
                    // Any usable prefix was already sent to the audio-clock
                    // queue; pick up at exactly the next uncached frame.
                }

                if (RenderCache is { Enabled: true })
                    RendererProfiler.CacheMiss();
                var windowSeconds = TimelinePreviewGraph.VideoWindowSeconds(
                    sequence, position);
                if (RenderCache is { } ahead)
                    windowSeconds = ahead.SecondsUntilNextReady(
                        sequence, position, windowSeconds);
                var window = TimelinePreviewGraph.Slice(sequence, position,
                    Math.Min(windowSeconds, playbackEnd - position));
                var expectedFrames = Math.Max(1,
                    (int)Math.Ceiling(window.DurationSeconds * sequence.FramesPerSecond - .0001));
                var frameIndex = 0;
                var cuda = mode == PreviewDecodeMode.Auto &&
                    GpuCompositingSupport.CanTry(window);
                var hardware = mode == PreviewDecodeMode.Auto &&
                    OperatingSystem.IsWindows() &&
                    !window.Clips.Any(c => c.NestedSequence is not null) &&
                    !window.Clips.Any(c => !c.IsAudio &&
                        (c.PreviewVideoPath is not null || c.IsStillImage)) &&
                    window.Clips.Any(c => !c.IsAudio) &&
                    window.Clips.Where(c => !c.IsAudio)
                        .All(c => FfmpegMediaService.CanUseD3D11(c.SourcePath));
                string? previousFailure = null;

                while (!token.IsCancellationRequested && frameIndex < expectedFrames)
                {
                    var backend = cuda ? VideoDecodeBackend.CudaCompositing :
                        hardware ? VideoDecodeBackend.Direct3D11 :
                            VideoDecodeBackend.Software;
                    var currentIndex = frameIndex;
                    RendererProfiler.SetBackend(backend.ToString());
                    Process? process = null;
                    Task<string>? stderr = null;
                    string? script = null;
                    try
                    {
                        var attempt = currentIndex == 0 ? window :
                            TimelinePreviewGraph.Slice(window,
                                currentIndex / (double)sequence.FramesPerSecond,
                                window.DurationSeconds - currentIndex / (double)sequence.FramesPerSecond);
                        // Build a stream-specific graph before assigning
                        // FFmpeg input indices. Audio-only sources never
                        // start decoders in the video worker.
                        var videoAttempt = TimelinePreviewGraph.ForVideo(attempt);
                        var renderSize = AdaptivePreviewPolicy.Resolution(
                            videoAttempt, ResolutionMode, SlowPreviewWindows);
                        var firstFrameAt = Stopwatch.GetTimestamp();
                        script = await WriteScriptAsync(
                            TimelinePreviewGraph.VideoFilter(videoAttempt,
                                hardware, cuda, renderSize.Width, renderSize.Height), token);
                        process = StartProcess(videoAttempt, script,
                            video: true, hardware: hardware,
                            maxFrames: expectedFrames - currentIndex,
                            cudaCompositing: cuda);
                        if (!RememberVideo(process, generation)) return;
                        using var cancellation = token.Register(
                            () => FfmpegMediaService.Kill(process));
                        stderr = ReadLastErrorsAsync(process.StandardError);

                        var announced = false;
                        while (!token.IsCancellationRequested &&
                               frameIndex < expectedFrames)
                        {
                            var pixels = ArrayPool<byte>.Shared.Rent(FrameBytes);
                            var queued = false;
                            try
                            {
                                try
                                {
                                    // An FFmpeg child can remain alive but stop producing
                                    // frames after a device/driver failure. A bounded read
                                    // detects that stall, triggering the existing GPU ->
                                    // software fallback instead of freezing playback.
                                    using var readDeadline =
                                        CancellationTokenSource.CreateLinkedTokenSource(token);
                                    readDeadline.CancelAfter(TimeSpan.FromSeconds(12));
                                    try
                                    {
                                        using var read = RendererProfiler.Measure(
                                            backend == VideoDecodeBackend.Software
                                                ? "Software composite + frame pipe"
                                                : "GPU-assisted composite + frame pipe");
                                        await process.StandardOutput.BaseStream.ReadExactlyAsync(
                                            pixels.AsMemory(0, FrameBytes), readDeadline.Token);
                                    }
                                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                                    {
                                        throw new TimeoutException(
                                            "Video decoder produced no frame for 12 seconds.");
                                    }
                                }
                                catch (EndOfStreamException) { break; }

                                if (!announced)
                                {
                                    RendererProfiler.Observe("Video first frame latency",
                                        Stopwatch.GetElapsedTime(firstFrameAt).TotalMilliseconds);
                                    BackendChanged?.Invoke(generation, backend,
                                        previousFailure);
                                    announced = true;
                                }
                                using (RendererProfiler.Measure("Video frame queue wait"))
                                    await writer.WriteAsync(new PreviewFrame(
                                        generation, pixels,
                                        position + frameIndex / (double)sequence.FramesPerSecond), token);
                                queued = true;
                                frameIndex++;
                            }
                            finally
                            {
                                if (!queued) ArrayPool<byte>.Shared.Return(pixels);
                            }
                        }

                        if (token.IsCancellationRequested) return;
                        await process.WaitForExitAsync(token);
                        if (process.ExitCode != 0 || frameIndex == currentIndex ||
                            frameIndex < expectedFrames - 1)
                            throw new InvalidOperationException(
                                $"FFmpeg composite {backend} decoder failed at frame " +
                                $"{frameIndex}/{expectedFrames}: " +
                                (stderr is null ? "" : await stderr));
                        break;
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        if (!cuda && !hardware) throw;
                        RendererProfiler.Fallback();
                        if (cuda)
                        {
                            GpuCompositingSupport.MarkUnavailable();
                            cuda = false;
                        }
                        else
                        {
                            foreach (var clip in window.Clips.Where(c => !c.IsAudio))
                                FfmpegMediaService.RememberGpuFailure(clip.SourcePath);
                            hardware = false;
                        }
                        previousFailure = ShortMessage(ex.Message);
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
                        RendererProfiler.Finished(process);
                        process?.Dispose();
                        Delete(script);
                    }
                }
                position = Math.Round((position + window.DurationSeconds) * sequence.FramesPerSecond) / sequence.FramesPerSecond;
            }
            writer.TryComplete();
        }
        catch (OperationCanceledException) { writer.TryComplete(); }
        catch (Exception ex) { writer.TryComplete(ex); }
        finally
        {
            // Early returns on mid-window cancellation also need to close
            // the queue: multicam video-only handoff waits for the old
            // reader to complete without cancelling the audio clock.
            writer.TryComplete();
        }
    }

    private async Task ProduceAudioAsync(RenderSequence sequence, double start,
        BufferedWaveProvider pcm, TaskCompletionSource<bool> primed,
        int generation, CancellationToken token, double playbackEnd)
    {
        Process? process = null;
        Task<string>? stderr = null;
        string? script = null;
        try
        {
            var position = start;
            var block = new byte[16384];
            var bytesPerSecond = SampleRate * Channels * BytesPerSample;
            var primeBytes = (int)(bytesPerSecond * AudioPrimeSeconds);
            var maxBufferedBytes = (int)(bytesPerSecond * AudioLookAheadSeconds);
            while (!token.IsCancellationRequested &&
                   position < playbackEnd - .25 / sequence.FramesPerSecond)
            {
                var window = TimelinePreviewGraph.Slice(sequence, position,
                    Math.Min(TimelinePreviewGraph.WindowSeconds, playbackEnd - position));
                var end = position + window.DurationSeconds;
                var startSample = (long)Math.Round(position * SampleRate);
                var endSample = (long)Math.Round(end * SampleRate);
                var remaining = (endSample - startSample) *
                    Channels * BytesPerSample;

                try
                {
                    // Avoid opening silent/muted/unlinked video inputs
                    // and unused track media in the audio subprocess.
                    var audioWindow = TimelinePreviewGraph.ForAudio(window);
                    script = await WriteScriptAsync(
                        TimelinePreviewGraph.AudioFilter(audioWindow), token);
                    process = StartProcess(audioWindow, script, video: false,
                        hardware: false, maxFrames: 0);
                    if (!RememberAudio(process, generation)) return;
                    using var cancellation = token.Register(
                        () => FfmpegMediaService.Kill(process));
                    stderr = ReadLastErrorsAsync(process.StandardError);

                    while (remaining > 0 && !token.IsCancellationRequested)
                    {
                        // Decode several seconds ahead of the output device,
                        // including the NEXT window before the current audio
                        // reaches its boundary. Never discard overflow bytes.
                        while (pcm.BufferedBytes > maxBufferedBytes)
                            await Task.Delay(10, token);

                        var request = (int)Math.Min(block.Length, remaining);
                        var count = await process.StandardOutput.BaseStream.ReadAsync(
                            block.AsMemory(0, request), token);
                        if (count == 0) break;
                        pcm.AddSamples(block, 0, count);
                        remaining -= count;
                        if (pcm.BufferedBytes >= primeBytes)
                            primed.TrySetResult(true);
                    }

                    if (token.IsCancellationRequested) return;
                    // Some filters/codecs round their final packet up
                    // past the requested sample count. Drain any surplus
                    // instead of blocking FFmpeg on its stdout pipe.
                    await process.StandardOutput.BaseStream.CopyToAsync(
                        Stream.Null, token);
                    await process.WaitForExitAsync(token);
                    if (process.ExitCode != 0 || remaining > bytesPerSecond / 100)
                        throw new InvalidOperationException(
                            $"FFmpeg audio mix incomplete ({remaining} bytes missing): " +
                            (stderr is null ? "" : await stderr));

                    // If FFmpeg ended a fraction of a frame early, keep the
                    // PCM sample timeline exact instead of carrying drift
                    // into every subsequent decoder window.
                    if (remaining > 0)
                        pcm.AddSamples(new byte[(int)remaining], 0, (int)remaining);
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
                        if (ReferenceEquals(_audio, process)) _audio = null;
                    }
                    process?.Dispose();
                    Delete(script);
                    process = null;
                    stderr = null;
                    script = null;
                }
                position = Math.Round(end * sequence.FramesPerSecond) / sequence.FramesPerSecond;
            }
            primed.TrySetResult(pcm.BufferedBytes > 0);
        }
        catch (OperationCanceledException) { primed.TrySetResult(false); }
        catch (Exception ex)
        {
            primed.TrySetResult(false);
            if (!token.IsCancellationRequested && generation == Generation)
                PlaybackFailed?.Invoke(generation, "Audio preview: " + ex.Message);
        }
        finally
        {
            primed.TrySetResult(false);
        }
    }

    /// <summary>
    /// Hardware waveOutGetPosition reports bytes actually played (rather
    /// than the number of bytes queued by FFmpeg). It is sampled on the
    /// presentation worker, so all video frames follow that same clock.
    /// </summary>
    private sealed class DeviceAudioClock
    {
        private readonly WaveOutEvent _output;
        private readonly int _bytesPerSecond;
        private readonly Stopwatch _watch = Stopwatch.StartNew();
        private readonly long _initial;
        private long _previous;
        private long _wraps;
        private double _lastSeconds;
        private double _lastAdvanceAt;
        private bool _deviceUnavailable;

        public DeviceAudioClock(WaveOutEvent output, int bytesPerSecond)
        {
            _output = output;
            _bytesPerSecond = bytesPerSecond;
            _initial = _previous = output.GetPosition();
        }

        public bool DeviceUnavailable => _deviceUnavailable;

        public double Seconds
        {
            get
            {
                if (_deviceUnavailable)
                    return _lastSeconds + _watch.Elapsed.TotalSeconds -
                        _lastAdvanceAt;

                try
                {
                    var position = _output.GetPosition();
                    // Some winmm drivers expose a wrapping 32-bit byte
                    // position. A long recording must survive those wraps.
                    if (position < _previous &&
                        _previous - position > int.MaxValue)
                        _wraps += 1L << 32;
                    _previous = position;
                    var elapsed = Math.Max(0, (_wraps + position - _initial) /
                        (double)_bytesPerSecond);
                    if (elapsed > _lastSeconds + .0001)
                    {
                        _lastSeconds = elapsed;
                        _lastAdvanceAt = _watch.Elapsed.TotalSeconds;
                    }
                    else if (_watch.Elapsed.TotalSeconds - _lastAdvanceAt > .75)
                    {
                        // Unplugged/unresponsive device: do not leave the
                        // video presentation thread waiting indefinitely.
                        // Continue from its last confirmed played sample.
                        _deviceUnavailable = true;
                    }
                }
                catch (Exception)
                {
                    _deviceUnavailable = true;
                    _lastAdvanceAt = _watch.Elapsed.TotalSeconds;
                }
                return _lastSeconds;
            }
        }
    }
}
