using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Threading;
using CrypticVideo.Services;
using CrypticVideo.Models;

namespace CrypticVideo;

public partial class MainWindow
{
    private Action<long, string, bool>? _timelineAcceptanceSubmission;

    // Opt-in, current-project acceptance. Exercise the actual Avalonia lane
    // controls and current preview backend, not a simulated renderer.
    private async Task<string> RunTimelineUiAcceptanceAsync(CancellationToken token)
    {
        if (_closing || _playingRequested || _reverseActive || _gpuCompositeChanging ||
            _voiceoverRecorder is not null || _voiceoverCounting || _pendingEdit is not null)
            throw new InvalidOperationException("Stop transport, recording and editing before running.");
        var project = _project;
        var revision = _revision;
        var sequence = project.ActiveSequenceId;
        var saved = project.PlayheadSeconds;
        var offset = TimelineScroll.Offset;
        var end = TimelineClipIndex.For(project).EndTime();
        var savedBackend = _gpuCompositeSurface;
        if (end < 1 || project.Clips.Count == 0)
            throw new InvalidOperationException("Open a populated disposable timeline first.");
        var surface = _gpuCompositeSurface;
        var nativeFrame = -1L;
        var softwareFrame = -1L;
        string? softwareBackend = null;
        ScrubAcceptanceTrace? activeTrace = null;
        void Submitted(double time, int layers, long frames, bool current)
        {
            var frame = SequenceTimecode.FrameAt(time, project.SequenceSettings.FrameRate);
            if (current) nativeFrame = frame;
            activeTrace?.Submitted(frame, "Native texture submission", current);
        }
        if (surface is not null) surface.FrameSubmitted += Submitted;
        _timelineAcceptanceSubmission = (frame, backend, current) =>
        {
            if (current) { softwareFrame = frame; softwareBackend = backend; }
            activeTrace?.Submitted(frame, backend, current);
        };
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (_closing || !ReferenceEquals(project, _project) || revision != _revision ||
                sequence != project.ActiveSequenceId || _playingRequested || _reverseActive ||
                !ReferenceEquals(savedBackend, _gpuCompositeSurface))
                throw new OperationCanceledException("Project or transport changed during acceptance.");
        }
        var scroll = new List<double>();
        var seeks = new List<object>();
        var completed = 0;
        var bursts = new List<ScrubAcceptanceTrace.Report>();
        try
        {
            RendererProfiler.Clear();
            for (var i = 0; i < 48; i++)
            {
                Check();
                var stamp = Stopwatch.GetTimestamp();
                var max = Math.Max(0, TimelineScroll.Extent.Width - TimelineScroll.Viewport.Width);
                TimelineScroll.Offset = new Vector(max * (i % 24) / 23d, offset.Y);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                scroll.Add(Stopwatch.GetElapsedTime(stamp).TotalMilliseconds);
                await Task.Delay(16, token);
            }
            // Repeat exactly the same targets for a warm pass. The reported
            // profiler stages identify actual software cache hits, not guesses.
            for (var pass = 0; pass < 2; pass++)
            {
                BeginTimelineScrub();
                for (var i = 0; i < 16; i++)
                {
                    Check();
                    var time = PreviewFrameConsistency.Snap(end * (.05 + .8 * i / 16d),
                        end, project.SequenceSettings.FrameRate);
                    var frame = SequenceTimecode.FrameAt(time, project.SequenceSettings.FrameRate);
                    softwareFrame = nativeFrame = -1;
                    softwareBackend = null;
                    var stamp = Stopwatch.GetTimestamp();
                    project.PlayheadSeconds = time;
                    OnTimelineSeek();
                    Timeline.ShowPlayhead();
                    while (Stopwatch.GetElapsedTime(stamp).TotalSeconds < 3)
                    {
                        Check();
                        if (softwareFrame == frame || nativeFrame == frame)
                            break;
                        await Task.Delay(5, token);
                    }
                    var native = nativeFrame == frame;
                    var ok = native || softwareFrame == frame;
                    if (ok) completed++;
                    seeks.Add(new { Pass = pass, Frame = frame, Completed = ok,
                        Backend = native ? "Native texture submission" : ok ? softwareBackend : "Timeout",
                        ObservedMs = Stopwatch.GetElapsedTime(stamp).TotalMilliseconds });
                }
                EndTimelineScrub();
            }
            // Exercise latest-target semantics without waiting for each
            // request to settle. Use real UI cadence and actual decoder
            // contention; do not manufacture a GPU-pressure flag.
            var maxFrame = SequenceTimecode.LastExclusive(end, project.SequenceSettings.FrameRate) - 1;
            if (maxFrame < 3) throw new InvalidOperationException("Need at least four sequence frames for burst tests.");
            long Clamp(long frame) => Math.Clamp(frame, 0L, maxFrame);
            var middle = maxFrame / 2;
            var span = Math.Max(1L, Math.Min(48L, maxFrame / 2));
            async Task Burst(string name, int count, int cadenceMs, Func<int, long> frameAt, bool scrollDuring)
            {
                Check();
                BeginTimelineScrub();
                var trace = new ScrubAcceptanceTrace(name, cadenceMs);
                activeTrace = trace;
                var started = Stopwatch.GetTimestamp();
                long? last = null;
                for (var i = 0; i < count; i++)
                {
                    Check();
                    var frame = Clamp(frameAt(i));
                    if (frame == last) continue;
                    last = frame;
                    if (scrollDuring && i % 4 == 0)
                    {
                        var max = Math.Max(0, TimelineScroll.Extent.Width - TimelineScroll.Viewport.Width);
                        TimelineScroll.Offset = new Vector(max * ((i / 4) % 12) / 11d, offset.Y);
                    }
                    trace.Request(frame, _stillDecodeGate.CurrentCount == 0,
                        _timelineMediaCache.ActiveJobs, AdaptivePreviewPolicy.HighMemoryPressure(),
                        _gpuCompositeSurface?.GpuMemoryPressured == true);
                    project.PlayheadSeconds = SequenceTimecode.SecondsAt(frame, project.SequenceSettings.FrameRate);
                    OnTimelineSeek();
                    Timeline.ShowPlayhead();
                    var delay = (i + 1) * cadenceMs - Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    if (delay > 0) await Task.Delay(TimeSpan.FromMilliseconds(delay), token);
                    else await Task.Delay(1, token); // Never collapse a missed cadence into a synchronous input storm.
                }
                EndTimelineScrub();
                var settle = Stopwatch.GetTimestamp();
                while (!trace.LatestCompleted && Stopwatch.GetElapsedTime(settle).TotalSeconds < 3)
                {
                    Check();
                    await Task.Delay(5, token);
                }
                // Observe late output after settling, so a stale submitted
                // texture cannot be hidden by a momentary correct result.
                await Task.Delay(200, token);
                Check();
                bursts.Add(trace.Snapshot());
                activeTrace = null;
            }
            await Burst("Forward 60 Hz", 48, 16, i => middle - span + i * span / 47, false);
            await Burst("Reverse 120 Hz", 48, 8, i => middle + span - i * span / 47, false);
            await Burst("Alternating distant jumps", 64, 12,
                i => i % 2 == 0 ? maxFrame / 8 + i / 2 : maxFrame * 7 / 8 - i / 2, false);
            await Burst("Sustained scrub with viewport/media contention", 240, 16,
                i => (i / 30) % 2 == 0
                    ? maxFrame / 4 + (i % 30) * (maxFrame / 2) / 29
                    : maxFrame * 3 / 4 - (i % 30) * (maxFrame / 2) / 29, true);
            var profiler = RendererProfiler.Capture();
            var laneSamples = profiler.Stages.FirstOrDefault(stage =>
                stage.Stage == "Timeline lane render recording ms")?.TotalSamples ?? 0;
            double? P95(string stageName) => profiler.Stages.FirstOrDefault(stage =>
                stage.Stage == stageName && stage.TotalSamples > 0)?.P95Ms;
            bool? Meets(double? observed, double target) => observed.HasValue ? observed.Value <= target : null;
            var cachedP95 = P95("Timeline scrub cached software submission ms");
            var uncachedP95 = P95("Timeline scrub uncached software submission ms");
            // A report with no lane recordings or missing preview submissions
            // cannot be mistaken for a successful UI acceptance run.
            return JsonSerializer.Serialize(new
            {
                ClipCount = project.Clips.Count, CompletedSeeks = completed, RequestedSeeks = seeks.Count,
                LaneRecordingSamples = laneSamples,
                ValidRun = laneSamples > 0 && completed == seeks.Count && bursts.All(b => b.Passed),
                GpuMemoryPressureObserved = bursts.Any(b => b.GpuPressureRequests > 0),
                SoftwareCachedP95Ms = cachedP95, SoftwareCachedP95Meets33Ms = Meets(cachedP95, 33),
                SoftwareUncachedP95Ms = uncachedP95, SoftwareUncachedP95Meets100Ms = Meets(uncachedP95, 100),
                NativeSubmissionP95Ms = P95("Timeline scrub native texture submission ms"),
                AcceptanceScope = "ValidRun checks observed submission correctness, not all hardware or FPS thresholds.",
                ScrollDispatcherMs = scroll, Seeks = seeks, Bursts = bursts, Profiler = profiler,
                Scope = "Actual UI recording and submission; polling adds latency, not monitor scanout FPS. Run separately with GPU FX enabled/disabled."
            }, new JsonSerializerOptions { WriteIndented = true });
        }
        finally
        {
            _timelineAcceptanceSubmission = null;
            if (surface is not null) surface.FrameSubmitted -= Submitted;
            if (!_closing && ReferenceEquals(project, _project) && sequence == project.ActiveSequenceId &&
                revision == _revision && !_playingRequested && !_reverseActive)
            {
                EndTimelineScrub();
                TimelineScroll.Offset = offset;
                SeekTo(saved);
            }
            else _timelineScrubbing = false;
        }
    }
}
