using System.Diagnostics;
using System.Globalization;
using NAudio.Wave;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Bounded-window realtime FFmpeg compositor. Video and mixed stereo PCM
/// are decoded ahead of playback independently. A single WASAPI (or WaveOut
/// compatibility) device runs continuously across audio windows; video is presented
/// against its output-device sample position rather than an unrelated timer.
///
/// The filter graph is shared with MP4 export, so video layering, transforms,
/// keyframes, gains and fades use the same rendering rules.
/// </summary>
internal sealed partial class FfmpegTimelinePreviewPlayer : IDisposable
{
    private const int FrameBytes = FfmpegMediaService.FrameByteCount;
    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const int BytesPerSample = 2;

    private readonly object _gate = new();
    private CancellationTokenSource? _cancel;
    private Process? _video;
    private readonly HashSet<Process> _audioProcesses = new();
    private readonly HashSet<Task> _playbackWorkers = new();

    // Capture all extant generations, including superseded ones, before
    // deleting any prepared media that their decoders may still have open.
    internal Task DrainPlaybackAsync()
    {
        lock (_gate) return Task.WhenAll(_playbackWorkers.ToArray());
    }
    private IWavePlayer? _output;
    private RealtimeAudioMix? _realtimeAudioMix;
    private Vst3LiveControls? _vst3LiveControls;
    private AudioGraphHandoff? _audioHandoff;
    private long _presentationTicks;
    internal long PresentationTicks => Interlocked.Read(ref _presentationTicks);
    // Producer-side observation, before a frame can be dropped by the
    // presentation clock. Used to verify that native spans never decode BGRA.
    internal event Action<int, double>? SoftwareFrameProduced;
    // Opt-in qualification observer. Real endpoint clock, not video
    // presentation timestamps or submitted PCM bytes.
    internal event Action<int, double, long>? DeviceClockObserved;
    private CancellationTokenSource? _videoCancellation;
    private VideoSwitchRequest? _videoSwitch;
    private sealed record VideoSwitchRequest(RenderSequence Sequence, double Time, int Graph);
    // Numbers the video compositors of one playback generation. Each frame
    // is stamped with its graph so the UI can reject lookahead frames of a
    // replaced graph, even one already queued for the dispatcher.
    private int _videoGraph;
    private int _generation;
    private bool _playing;
    private bool _gpuFirst;

    public event Func<PreviewFrame, Task>? FrameReady;
    /// <summary>For GPU-first mode, drive the native compositor from the
    /// same audio-master presentation clock without allocating BGRA frames
    /// or launching a second FFmpeg video compositor.</summary>
    public event Func<int, double, Task<bool>>? GpuFrameDue;
    internal event Func<int,double,long,Task<bool>>? GpuFrameDeadlineDue;
    internal event Func<int,double,Task>? RollingSoftwareFrameSkipped;
    public event Action<int, double>? SegmentFinished;
    public event Action<int, string>? PlaybackFailed;
    // Peak readings are taken from the actual post-master, post-limiter PCM
    // buffer consumed by the output device rather than the FFmpeg prebuffer.
    public event Action<int, double, double>? AudioLevels;
    internal event Action<int, BusPeak[]?>? BusLevels;
    public event Action<int, AudioMonitorSnapshot>? AudioTelemetry;
    public event Action<int, VideoDecodeBackend, string?>? BackendChanged;
    public event Action<int, PreviewPlaybackTelemetry>? PlaybackTelemetry;

    internal BackgroundPreviewCache? RenderCache { get; set; }
    private int _previewResolution = (int)PreviewResolutionMode.Adaptive;
    private int _slowPreviewWindows;

    internal PreviewResolutionMode ResolutionMode
    {
        get => (PreviewResolutionMode)Volatile.Read(ref _previewResolution);
        set => Volatile.Write(ref _previewResolution, (int)value);
    }

    internal int SlowPreviewWindows => Volatile.Read(ref _slowPreviewWindows);

    private void ObservePreviewInterval(int presented, int dropped)
    {
        var total = presented + dropped;
        if (total < 8) return;
        var previous = SlowPreviewWindows;
        if (dropped >= Math.Max(3, total / 8))
            Interlocked.Exchange(ref _slowPreviewWindows, Math.Min(4, previous + 1));
        else if (dropped == 0)
            Interlocked.Exchange(ref _slowPreviewWindows, Math.Max(0, previous - 1));
    }

    internal void TrackExistingProcessesForProfiler()
    {
        lock (_gate)
        {
            if (_video is not null) RendererProfiler.Register(_video);
            foreach (var audio in _audioProcesses) RendererProfiler.Register(audio);
        }
    }

    public int Generation => Volatile.Read(ref _generation);
    public bool IsPlaying { get { lock (_gate) return _playing; } }

    private bool _boundedPlayback;

