using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Threading;
using CrypticVideo.Services;
using CrypticVideo.Models;

namespace CrypticVideo;

public partial class MainWindow
{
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
        void Submitted(double time, int layers, long frames, bool current)
        {
            if (current) nativeFrame = SequenceTimecode.FrameAt(time, project.SequenceSettings.FrameRate);
        }
        if (surface is not null) surface.FrameSubmitted += Submitted;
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
                    _viewerDisplayedFrameValid = false;
                    nativeFrame = -1;
                    var stamp = Stopwatch.GetTimestamp();
                    project.PlayheadSeconds = time;
                    OnTimelineSeek();
                    Timeline.ShowPlayhead();
                    while (Stopwatch.GetElapsedTime(stamp).TotalSeconds < 3)
                    {
                        Check();
                        if ((_viewerDisplayedFrameValid && _viewerDisplayedFrame == frame) || nativeFrame == frame)
                            break;
                        await Task.Delay(5, token);
                    }
                    var native = nativeFrame == frame;
                    var ok = native || (_viewerDisplayedFrameValid && _viewerDisplayedFrame == frame);
                    if (ok) completed++;
                    seeks.Add(new { Pass = pass, Frame = frame, Completed = ok,
                        Backend = native ? "Native texture submission" : ok ? "Software submission" : "Timeout",
                        ObservedMs = Stopwatch.GetElapsedTime(stamp).TotalMilliseconds });
                }
                EndTimelineScrub();
            }
            var profiler = RendererProfiler.Capture();
            var laneSamples = profiler.Stages.FirstOrDefault(stage =>
                stage.Stage == "Timeline lane render recording ms")?.TotalSamples ?? 0;
            // A report with no lane recordings or missing preview submissions
            // cannot be mistaken for a successful UI acceptance run.
            return JsonSerializer.Serialize(new
            {
                ClipCount = project.Clips.Count, CompletedSeeks = completed, RequestedSeeks = seeks.Count,
                LaneRecordingSamples = laneSamples,
                ValidRun = laneSamples > 0 && completed == seeks.Count,
                ScrollDispatcherMs = scroll, Seeks = seeks, Profiler = profiler,
                Scope = "Actual UI recording and submission; polling adds latency, not monitor scanout FPS. Run separately with GPU FX enabled/disabled."
            }, new JsonSerializerOptions { WriteIndented = true });
        }
        finally
        {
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
