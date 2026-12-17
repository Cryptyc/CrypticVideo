using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using NAudio.Wave;
using NAudio.CoreAudioApi;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Presentation-clock observations, not decoded input FPS. Values
/// reset for each Play generation and never count invalidated angle frames.</summary>
internal sealed record PreviewPlaybackTelemetry(
    int Presented, int Dropped, double MaximumLatenessMs, double ElapsedSeconds,
    double AudioQueueMs = 0, double EndpointLeadMs = 0, long AudioUnderrunFrames = 0,
    string? AudioBackend = null);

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
        double? endAt, RealtimeAudioMix? realtimeMix, bool streamVst3, bool loop, Vst3LiveControls? vstControls,
        AudioGraphAdmission.Lease admission, INativePreviewSchedule? rolling, bool surround, bool fullAudioHistory, bool exportReference)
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
        WaveFormat audioFormat = surround ? new WaveFormatExtensible(SampleRate, 16, 6) : realtimeMix is null
            ? new WaveFormat(SampleRate, BytesPerSample * 8, Channels)
            : WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels);
        var audioSequences = realtimeMix?.Stems ?? new[] { sequence };
        var buffers = audioSequences.Select(_ => new BufferedWaveProvider(audioFormat)
        {
            BufferDuration = TimeSpan.FromSeconds(4),
            DiscardOnBufferOverflow = false,
            ReadFully = false
        }).ToArray();
        var meters = !exportReference && !surround && realtimeMix is null && AudioRoutingGraph.ActiveHere(sequence) &&
            (streamVst3 || Vst3RealtimePreview.CanStageReference(sequence)) ? new StreamBusMeters(sequence) : null;
        var managedStart = realtimeMix is null ? origin : fullAudioHistory ? 0 : Vst3RealtimePreview.WarmStart(sequence, origin);
        var renderAudio = new RealtimeAudioOutputProvider(buffers, realtimeMix,
            managedStart, playbackEnd, meters);
        using var workersCancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var audioCancel = CancellationTokenSource.CreateLinkedTokenSource(
            workersCancel.Token);
        var audioPrimed = audioSequences.Select(_ => new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();

        var videoCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            workersCancel.Token);
        lock (_gate)
            if (generation == _generation)
                _videoCancellation = videoCancellation;
        // Both backends use this one audio-master clock and bounded video
        // deadline queue. GPU-first produces ONLY timestamp tokens (zero BGRA
        // allocations, no software video FFmpeg process or frame pipe).
        var videoWorker = loop
            ? Task.Run(() => ProduceLoopVideoAsync(sequence, origin, mode, generation,
                gpuFirst, channel.Writer, videoCancellation.Token, playbackEnd, rolling))
            : gpuFirst
                ? Task.Run(() => ProduceGpuFrameTimesAsync(sequence, origin,
                    generation, channel.Writer, videoCancellation.Token, playbackEnd))
                : Task.Run(() => ProduceVideoAsync(sequence, origin,
                    mode, generation, channel.Writer, videoCancellation.Token, playbackEnd, rolling));

        // A truly video-only (or completely muted) timeline needs neither
        // an FFmpeg audio mixer nor a WaveOut device. Driving its playhead
        // from the fallback Stopwatch avoids generating/consuming millions
        // of silent PCM samples just to maintain playback timing.
        var hasAudibleAudio = audioSequences.Any(stem =>
            TimelinePreviewGraph.ForAudio(stem).Clips.Any(c =>
                c.Start < playbackEnd && c.Start + c.Duration > (exportReference ? 0 : managedStart)));
        if (!hasAudibleAudio)
            foreach (var ready in audioPrimed) ready.TrySetResult(false);
        string? workerFailure = null;
        void Fail(string message)
        {
            if (token.IsCancellationRequested || generation != Generation) return;
            if (Interlocked.CompareExchange(ref workerFailure, message, null) is null)
                workersCancel.Cancel();
        }

        async Task RunAudio(Func<Task> produce, TaskCompletionSource<bool> primed)
        {
            try { await produce(); }
            catch (OperationCanceledException) when (audioCancel.IsCancellationRequested) { }
            catch (Exception ex)
            {
                // Retirement is normal cancellation, not an active-graph
                // failure. A real producer failure wakes the video consumer
                // even if its channel is empty and cancels sibling stems.
                if (!audioCancel.IsCancellationRequested)
                    Fail("Audio preview: " + ex.Message);
                throw;
            }
            finally { primed.TrySetResult(false); }
        }

        var referenceAudio = !exportReference && !surround && !streamVst3 && realtimeMix is null &&
            !Vst3AudioPreparation.HasEffects(sequence) && Vst3RealtimePreview.CanStageReferenceWithinBudget(sequence);
        var audioWorker = !hasAudibleAudio ? Task.CompletedTask :
            streamVst3 ? Task.Run(() => RunAudio(() => Vst3RealtimePreview.ProduceAsync(sequence,
                origin, playbackEnd, buffers[0], audioPrimed[0], audioCancel.Token,
                wholeLoop: loop, live: vstControls, meters: meters, surround: surround), audioPrimed[0])) :
            realtimeMix is not null
                ? Task.WhenAll(audioSequences.Select((stem, index) => Task.Run(() =>
                    RunAudio(() => Vst3RealtimePreview.ProduceFloatStemAsync(stem, managedStart, playbackEnd,
                        buffers[index], audioPrimed[index], audioCancel.Token), audioPrimed[index]))))
                : referenceAudio
                    ? Task.Run(() => RunAudio(() => Vst3RealtimePreview.ProduceReferenceAsync(sequence,
                        origin, playbackEnd, buffers[0], audioPrimed[0], loop, audioCancel.Token, meters: meters), audioPrimed[0]))
                    : Task.Run(() => RunAudio(() => ProduceAudioAsync(sequence, origin, buffers[0], audioPrimed[0],
                        generation, audioCancel.Token, playbackEnd, false, loop, surround, exportReference), audioPrimed[0]));
        var playbackToken = workersCancel.Token;

        IWavePlayer? output = null;
        DeviceAudioClock? audioClock = null;
        AudioDeliveryCounter? delivery = null;
        AudioGraphHandoff? handoff = null;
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
        var audioStartup = Stopwatch.StartNew();
        var loopSeconds = loop ? LoopPcmProvider.Frames(origin, playbackEnd) / (double)SampleRate : 0;

        void CheckAudioHealth()
        {
            AudioGraphAdmission.ObservePlayback();
            if (Volatile.Read(ref workerFailure) is { } failure)
                throw new InvalidOperationException(failure);
            if (handoff?.Failure is { } handoffError)
                throw new InvalidOperationException(handoffError);
            if (audioClock is null) return;
            _ = audioClock.Seconds;
            if (audioClock.DeviceUnavailable)
                throw new InvalidOperationException("Audio preview: output device clock stopped.");
            var underruns = handoff?.UnderrunFrames ?? renderAudio.UnderrunFrames;
            if (underruns > 0)
                throw new InvalidOperationException("Audio preview: PCM underrun; playback stopped to preserve sync.");
            if (generation == Generation)
                DeviceClockObserved?.Invoke(generation, audioClock.RawSeconds, underruns);
        }

        try
        {
            while (!playbackToken.IsCancellationRequested)
            {
              await foreach (var frame in ReadFramesWithWatchdog(channel.Reader,
                  CheckAudioHealth, playbackToken, () => clockStarted))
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
                            var results = await Task.WhenAll(audioPrimed.Select(p => p.Task)).WaitAsync(
                                TimeSpan.FromSeconds(streamVst3 || loop || referenceAudio || exportReference || realtimeMix is not null
                                    ? 30 : 8), playbackToken);
                            ready = results.All(result => result);
                            if (ready && realtimeMix is not null)
                            {
                                using var warmup = CancellationTokenSource.CreateLinkedTokenSource(playbackToken);
                                if (!fullAudioHistory) warmup.CancelAfter(TimeSpan.FromSeconds(30));
                                try { await renderAudio.PrimeHistoryAsync(managedStart, origin, warmup.Token); }
                                catch (OperationCanceledException) when (!playbackToken.IsCancellationRequested)
                                { throw new TimeoutException("Managed audio history preparation timed out."); }
                            }
                        }
                        catch (TimeoutException)
                        {
                            if (hasAudibleAudio)
                                throw new InvalidOperationException("Audio preview: audio preparation timed out.");
                        }
                        if (hasAudibleAudio && !ready)
                            throw new InvalidOperationException("Audio preview: audio could not be prepared.");

                        if (ready)
                        {
                            try
                            {
                                IWaveProvider source = renderAudio;
                                if (loop)
                                {
                                    // The short trim range fits in the existing bounded
                                    // queue. Require a complete successful render before
                                    // opening the endpoint; never replay a partial range.
                                    await audioWorker.WaitAsync(TimeSpan.FromSeconds(30), playbackToken);
                                    var bytes = checked((int)(LoopPcmProvider.Frames(origin, playbackEnd) * audioFormat.BlockAlign));
                                    if (buffers[0].BufferedBytes != bytes)
                                        throw new InvalidDataException("Trim loop PCM length mismatch.");
                                    var samples = new byte[bytes];
                                    if (buffers[0].Read(samples, 0, bytes) != bytes)
                                        throw new EndOfStreamException("Trim loop PCM incomplete.");
                                    source = new LoopPcmProvider(samples, audioFormat);
                                }
                                else if (!strictAudio && !surround && !exportReference && !(fullAudioHistory && realtimeMix is not null))
                                {
                                    var initial = new AudioGraphLease(renderAudio, buffers, realtimeMix,
                                        vstControls, audioCancel, audioWorker, ownsCancel: false, admission: admission);
                                    handoff = new AudioGraphHandoff(initial, origin, playbackEnd,
                                        sequence.FramesPerSecond, playbackToken, Fail);
                                    source = handoff.Provider;
                                }
                                void Levels(double left, double right)
                                    {
                                        if (generation == Generation)
                                        {
                                            AudioLevels?.Invoke(generation, left, right);
                                            var peaks = handoff is null ? renderAudio.ReadBusPeaks() : handoff.ReadBusPeaks();
                                            BusLevels?.Invoke(generation, peaks);
                                        }
                                    }
                                void Telemetry(AudioMonitorSnapshot snapshot)
                                {
                                    if (generation == Generation)
                                        AudioTelemetry?.Invoke(generation, snapshot);
                                }
                                IWaveProvider metered = surround
                                    ? new SurroundPeakMeter(source, Levels, Telemetry)
                                    : new StereoPeakMeter(source, Levels, Telemetry);
                                delivery = new AudioDeliveryCounter(metered);
                                output = OpenAudioDevice(delivery, out audioClock);
                                playbackToken.ThrowIfCancellationRequested();
                                if (!StartOutput(output, generation, handoff)) return;
                                audioClock.MarkStarted();
                                RendererProfiler.Observe("Audio device startup (ms)",
                                    audioStartup.Elapsed.TotalMilliseconds);
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                // The outer owner stops and disposes the
                                // endpoint exactly once, before retiring leases.
                                throw new InvalidOperationException(
                                    "Audio preview: audio device could not start: " + ex.Message, ex);
                            }
                        }
                        else
                            audioCancel.Cancel();

                        fallbackClock.Start();
                        clockStarted = true;
                    }

                    var due = Math.Max(0, frame.TimelineTime - origin) +
                        frame.LoopIteration * loopSeconds;
                    double Elapsed()
                    {
                        CheckAudioHealth();
                        return audioClock?.Seconds ?? fallbackClock.Elapsed.TotalSeconds;
                    }

                    // WaveOut's output position (bytes played at 48 kHz) is
                    // the master clock. Backpressure on the video producer
                    // holds memory use down without stretching the audio.
                    while (!playbackToken.IsCancellationRequested &&
                           !HasVideoSwitchAt(frame.TimelineTime))
                    {
                        var remaining = due - Elapsed();
                        if (remaining <= .002) break;
                        await Task.Delay(TimeSpan.FromMilliseconds(
                            Math.Clamp(remaining * 1000, 1, 16)), playbackToken);
                    }

                    playbackToken.ThrowIfCancellationRequested();
                    if (generation != Generation) return;
                    if (HasVideoSwitchAt(frame.TimelineTime)) continue;
                    var late = Elapsed() - due;
                    if (generation == Generation) Interlocked.Increment(ref _presentationTicks);
                    // When the video decoder stalls, drop stale frames and
                    // catch up to the audible clock instead of letting the
                    // audio run increasingly ahead of the image.
                    if (shownFrames == 0 || late < .095 ||
                        (frame.Pixels.Length==0 && GpuFrameDeadlineDue is not null))
                    {
                        using var present = RendererProfiler.Measure("Frame delivery to UI");
                        if (frame.Pixels.Length == 0)
                        {
                            // The native compositor owns all GPU surfaces. A
                            // false result means the bounded GPU pool was busy;
                            // count this as a drop without delaying audio.
                            var timed=GpuFrameDeadlineDue;
                            var native=GpuFrameDue;
                            // Convert the remaining audio-clock allowance to
                            // a monotonic deadline before dispatching to UI.
                            var remaining=due+Math.Min(.095,2/sequence.FramesPerSecond)-Elapsed();
                            var deadline=Stopwatch.GetTimestamp()+
                                (long)(Math.Max(0,remaining)*Stopwatch.Frequency);
                            bool presented=timed is not null
                                ? await timed(generation,frame.TimelineTime,deadline)
                                : native is not null && await native(generation,frame.TimelineTime);
                            if(generation!=Generation)return;
                            if(presented)shownFrames++;
                            else droppedFrames++;
                            late=Math.Max(late,Elapsed()-due);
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
                    else
                    {
                        droppedFrames++;
                        // Even a dropped software frame owns its interval.
                        // Do not leave an old HDR surface or scopes visible
                        // through a late/short software fallback region.
                        if(rolling is not null && frame.Pixels.Length!=0 &&
                            RollingSoftwareFrameSkipped is {} skipped)
                            await skipped(generation,frame.TimelineTime);
                        if(generation!=Generation)return;
                    }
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
                        var queueMs = 0d;
                        var endpointMs = 0d;
                        if (audioClock is not null)
                        {
                            queueMs = loop ? loopSeconds * 1000 :
                                handoff?.QueueMs ?? buffers.Min(b => b.BufferedBytes * 1000d / b.WaveFormat.AverageBytesPerSecond);
                            endpointMs = Math.Max(0, ((delivery?.SubmittedSeconds ?? 0) - audioClock.Seconds) * 1000);
                            if (handoff is null) renderAudio.PublishPerformance();
                            else handoff.PublishPerformance();
                            RendererProfiler.Observe("Audio PCM lookahead (ms)", queueMs);
                            RendererProfiler.Observe("Audio estimated endpoint lead (ms)", endpointMs);
                            RendererProfiler.Observe("Audio underrun frames", handoff?.UnderrunFrames ?? renderAudio.UnderrunFrames);
                            RendererProfiler.Observe("Audio device clock vs wall (ms)",
                                (fallbackClock.Elapsed.TotalSeconds - audioClock.Seconds) * 1000);
                        }
                        PlaybackTelemetry?.Invoke(generation, new PreviewPlaybackTelemetry(
                            shownFrames, droppedFrames, maxLatenessMs, Math.Max(0, Elapsed()),
                            queueMs, endpointMs, handoff?.UnderrunFrames ?? renderAudio.UnderrunFrames,
                            output is WasapiOut ? "WASAPI" : output is WaveOutEvent ? "WaveOut" : null));
                        telemetryWatch.Restart();
                        maxLatenessMs = 0;
                    }
                }
                finally
                {
                    if (frame.Pixels.Length != 0) ArrayPool<byte>.Shared.Return(frame.Pixels);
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

            playbackToken.ThrowIfCancellationRequested();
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
                    CheckAudioHealth();
                    return audioClock?.Seconds ?? fallbackClock.Elapsed.TotalSeconds;
                }
                while (!playbackToken.IsCancellationRequested &&
                       generation == Generation && Elapsed() < end)
                    await Task.Delay(TimeSpan.FromMilliseconds(
                        Math.Clamp((end - Elapsed()) * 1000, 1, 15)), playbackToken);
            }

            playbackToken.ThrowIfCancellationRequested();
            if (!token.IsCancellationRequested && generation == Generation)
            {
                // PCM is bounded to the requested end; stop the output before
                // notifying the UI, rather than waiting for its dispatcher.
                try { output?.Stop(); }
                catch (Exception ex) { DiagnosticsLog.LogIgnored("Timeline audio boundary stop", ex); }
                SegmentFinished?.Invoke(generation, playbackEnd);
            }
        }
        catch (OperationCanceledException) when (playbackToken.IsCancellationRequested)
        {
            if (Volatile.Read(ref workerFailure) is { } error &&
                !token.IsCancellationRequested && generation == Generation)
                PlaybackFailed?.Invoke(generation, error);
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && generation == Generation)
                PlaybackFailed?.Invoke(generation, Volatile.Read(ref workerFailure) ?? ex.Message);
        }
        finally
        {
            // Cancellation callbacks can throw (including linked children).
            // Never skip endpoint stop, producer joins or lease retirement.
            try { await workersCancel.CancelAsync().ConfigureAwait(false); }
            catch (Exception ex) { DiagnosticsLog.LogIgnored("Timeline worker cancellation", ex); }
            try { await audioCancel.CancelAsync().ConfigureAwait(false); }
            catch (Exception ex) { DiagnosticsLog.LogIgnored("Timeline audio cancellation", ex); }
            // End callback reads before retiring graph leases.
            try { output?.Stop(); }
            catch (Exception ex) { DiagnosticsLog.LogIgnored("Timeline audio device stop", ex); }
            if (handoff is not null)
            {
                try { await handoff.DisposeAsync(); }
                catch (Exception ex) { DiagnosticsLog.LogIgnored("Audio graph handoff cleanup", ex); }
            }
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
                if (frame.Pixels.Length != 0) ArrayPool<byte>.Shared.Return(frame.Pixels);

            try { output?.Stop(); } catch (Exception ex) { DiagnosticsLog.LogIgnored("Timeline audio device stop", ex); }
            output?.Dispose();
            lock (_gate)
            {
                if (generation == _generation)
                {
                    _playing = false;
                    _gpuFirst = false;
                    _video = null;
                    _audioProcesses.Clear();
                    _realtimeAudioMix = null;
                    _vst3LiveControls = null;
                    _audioHandoff = null;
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
    internal static async IAsyncEnumerable<PreviewFrame> ReadFramesWithWatchdog(
        ChannelReader<PreviewFrame> reader, Action checkHealth,
        [EnumeratorCancellation] CancellationToken token, Func<bool> started)
    {
        while (true)
        {
            var ready = reader.WaitToReadAsync(token).AsTask();
            var waiting = Stopwatch.StartNew();
            while (!ready.IsCompleted)
            {
                try { await ready.WaitAsync(TimeSpan.FromMilliseconds(100), token); }
                catch (TimeoutException)
                {
                    checkHealth();
                    // A video decoder can hang on a damaged file or remote
                    // drive after audio has started. Do not leave the output
                    // playing indefinitely without any picture deadlines.
                    if (waiting.Elapsed > TimeSpan.FromSeconds(started() ? 10 : 30))
                        throw new TimeoutException("Video preview: decoder stopped producing frames.");
                }
            }
            if (!await ready) yield break;
            while (reader.TryRead(out var frame)) yield return frame;
        }
    }

    private async Task ProduceLoopVideoAsync(RenderSequence sequence, double origin,
        PreviewDecodeMode mode, int generation, bool gpuFirst,
        ChannelWriter<PreviewFrame> writer, CancellationToken token, double playbackEnd,
        INativePreviewSchedule? rolling)
    {
        try
        {
            for (long iteration = 0; !token.IsCancellationRequested; iteration++)
            {
                var queue = Channel.CreateBounded<PreviewFrame>(new BoundedChannelOptions(2)
                { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
                using var passCancel = CancellationTokenSource.CreateLinkedTokenSource(token);
                var producer = gpuFirst
                    ? Task.Run(() => ProduceGpuFrameTimesAsync(sequence, origin, generation,
                        queue.Writer, passCancel.Token, playbackEnd))
                    : Task.Run(() => ProduceVideoAsync(sequence, origin, mode, generation,
                        queue.Writer, passCancel.Token, playbackEnd, rolling));
                var count = 0;
                try
                {
                    await foreach (var frame in queue.Reader.ReadAllAsync(token))
                    {
                        try
                        {
                            await writer.WriteAsync(frame with { LoopIteration = iteration }, token);
                            count++;
                        }
                        catch
                        {
                            if (frame.Pixels.Length != 0) ArrayPool<byte>.Shared.Return(frame.Pixels);
                            throw;
                        }
                    }
                    await producer;
                    if (count == 0 && !token.IsCancellationRequested)
                        throw new InvalidOperationException("Trim loop returned no frames.");
                }
                finally
                {
                    passCancel.Cancel();
                    try { await producer; }
                    catch (OperationCanceledException) { }
                    finally
                    {
                        while (queue.Reader.TryRead(out var frame))
                            if (frame.Pixels.Length != 0) ArrayPool<byte>.Shared.Return(frame.Pixels);
                    }
                }
            }
            writer.TryComplete();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { writer.TryComplete(); }
        catch (Exception ex) { writer.TryComplete(ex); }
    }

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
        ChannelWriter<PreviewFrame> writer, CancellationToken token, double playbackEnd,
        INativePreviewSchedule? rolling = null)
    {
        try
        {
            var rate = sequence.FrameRate;
            var endFrame = SequenceTimecode.LastExclusive(playbackEnd, rate);
            var position = SequenceTimecode.SnapSeconds(start, rate);
            while (!token.IsCancellationRequested &&
                   SequenceTimecode.FrameAt(position, rate) < endFrame)
            {
                // Native spans contribute timestamp tokens only. Software
                // windows and cache reads are bounded to the exact fallback
                // span, so no duplicate decoder or BGRA pipe runs for GPU frames.
                var first = SequenceTimecode.FrameAt(position, rate);
                var span = rolling?.SpanAtFrame(first);
                var spanEnd = span is null ? endFrame : Math.Min(endFrame, span.End);
                if (span?.Plan is not null)
                {
                    for (var frame = first; frame < spanEnd; frame++)
                    {
                        token.ThrowIfCancellationRequested();
                        await writer.WriteAsync(new PreviewFrame(generation, Array.Empty<byte>(),
                            SequenceTimecode.SecondsAt(frame, rate)), token);
                    }
                    position = SequenceTimecode.SecondsAt(spanEnd, rate);
                    continue;
                }
                // Cached tiles are frame-accurate, lossless FFV1. Prefer
                // them to rebuilding FFmpeg's full multi-input effect graph.
                // Failed cache reads invalidate the tile and resume live.
                if (RenderCache is { } cache &&
                    cache.TryGet(sequence, position, out var segment,
                        out var frameOffset) && segment is not null)
                {
                    var frames = Math.Min(segment.FrameCount - frameOffset,
                        checked((int)Math.Min(int.MaxValue, spanEnd - SequenceTimecode.FrameAt(position, rate))));
                    RendererProfiler.CacheHit();
                    var played = await ProduceCachedFramesAsync(cache,
                        segment, frameOffset, position, frames, generation,
                        writer, token);
                    if (played > 0)
                        position = SequenceTimecode.SecondsAt(SequenceTimecode.FrameAt(position, rate) + played, rate);
                    if (played == frames || SequenceTimecode.FrameAt(position, rate) >= spanEnd) continue;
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
                    Math.Min(windowSeconds, SequenceTimecode.SecondsAt(spanEnd, rate) - position));
                var expectedFrames = Math.Min(
                    SequenceTimecode.VideoFrameCount(window.DurationSeconds, rate),
                    checked((int)(spanEnd - SequenceTimecode.FrameAt(position, rate))));
                if (expectedFrames <= 0)
                    throw new InvalidOperationException("Video window made no frame progress.");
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
                    OpticalReversePreparation? reverse=null;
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
                        reverse=await OpticalReversePreparation.PrepareAsync(videoAttempt,token,preview:true);
                        videoAttempt=reverse.Sequence;
                        if(reverse.Changed){cuda=false;hardware=false;backend=VideoDecodeBackend.Software;}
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

                                SoftwareFrameProduced?.Invoke(generation,
                                    position + frameIndex / (double)sequence.FramesPerSecond);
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
                            frameIndex < expectedFrames)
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
                        if(reverse is not null)await reverse.DisposeAsync();
                        Delete(script);
                    }
                }
                position = SequenceTimecode.SecondsAt(
                    SequenceTimecode.FrameAt(position, rate) + expectedFrames, rate);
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
        int generation, CancellationToken token, double playbackEnd, bool floatAudio, bool wholeLoop,
        bool surround = false, bool exportReference = false)
    {
        Process? process = null;
        Task<string>? stderr = null;
        string? script = null;
        try
        {
            var position = exportReference ? 0 : start;
            var block = new byte[16384];
            var frameBytes = pcm.WaveFormat.BlockAlign;
            var bytesPerSecond = pcm.WaveFormat.AverageBytesPerSecond;
            var discard = exportReference ? checked((long)Math.Round(start * SampleRate) * frameBytes) : 0L;
            var primeBytes = (int)(bytesPerSecond * AudioPrimeSeconds);
            var maxBufferedBytes = (int)(bytesPerSecond * (wholeLoop ? 3.5 : AudioLookAheadSeconds));
            while (!token.IsCancellationRequested &&
                   position < playbackEnd - .25 / sequence.FramesPerSecond)
            {
                var window = exportReference ? sequence : TimelinePreviewGraph.Slice(sequence, position,
                    RealtimeAudioMix.WindowSeconds(sequence, position, playbackEnd), videoClock: false);
                var end = position + window.DurationSeconds;
                var startSample = (long)Math.Round(position * SampleRate);
                var endSample = (long)Math.Round(end * SampleRate);
                var remaining = (endSample - startSample) * frameBytes;
                var carry = 0;

                try
                {
                    // Avoid opening silent/muted/unlinked video inputs
                    // and unused track media in the audio subprocess.
                    var audioWindow = TimelinePreviewGraph.ForAudio(window);
                    script = await WriteScriptAsync(exportReference
                        ? AudioReferencePolicy.BuildGraph(audioWindow, surround)
                        : TimelinePreviewGraph.AudioFilter(audioWindow, surround), token);
                    process = StartProcess(audioWindow, script, video: false,
                        hardware: false, maxFrames: 0, floatAudio: floatAudio, audioChannels: pcm.WaveFormat.Channels);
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

                        var request = (int)Math.Min(block.Length - carry, remaining);
                        var count = await process.StandardOutput.BaseStream.ReadAsync(
                            block.AsMemory(carry, request), token);
                        if (count == 0) break;
                        var total = carry + count;
                        var aligned = total - total % frameBytes;
                        var skip = (int)Math.Min(discard, aligned);
                        discard -= skip;
                        if (aligned > skip) pcm.AddSamples(block, skip, aligned - skip);
                        carry = total - aligned;
                        if (carry > 0) Buffer.BlockCopy(block, aligned, block, 0, carry);
                        remaining -= count;
                        if (!wholeLoop && pcm.BufferedBytes >= primeBytes)
                            primed.TrySetResult(true);
                    }

                    if (token.IsCancellationRequested) return;
                    // Some filters/codecs round their final packet up
                    // past the requested sample count. Drain any surplus
                    // instead of blocking FFmpeg on its stdout pipe.
                    await process.StandardOutput.BaseStream.CopyToAsync(
                        Stream.Null, token);
                    await process.WaitForExitAsync(token);
                    if (process.ExitCode != 0 || carry != 0 || discard != 0 ||
                        (exportReference ? remaining != 0 : remaining > bytesPerSecond / 100))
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
                        if (process is not null) _audioProcesses.Remove(process);
                    }
                    process?.Dispose();
                    Delete(script);
                    process = null;
                    stderr = null;
                    script = null;
                }
                position = end;
            }
            primed.TrySetResult(pcm.BufferedBytes > 0);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { primed.TrySetResult(false); }
        finally
        {
            primed.TrySetResult(false);
        }
    }

    /// <summary>
    /// Hardware output position reports bytes actually played (rather
    /// than bytes queued by FFmpeg). Both endpoints use their own hardware
    /// format and a single presentation clock.
    /// </summary>
    private static IWavePlayer OpenAudioDevice(IWaveProvider provider, out DeviceAudioClock clock)
    {
        IWavePlayer? wasapi = null;
        try
        {
            // Shared/event-driven mode retains compatibility with the
            // endpoint's native format; the clock uses that format below.
            if (provider.WaveFormat.Channels == 6)
            {
                // WasapiOut.OutputWaveFormat is the requested stream format
                // after Init, not the endpoint mix format. Check the same
                // endpoint before opening the shared conversion stream.
                using var enumerator = new MMDeviceEnumerator();
                using var endpoint = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
                // MMDevice.AudioClient creates a separate owned client.
                // WasapiOut owns/disposes that client; MMDevice.Dispose
                // only releases cached meter/session/volume objects.
                wasapi = new WasapiOut(endpoint, AudioClientShareMode.Shared, true, 50);
                if (!SurroundEndpointPolicy.SupportsDiscrete51(((IWavePosition)wasapi).OutputWaveFormat))
                    throw new InvalidOperationException("Configure the Windows default endpoint for 5.1 back speakers (FL FR FC LFE BL BR). Other masks are not supported.");
            }
            else wasapi = new WasapiOut(AudioClientShareMode.Shared, true, 50);
            wasapi.Init(provider);
            // Validate the clock before accepting this endpoint, rather
            // than losing the WaveOut fallback on an unusable WASAPI clock.
            clock = new DeviceAudioClock((IWavePosition)wasapi);
            return wasapi;
        }
        catch (Exception ex) when (!UiErrorGuard.IsFatal(ex))
        {
            DiagnosticsLog.LogIgnored("WASAPI preview initialization", ex);
            try { wasapi?.Dispose(); }
            catch (Exception cleanup) { DiagnosticsLog.LogIgnored("WASAPI cleanup", cleanup); }
            if (provider.WaveFormat.Channels == 6)
                throw new InvalidOperationException("5.1 monitoring requires a compatible WASAPI endpoint. Switch to stereo or configure Windows for 5.1.", ex);
        }
        var legacy = new WaveOutEvent { DesiredLatency = 90, NumberOfBuffers = 3 };
        try
        {
            legacy.Init(provider);
            clock = new DeviceAudioClock(legacy);
            return legacy;
        }
        catch { legacy.Dispose(); throw; }
    }

    private sealed class AudioDeliveryCounter : IWaveProvider
    {
        private readonly IWaveProvider _source;
        private long _bytes;
        public AudioDeliveryCounter(IWaveProvider source) => _source = source;
        public WaveFormat WaveFormat => _source.WaveFormat;
        public double SubmittedSeconds => Interlocked.Read(ref _bytes) /
            (double)WaveFormat.AverageBytesPerSecond;
        public int Read(byte[] buffer, int offset, int count)
        {
            var read = _source.Read(buffer, offset, count);
            Interlocked.Add(ref _bytes, read);
            return read;
        }
    }

    private sealed class DeviceAudioClock
    {
        private readonly IWavePosition _output;
        private readonly int _bytesPerSecond;
        private readonly Stopwatch _watch = new();
        private readonly long _initial;
        private long _previous;
        private long _wraps;
        private double _lastSeconds;
        private double _lastAdvanceAt;
        private bool _deviceUnavailable;

        public DeviceAudioClock(IWavePosition output)
        {
            _output = output;
            _bytesPerSecond = output.OutputWaveFormat.AverageBytesPerSecond;
            if (_bytesPerSecond <= 0) throw new InvalidOperationException("Invalid audio endpoint clock format.");
            _initial = _previous = output.GetPosition();
        }

        public void MarkStarted() => _watch.Restart();

        public bool DeviceUnavailable => _deviceUnavailable;
        // Unlike Seconds, this is the un-clamped (apart from zero) actual
        // device sample position and can expose a backward/reset discontinuity.
        public double RawSeconds => Math.Max(0, (_wraps + _previous - _initial) /
            (double)_bytesPerSecond);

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
                    if (_output is WaveOutEvent && position < _previous &&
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