    public int Play(RenderSequence sequence, double start,
        PreviewDecodeMode mode, bool gpuFirst = false, double? endAt = null,
        bool streamVst3 = false, bool loop = false, INativePreviewSchedule? rolling = null,
        bool surround = false, bool fullAudioHistory = false, bool exportReference = false)
    {
        Stop();
        // Keep all original clip geometry for source mapping, transitions
        // and linked audio suppression; only bound the worker's end cursor.
        if (endAt is double end)
        {
            if (!double.IsFinite(end) || end <= start || end > sequence.DurationSeconds + 1e-7)
                throw new ArgumentOutOfRangeException(nameof(endAt));
            endAt = Math.Min(end, sequence.DurationSeconds);
        }
        if (loop && (!endAt.HasValue || LoopPcmProvider.Frames(start, endAt.Value) <= 0 ||
            endAt.Value - start > LoopPcmProvider.MaximumSeconds))
            throw new ArgumentOutOfRangeException(nameof(loop), "Trim loop exceeds bounded PCM storage.");
        if (streamVst3 && !Vst3RealtimePreview.CanStreamWithinBudget(sequence, surround))
            throw new ArgumentException("Unsupported realtime VST3 graph.", nameof(sequence));
        if (surround) NativeSurroundRouting.Validate(sequence);
        if (surround && !streamVst3 && Vst3AudioPreparation.HasEffects(sequence))
            throw new ArgumentException("5.1 inserts require streaming or prepared audio.", nameof(sequence));
        if (exportReference && (streamVst3 || Vst3AudioPreparation.HasEffects(sequence)))
            throw new ArgumentException("Export-reference monitoring requires prepared VST3 stems.", nameof(sequence));
        if (exportReference && (endAt.HasValue || !AudioReferencePolicy.CanRender(sequence, surround)))
            throw new InvalidOperationException("Full export-reference monitoring exceeds its bounded graph limit or is a trim loop. Use ordinary preview.");
        var realtimeMix = exportReference || surround || endAt.HasValue || streamVst3 ? null : RealtimeAudioMix.TryCreate(sequence);
        if (realtimeMix is not null && !AudioGraphAdmission.Shared.CanFitPrimary(
            AudioGraphAdmission.Estimate(sequence, realtimeMix, false, false)))
            realtimeMix = null; // Shared bounded-window FFmpeg graph, not one decoder per strip.
        var vstControls = streamVst3 && !endAt.HasValue ? Vst3LiveControls.TryCreate(sequence, surround) : null;
        Interlocked.Exchange(ref _slowPreviewWindows, 0);
        Interlocked.Exchange(ref _presentationTicks, 0);
        var cancellation = new CancellationTokenSource();
        int generation;
        lock (_gate)
        {
            generation = ++_generation;
            _videoGraph = 0;
            _cancel = cancellation;
            _playing = true;
            _gpuFirst = gpuFirst || rolling is not null;
            _boundedPlayback = exportReference || endAt.HasValue || (fullAudioHistory && realtimeMix is not null);
            _realtimeAudioMix = realtimeMix;
            _vst3LiveControls = vstControls;
        }
        var playbackWorker = Task.Run(async () =>
        {
            try
            {
                // Reserve the whole graph before opening any of its
                // persistent children. A superseded generation releases
                // its lease only after producer cleanup.
                var reference = !exportReference && !surround && !streamVst3 && realtimeMix is null &&
                    !Vst3AudioPreparation.HasEffects(sequence) && Vst3RealtimePreview.CanStageReferenceWithinBudget(sequence);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
                limit.CancelAfter(TimeSpan.FromSeconds(8));
                using var admission = await AudioGraphAdmission.Shared.AcquirePrimaryAsync(
                    AudioGraphAdmission.Estimate(sequence, realtimeMix, streamVst3, reference, surround), limit.Token);
                limit.CancelAfter(Timeout.InfiniteTimeSpan);
                AudioGraphAdmission.ObservePlayback();
                await PlayContinuouslyAsync(sequence, start, mode,
                    generation, gpuFirst, cancellation.Token, endAt, realtimeMix, streamVst3, loop, vstControls, admission, rolling, surround, fullAudioHistory, exportReference);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (generation == Generation)
                    PlaybackFailed?.Invoke(generation, "Audio preview admission/start: " + ex.Message);
            }
            finally
            {
                lock (_gate)
                {
                    if (generation == _generation)
                    {
                        _playing = false;
                        _cancel = null;
                        _realtimeAudioMix = null;
                        _vst3LiveControls = null;
                    }
                }
                cancellation.Dispose();
            }
        });
        lock (_gate) _playbackWorkers.Add(playbackWorker);
        _ = playbackWorker.ContinueWith(completed =>
        {
            lock (_gate) _playbackWorkers.Remove(completed);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return generation;
    }

    /// <summary>Swap only the video compositor while preserving the current
    /// PCM producer, WaveOut device and audio presentation clock. Multicam
    /// angle cuts and video-only edits therefore do not interrupt the
    /// continuous master sound. <paramref name="videoGraph"/> is the number
    /// stamped on every frame the new compositor delivers.</summary>
    public bool ReplaceVideoGraph(RenderSequence sequence, double at, out int videoGraph)
    {
        CancellationTokenSource? video;
        Process? process;
        videoGraph = -1;
        lock (_gate)
        {
            if (!_playing || _gpuFirst || _boundedPlayback || _cancel is null ||
                at >= sequence.DurationSeconds - 1.0 / sequence.FramesPerSecond) return false;
            videoGraph = ++_videoGraph;
            _videoSwitch = new VideoSwitchRequest(sequence,
                Math.Round(at * sequence.FramesPerSecond) / sequence.FramesPerSecond,
                videoGraph);
            video = _videoCancellation;
            process = _video;
        }
        CancelPlaybackSafely(video, "Video graph replacement cancellation");
        FfmpegMediaService.Kill(process);
        return true;
    }

    internal bool TryUpdateRealtimeAudio(RenderSequence sequence, int generation)
    {
        RealtimeAudioMix? current;
        AudioGraphHandoff? handoff;
        lock (_gate)
        {
            if (!_playing || generation != _generation || _boundedPlayback) return false;
            current = _realtimeAudioMix;
            handoff = _audioHandoff;
        }
        if (handoff is not null) return handoff.TryUpdateManaged(sequence);
        if (current is null) return false;
        var next = RealtimeAudioMix.TryCreate(sequence);
        if (next is null || !current.CompatibleWith(next)) return false;
        lock (_gate)
        {
            if (!_playing || generation != _generation ||
                !ReferenceEquals(current, _realtimeAudioMix)) return false;
            current.Publish(next.Parameters);
            return true;
        }
    }

    internal bool TryUpdateVst3Audio(RenderSequence sequence, int generation)
    {
        Vst3LiveControls? current;
        AudioGraphHandoff? handoff;
        lock (_gate)
        {
            if (!_playing || generation != _generation || _boundedPlayback) return false;
            current = _vst3LiveControls;
            handoff = _audioHandoff;
        }
        if (handoff is not null) return handoff.TryUpdatePlugins(sequence);
        if (current is null) return false;
        var next = Vst3LiveControls.TryCreate(sequence, current.Surround);
        if (next is null || !current.CompatibleWith(next)) return false;
        lock (_gate)
        {
            if (!_playing || generation != _generation || !ReferenceEquals(current, _vst3LiveControls))
                return false;
            current.Publish(next);
            return true;
        }
    }

    internal bool TryQueueAudioGraphUpdate(RenderSequence sequence, int generation)
    {
        AudioGraphHandoff? handoff;
        lock (_gate)
        {
            if (!_playing || generation != _generation || _boundedPlayback) return false;
            handoff = _audioHandoff;
        }
        return handoff?.TryQueue(sequence) == true;
    }

    private VideoSwitchRequest? ConsumeVideoSwitch(int generation)
    {
        lock (_gate)
        {
            if (generation != _generation) return null;
            var request = _videoSwitch;
            _videoSwitch = null;
            return request;
        }
    }

    private bool HasVideoSwitchAt(double time) =>
        Volatile.Read(ref _videoSwitch) is { } request &&
        request.Time <= time + .0001;

    public void Stop()
    {
        CancellationTokenSource? cancellation;
        Process? video;
        Process[] audio;
        IWavePlayer? output;
        lock (_gate)
        {
            ++_generation;
            _playing = false;
            _gpuFirst = false;
            _videoSwitch = null;
            cancellation = _cancel;
            _cancel = null;
            video = _video;
            audio = _audioProcesses.ToArray();
            _audioProcesses.Clear();
            output = _output;
            _output = null;
            _realtimeAudioMix = null;
            _vst3LiveControls = null;
            _audioHandoff = null;
        }
        CancelPlaybackSafely(cancellation, "Timeline playback cancellation");
        FfmpegMediaService.Kill(video);
        foreach (var process in audio) FfmpegMediaService.Kill(process);
        try { output?.Stop(); } catch (Exception ex) { DiagnosticsLog.LogIgnored("Timeline audio device stop", ex); }
    }

    internal static void CancelPlaybackSafely(CancellationTokenSource? source, string operation)
    {
        try { source?.Cancel(); }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { DiagnosticsLog.LogIgnored(operation, ex); }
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

    private bool RememberAudio(Process process, int generation)
    {
        lock (_gate)
        {
            if (generation != _generation) return false;
            _audioProcesses.Add(process);
            return true;
        }
    }

    private bool StartOutput(IWavePlayer output, int generation, AudioGraphHandoff? handoff)
    {
        lock (_gate)
        {
            if (generation != _generation || !_playing) return false;
            _output = output;
            _audioHandoff = handoff;
            // Serialize publication and start against Stop: an obsolete
            // generation must never reopen its device after cancellation.
            output.Play();
            return true;
        }
    }

    internal static Process StartProcess(RenderSequence slice, string filterScript,
        bool video, bool hardware, int maxFrames,
        bool cudaCompositing = false, bool floatAudio = false, int audioChannels = 2)
    {
        if (video && (hardware || cudaCompositing))
            GpuWorkloadAdmission.Shared.RequireNativeGpu();
        if (video) slice = TemporalVideoHistory.PrepareClock(slice);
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

        if (video && cudaCompositing)
        {
            foreach (var arg in new[] { "-init_hw_device",
                "cuda=cryptic_gpu:0", "-filter_hw_device", "cryptic_gpu" })
                info.ArgumentList.Add(arg);
        }

        foreach (var clip in TimelineNestedGraph.LeafInputs(slice))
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
                info.ArgumentList.Add(slice.FrameRate.Ffmpeg);
            }
            var (seek, span) = TimeRemapFilterBuilder.InputSpan(
                clip, slice.FramesPerSecond);
            if (!clip.IsStillImage)
            {
                info.ArgumentList.Add("-ss");
                info.ArgumentList.Add(seek.ToString("0.######",
                    CultureInfo.InvariantCulture));
            }
            info.ArgumentList.Add("-t");
            info.ArgumentList.Add(span.ToString("0.######",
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
                "-vn", "-ar", "48000", "-ac", audioChannels.ToString(CultureInfo.InvariantCulture),
                "-acodec", floatAudio ? "pcm_f32le" : "pcm_s16le",
                "-f", floatAudio ? "f32le" : "s16le", "pipe:1"
            }) info.ArgumentList.Add(arg);
        }

        using var start = RendererProfiler.Measure(video ? "FFmpeg video process launch" :
            "FFmpeg audio process launch");
        return ChildProcess.StartTracked(info, "the FFmpeg timeline compositor");
    }

    /// <summary>
    /// FFV1 cache tiles contain lossless BGRA frames at the timeline's preview
    /// cadence. Decode only the requested frames, with frame-accurate seeking.
    /// This bypasses the original clips, transforms and filter graph entirely.
    /// </summary>
    private static Process StartCachedProcess(BackgroundPreviewCache.Segment segment,
        int seekFrame, int maxFrames, int width = FfmpegMediaService.PreviewWidth,
        int height = FfmpegMediaService.PreviewHeight)
    {
        var info = new ProcessStartInfo
        {
            FileName = FfmpegMediaService.FindTool("ffmpeg"),
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error",
            "-nostdin", "-threads", "2", "-ss",
            (seekFrame / segment.Fps).ToString("0.######", CultureInfo.InvariantCulture),
            "-i", segment.FilePath, "-an", "-frames:v",
            maxFrames.ToString(CultureInfo.InvariantCulture) })
            info.ArgumentList.Add(arg);
        // The foreground pipe always has a fixed 960×540 BGRA stride.
        if (segment.Width != width || segment.Height != height)
        {
            info.ArgumentList.Add("-vf");
            info.ArgumentList.Add($"scale={width}:{height}:flags=bilinear");
        }
        foreach (var arg in new[] { "-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1" })
            info.ArgumentList.Add(arg);
        return ChildProcess.StartTracked(info, "the cached preview decoder");
    }

    private async Task<int> ProduceCachedFramesAsync(
        BackgroundPreviewCache cache, BackgroundPreviewCache.Segment segment,
        int offset, double position, int count, int generation,
        System.Threading.Channels.ChannelWriter<PreviewFrame> writer,
        CancellationToken token)
    {
        Process? process = null;
        Task<string>? stderr = null;
        var decoded = 0;
        try
        {
            process = StartCachedProcess(segment, offset, count);
            if (!RememberVideo(process, generation)) return 0;
            using var canceled = token.Register(() => FfmpegMediaService.Kill(process));
            stderr = ReadLastErrorsAsync(process.StandardError);
            while (decoded < count)
            {
                var pixels = System.Buffers.ArrayPool<byte>.Shared.Rent(FrameBytes);
                var queued = false;
                try
                {
                    await process.StandardOutput.BaseStream.ReadExactlyAsync(
                        pixels.AsMemory(0, FrameBytes), token);
                    SoftwareFrameProduced?.Invoke(generation, position + decoded / segment.Fps);
                    if (decoded == 0)
                        BackendChanged?.Invoke(generation,
                            VideoDecodeBackend.CachedPreview, null);
                    await writer.WriteAsync(new PreviewFrame(
                        generation, pixels, position + decoded / segment.Fps), token);
                    queued = true;
                    decoded++;
                }
                catch (EndOfStreamException) { break; }
                finally
                {
                    if (!queued) System.Buffers.ArrayPool<byte>.Shared.Return(pixels);
                }
            }
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0 || decoded != count)
                throw new InvalidOperationException("Incomplete lossless preview cache decode.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            // A truncated/removed cache entry must never break playback;
            // the next foreground window recomposites the remaining frames.
            cache.InvalidateFile(segment);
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
        }
        return decoded;
    }

    private static async Task<bool> DecodeCachedStillBurstAsync(
        BackgroundPreviewCache cache, BackgroundPreviewCache.Segment segment,
        int offset, int count, Func<int, byte[], Task> acceptFrame,
        CancellationToken token)
    {
        Process? process = null;
        Task<string>? stderr = null;
        try
        {
            process = StartCachedProcess(segment, offset, count);
            using var canceled = token.Register(() => FfmpegMediaService.Kill(process));
            stderr = ReadLastErrorsAsync(process.StandardError);
            var frames = new byte[count][];
            // Only publish after the whole burst succeeds. If FFV1 was
            // corrupted, fall back to a real composite without stale pixels.
            for (var i = 0; i < count; i++)
            {
                frames[i] = new byte[FrameBytes];
                await process.StandardOutput.BaseStream.ReadExactlyAsync(frames[i], token);
            }
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0) throw new InvalidOperationException(
                "Cached preview decoder exited with an error.");
            for (var i = 0; i < count; i++) await acceptFrame(i, frames[i]);
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            cache.InvalidateFile(segment);
            return false;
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
        }
    }

    /// <summary>
    /// Opt-in scrub-only lossless cache stream. The older burst API staged
    /// every FFV1 output frame before publishing, which can allocate
    /// hundreds of MiB for a long seek window. This path streams one
    /// bounded 960x540 frame at a time, applies the same latest-target
    /// backpressure as the live compositor, and falls back to recompositing
    /// if the disk tile fails before its requested frames are ready.
    /// Previously published valid frames are harmless: recomposition uses
    /// the same frame keys and overwrites them with fresh output.
    /// </summary>
    // -1: corrupt/unreadable tile, -2: intentional idle-session exit,
    // >=0: number of successfully streamed frames from this cache tile.
    private static async Task<int> DecodeCachedScrubStreamAsync(
        BackgroundPreviewCache cache, BackgroundPreviewCache.Segment segment,
        int offset, int count, Func<int, byte[], Task> acceptFrame,
        Func<int, CancellationToken, Task<bool>> beforeRead,
        Func<int, bool>? shouldRetain, CancellationToken token)
    {
        Process? process = null;
        Task<string>? stderr = null;
        try
        {
            process = StartCachedProcess(segment, offset, count);
            using var canceled = token.Register(() => FfmpegMediaService.Kill(process));
            stderr = ReadLastErrorsAsync(process.StandardError);
            var decoded = 0;
            var pausedEarly = false;
            for (var i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (!await beforeRead(i, token))
                {
                    pausedEarly = true;
                    break;
                }
                var interested = shouldRetain is null || shouldRetain(i);
                var pixels = interested ? new byte[FrameBytes] :
                    System.Buffers.ArrayPool<byte>.Shared.Rent(FrameBytes);
                try
                {
                    await ScrubProcessWatchdog.ReadFrameAsync(
                        process, pixels.AsMemory(0, FrameBytes), token);
                    if (shouldRetain is null || shouldRetain(i))
                    {
                        if (!interested)
                        {
                            var copy = new byte[FrameBytes];
                            Buffer.BlockCopy(pixels, 0, copy, 0, FrameBytes);
                            await acceptFrame(i, copy);
                        }
                        else await acceptFrame(i, pixels);
                    }
                    decoded++;
                }
                finally
                {
                    if (!interested)
                        System.Buffers.ArrayPool<byte>.Shared.Return(pixels);
                }
            }
            if (pausedEarly) return -2; // Deliberate idle expiry.
            await ScrubProcessWatchdog.WaitForExitAsync(process, token);
            if (process.ExitCode != 0 || decoded != count)
                throw new InvalidOperationException(
                    "Incomplete streamed FFV1 scrub cache tile.");
            return decoded;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            cache.InvalidateFile(segment);
            return -1;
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
        }
    }

    /// <summary>Decode an exact composite frame (single-frame compatibility API).</summary>
    // Render the padded isolated source window without the ordinary still
    // API's one-frame slice. Select the desired sequence frame AFTER fps
    // conversion, source processing and the production colour pipeline.
    internal static async Task<byte[]> DecodeSourcePreviewAsync(RenderSequence window, int frame, CancellationToken token)
    {
        if (frame < 0 || frame >= SequenceTimecode.LastExclusive(window.DurationSeconds, window.FrameRate))
            throw new ArgumentOutOfRangeException(nameof(frame));
        await using var reverse=await OpticalReversePreparation.PrepareAsync(window,token,preview:true);
        window=reverse.Sequence;
        var graph = TimelinePreviewGraph.VideoFilter(window);
        const string pad = "[vout]";
        if (!graph.EndsWith(pad, StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected source preview graph output.");
        graph = graph[..^pad.Length] + "[cv_source_window];[cv_source_window]select='eq(n\\," +
            frame.ToString(CultureInfo.InvariantCulture) + ")',setpts=PTS-STARTPTS[vout]";
        var script = await WriteScriptAsync(graph, token);
        Process? process = null;
        Task<string>? stderr = null;
        try
        {
            process = StartProcess(window, script, video: true, hardware: false, maxFrames: 1);
            using var cancel = token.Register(() => FfmpegMediaService.Kill(process));
            stderr = ReadLastErrorsAsync(process.StandardError);
            var pixels = new byte[FrameBytes];
            await ScrubProcessWatchdog.ReadFrameAsync(process, pixels, token);
            await ScrubProcessWatchdog.WaitForExitAsync(process, token);
            if (process.ExitCode != 0) throw new InvalidOperationException("Source preview decoder failed: " + await stderr);
            return pixels;
        }
        finally
        {
            FfmpegMediaService.Kill(process);
            if (stderr is not null) { try { await stderr; } catch (IOException) { } catch (ObjectDisposedException) { } }
            process?.Dispose();
            File.Delete(script);
        }
    }

    public static async Task<byte[]?> DecodeStillAsync(RenderSequence sequence,
        double position, PreviewDecodeMode mode, CancellationToken token,
        PreviewResolutionMode resolution = PreviewResolutionMode.Adaptive)
    {
        byte[]? first = null;
        await DecodeStillBurstAsync(sequence, position, 1, mode,
            (_, pixels) =>
            {
                first = pixels;
                return Task.CompletedTask;
            }, token, resolution: resolution);
        return first;
    }

    /// <summary>
    /// Render exactly one paused frame at native monitoring resolution.
    /// Unlike DecodeStillBurstAsync this bypasses both 960x540 caches and
    /// proxy substitution (the caller captures the original media). The
    /// returned BGRA array is short-lived and never enters the live queue.
    /// </summary>
    /// <param name="destination">Receives width × height × 4 BGRA bytes;
    /// may be larger (for example a pooled array).</param>
    internal static bool InspectionTileSafe(RenderSequence sequence) =>
        sequence.Clips.All(c => c.Keyframes.Count == 0 && !c.TimeRemap.Enabled &&
            c.VideoTransition == VideoTransitionKind.None &&
            (c.Effects.Masks?.Count ?? 0) == 0 &&
            !(c.SoftwareEffectStack ?? c.Effects.EffectStack ?? Array.Empty<StackEffect>())
                .Any(e => e.Enabled && StackEffectRules.HasKeys(e)) &&
            (c.NestedSequence is null || InspectionTileSafe(c.NestedSequence)));

    public static async Task DecodeHighQualityStillAsync(
        RenderSequence sequence, double position, int width, int height,
        byte[] destination, CancellationToken token, BackgroundPreviewCache? cache = null)
    {
        if (width is <= FfmpegMediaService.PreviewWidth or
                > HighFidelityPreviewPolicy.MaximumWidth ||
            height is <= FfmpegMediaService.PreviewHeight or
                > HighFidelityPreviewPolicy.MaximumHeight ||
            width * 9 != height * 16)
            throw new ArgumentOutOfRangeException(nameof(width),
                "High-quality preview must be a supported 16:9 output size.");
        var length = checked(width * height * 4);
        if (destination.Length < length)
            throw new ArgumentException("Destination buffer is too small.",
                nameof(destination));

        // Reuse only an exact-resolution original-media manual tile.
        // A lower-resolution cache must never replace a full-quality still.
        if (cache is not null &&
            cache.TryGetInspection(sequence, position, width, out var tile, out var offset) &&
            tile is not null && tile.Width == width && tile.Height == height &&
            InspectionTileSafe(tile.Slice))
        {
            Process? cached = null;
            Task<string>? cachedErrors = null;
            try
            {
                cached = StartCachedProcess(tile, offset, 1, width, height);
                using var registration = token.Register(() => FfmpegMediaService.Kill(cached));
                cachedErrors = ReadLastErrorsAsync(cached.StandardError);
                await cached.StandardOutput.BaseStream.ReadExactlyAsync(
                    destination.AsMemory(0, length), token);
                await cached.WaitForExitAsync(token);
                if (cached.ExitCode == 0) return;
                cache.InvalidateFile(tile);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or
                System.ComponentModel.Win32Exception)
            {
                token.ThrowIfCancellationRequested();
                cache.InvalidateFile(tile);
            }
            finally
            {
                FfmpegMediaService.Kill(cached);
                if (cachedErrors is not null)
                {
                    try { await cachedErrors; }
                    catch (IOException) { }
                    catch (ObjectDisposedException) { }
                }
                cached?.Dispose();
            }
        }

        var slice = TimelinePreviewGraph.ForVideo(TimelinePreviewGraph.Slice(
            sequence, position, 1d / sequence.FramesPerSecond));
        Process? process = null;
        Task<string>? stderr = null;
        string? script = null;
        try
        {
            script = await WriteScriptAsync(TimelinePreviewGraph.VideoFilter(
                slice, renderWidth: width, renderHeight: height,
                outputWidth: width, outputHeight: height), token);
            process = StartProcess(slice, script, video: true,
                hardware: false, maxFrames: 1);
            using var cancellation = token.Register(
                () => FfmpegMediaService.Kill(process));
            stderr = ReadLastErrorsAsync(process.StandardError);
            try
            {
                await process.StandardOutput.BaseStream.ReadExactlyAsync(
                    destination.AsMemory(0, length), token);
            }
            catch (EndOfStreamException)
            {
                // FFmpeg stopped before writing a whole frame (bad filter,
                // missing codec or file). Report its own error, not EOF.
                await process.WaitForExitAsync(token);
                var detail = await stderr;
                throw new InvalidOperationException(
                    "Full-quality paused preview produced no frame: " +
                    (string.IsNullOrWhiteSpace(detail)
                        ? $"FFmpeg exited with code {process.ExitCode}." : detail));
            }
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0)
                throw new InvalidOperationException(
                    "Full-quality paused preview failed: " + await stderr);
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

    /// <summary>
    /// A single FFmpeg seek can decode several adjacent timeline frames.
    /// Emit each completed frame immediately so scrubbing remains responsive
    /// while later frames warm the cache. The caller owns cached buffers;
    /// unlike realtime pooled playback pixels they are not returned/reused.
    /// </summary>
    public static async Task DecodeStillBurstAsync(RenderSequence sequence,
        double position, int requestedFrames, PreviewDecodeMode mode,
        Func<int, byte[], Task> acceptFrame, CancellationToken token,
        BackgroundPreviewCache? cache = null,
        PreviewResolutionMode resolution = PreviewResolutionMode.Adaptive,
        Func<int, CancellationToken, Task<bool>>? beforeRead = null,
        Func<int, bool>? shouldRetain = null)
    {
        // Longer windows are reserved for demand-driven scrub sessions:
        // their backpressure ensures the entire window isn't eagerly
        // decoded or materialised as dozens of 2 MiB buffers.
        var cap = beforeRead is null ? 40 : ScrubDecoderSession.MaximumFrames;
        if (requestedFrames < 1 || requestedFrames > cap)
            throw new ArgumentOutOfRangeException(nameof(requestedFrames));

        var frameWindow = TimelinePreviewGraph.ForVideo(
            TimelinePreviewGraph.Slice(sequence, position,
                requestedFrames / (double)sequence.FramesPerSecond));
        var count = Math.Min(requestedFrames, SequenceTimecode.VideoFrameCount(frameWindow.DurationSeconds, frameWindow.FrameRate));

        // Serve ready lossless tiles even when this scrub window crosses
        // a 180-frame FFV1 segment boundary. Every chunk is indexed against
        // the ORIGINAL timeline range; a missing/corrupt tile composes only
        // its uncached suffix, preserving all already-delivered frames.
        var cachedPrefix = 0;
        if (cache is not null && beforeRead is not null)
        {
            var firstFrame = SequenceTimecode.FrameAt(position, sequence.FrameRate);
            while (cachedPrefix < count)
            {
                token.ThrowIfCancellationRequested();
                var at = SequenceTimecode.SecondsAt(firstFrame + cachedPrefix,
                    sequence.FrameRate);
                if (!cache.TryGet(sequence, at, out var tile, out var offset) ||
                    tile is null || tile.FrameCount <= offset)
                    break;

                var thisPrefix = cachedPrefix;
                var framesInTile = Math.Min(count - thisPrefix,
                    tile.FrameCount - offset);
                var decoded = await DecodeCachedScrubStreamAsync(cache, tile,
                    offset, framesInTile,
                    (index, pixels) => acceptFrame(thisPrefix + index, pixels),
                    (index, cancel) => beforeRead(thisPrefix + index, cancel),
                    shouldRetain is null ? null :
                        index => shouldRetain(thisPrefix + index), token);
                if (decoded == -2) return; // Session expired, no fallback.
                if (decoded < 0) break; // Recompose from this tile onwards.
                cachedPrefix += decoded;
            }
            if (cachedPrefix == count) return;
        }
        else if (cache is not null && cache.TryGet(sequence, position,
                out var segment, out var offset) &&
            segment is not null && segment.FrameCount - offset >= count &&
            await DecodeCachedStillBurstAsync(cache, segment, offset,
                count, acceptFrame, token))
            return;

        if (cachedPrefix > 0)
        {
            // The compositor's local callback indices are now shifted.
            // Convert from integer frames to preserve 30000/1001 alignment
            // across FFV1 tile and FFmpeg-composition boundaries.
            var remainingFrame = SequenceTimecode.FrameAt(position,
                sequence.FrameRate) + cachedPrefix;
            var remainingTime = SequenceTimecode.SecondsAt(remainingFrame,
                sequence.FrameRate);
            var remainingCount = count - cachedPrefix;
            frameWindow = TimelinePreviewGraph.ForVideo(
                TimelinePreviewGraph.Slice(sequence, remainingTime,
                    remainingCount / (double)sequence.FramesPerSecond));
            count = Math.Min(remainingCount, SequenceTimecode.VideoFrameCount(frameWindow.DurationSeconds, frameWindow.FrameRate));
        }

        // Suppress stale cache/UI frames across both render paths with the
        // same global 0-based index; partial cached prefixes never shift
        // the meaning of an already active scrub session.
        var resumeAt = cachedPrefix;
        var acceptComposite = resumeAt == 0 ? acceptFrame :
            (Func<int, byte[], Task>)((index, pixels) =>
                acceptFrame(resumeAt + index, pixels));
        Func<int, CancellationToken, Task<bool>>? readComposite =
            beforeRead is null ? null : (index, cancel) =>
                beforeRead(resumeAt + index, cancel);
        Func<int, bool>? retainComposite =
            shouldRetain is null ? null : index =>
                shouldRetain(resumeAt + index);

        await using var reverse=await OpticalReversePreparation.PrepareAsync(frameWindow,token,preview:true);
        frameWindow=reverse.Sequence;
        var cuda = !reverse.Changed && mode == PreviewDecodeMode.Auto &&
            GpuCompositingSupport.CanTry(frameWindow);
        var hardware = !reverse.Changed && mode == PreviewDecodeMode.Auto &&
            OperatingSystem.IsWindows() &&
            !frameWindow.Clips.Any(c => c.NestedSequence is not null) &&
            !frameWindow.Clips.Any(c => !c.IsAudio &&
                (c.PreviewVideoPath is not null || c.IsStillImage)) &&
            frameWindow.Clips.Any(c => !c.IsAudio) &&
            frameWindow.Clips.Where(c => !c.IsAudio)
                .All(c => FfmpegMediaService.CanUseD3D11(c.SourcePath));

        var backends = new List<VideoDecodeBackend>();
        if (cuda) backends.Add(VideoDecodeBackend.CudaCompositing);
        if (hardware) backends.Add(VideoDecodeBackend.Direct3D11);
        backends.Add(VideoDecodeBackend.Software);
        foreach (var backend in backends)
        {
            var useCuda = backend == VideoDecodeBackend.CudaCompositing;
            var useD3D11 = backend == VideoDecodeBackend.Direct3D11;
            Process? process = null;
            Task<string>? stderr = null;
            string? script = null;
            try
            {
                script = await WriteScriptAsync(
                    TimelinePreviewGraph.VideoFilter(frameWindow, useD3D11, useCuda,
                        AdaptivePreviewPolicy.Resolution(frameWindow, resolution, 0).Width,
                        AdaptivePreviewPolicy.Resolution(frameWindow, resolution, 0).Height), token);
                process = StartProcess(frameWindow, script,
                    video: true, hardware: useD3D11, maxFrames: count,
                    cudaCompositing: useCuda);
                using var registration = token.Register(
                    () => FfmpegMediaService.Kill(process));
                stderr = ReadLastErrorsAsync(process.StandardError);
                var received = 0;
                var pausedEarly = false;
                for (var index = 0; index < count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    if (readComposite is not null &&
                        !await readComposite(index, token))
                    {
                        pausedEarly = true;
                        break;
                    }
                    // For a fast leap forward, the decoded source frame
                    // still has to be consumed in order, but obsolete
                    // pixels must not allocate retained cache buffers.
                    var interested = retainComposite is null || retainComposite(index);
                    var pixels = interested ? new byte[FrameBytes] :
                        System.Buffers.ArrayPool<byte>.Shared.Rent(FrameBytes);
                    try
                    {
                        try
                        {
                            await ScrubProcessWatchdog.ReadFrameAsync(
                                process, pixels.AsMemory(0, FrameBytes), token);
                        }
                        catch (EndOfStreamException) { break; }

                        if (retainComposite is null || retainComposite(index))
                        {
                            if (!interested)
                            {
                                var copy = new byte[FrameBytes];
                                Buffer.BlockCopy(pixels, 0, copy, 0, FrameBytes);
                                await acceptComposite(index, copy);
                            }
                            else await acceptComposite(index, pixels);
                        }
                        received++;
                    }
                    finally
                    {
                        if (!interested)
                            System.Buffers.ArrayPool<byte>.Shared.Return(pixels);
                    }
                }
                if (pausedEarly)
                {
                    // The callback deliberately stops an idle session.
                    // The process will be terminated by finally; don't
                    // wait for all scheduled frames or mark GPU failure.
                    return;
                }
                await ScrubProcessWatchdog.WaitForExitAsync(process, token);
                if (process.ExitCode != 0 || received == 0)
                    throw new InvalidOperationException(
                        "FFmpeg composite still decoder failed: " +
                        (stderr is null ? "" : await stderr));
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) when (backend != VideoDecodeBackend.Software &&
                                     !token.IsCancellationRequested)
            {
                if (useCuda) GpuCompositingSupport.MarkUnavailable();
                else foreach (var clip in frameWindow.Clips.Where(c => !c.IsAudio))
                    FfmpegMediaService.RememberGpuFailure(clip.SourcePath);
                // Retain any frames already delivered; the next backend
                // overwrites those frame keys without changing sequence time.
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
