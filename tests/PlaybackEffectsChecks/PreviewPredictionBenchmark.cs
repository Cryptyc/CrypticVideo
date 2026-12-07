using System.Diagnostics;
using CrypticVideo.Services;

namespace CrypticVideo.Tests;

/// <summary>
/// Deterministic paired *scheduler model*, not an FFmpeg or D3D11 hardware
/// benchmark. Replays the SAME timestamped seek trace through PR116's
/// directional policy and the PR117 predictor, with a single simulated
/// cache worker and equal tile costs. Output numbers are simulated, not
/// claimed measured render throughput; use the separate real-FFmpeg smoke
/// and Windows GPU benchmarks to establish hardware results.
/// </summary>
internal static class PreviewPredictionBenchmark
{
    internal sealed record TraceEvent(double AtSeconds, int Frame,
        bool Playing = false);
    internal sealed record Result(string Scenario, string Scheduler,
        int Requests, int CacheHits, int CacheMisses, int RenderCancels,
        int CompletedTiles, double EstimatedColdWaitSeconds,
        int MaximumPlannedJobs);
    internal sealed record GpuScenario(double SimulatedRenderMs,
        int AudioDeadlineRequests, int ModeledPresentedFrames,
        int ModeledDroppedDeadlines, int EstimatedWorkloadPressure);
    internal sealed record Report(string Type,
        string TimingSource, DateTimeOffset GeneratedUtc,
        IReadOnlyList<Result> CacheComparisons,
        IReadOnlyList<GpuScenario> GpuWorkloadCases);

    internal static Report Run()
    {
        const int fps = 30;
        TraceEvent[] Jumps() =>
        [
            // Establish a repeated direction within the predictor's
            // short-gesture window, then give a real cache worker time
            // to finish one prioritized lookahead tile before return.
            new(0, 0), new(1, 3 * 180), new(2, 6 * 180),
            new(8, 9 * 180), new(9, 12 * 180),
            new(15, 15 * 180)
        ];
        TraceEvent[] AB() =>
        [
            // A -> B -> A confirms the return target by t=2s.
            // The next seek is late enough for one 2.5s tile render
            // but not long enough to finish all ordinary nearby tiles.
            new(0, 0), new(1, 3 * 180), new(2, 0),
            new(8, 3 * 180), new(9, 0), new(15, 3 * 180)
        ];
        TraceEvent[] Playback() =>
        [
            new(0, 0, true), new(1, 30, true),
            new(2, 60, true), new(3, 90, true),
            new(4, 120, true), new(5, 150, true),
            new(6, 180, true), new(7, 210, true),
            new(8, 240, true), new(9, 270, true),
            new(10, 300, true), new(12, 360, true)
        ];
        var cases = new (string Name, TraceEvent[] Events, double TileSeconds)[]
        {
            ("repeated 3-tile jumps", Jumps(), 2.5),
            ("A-B-A revisits", AB(), 2.5),
            ("continuous 30fps playback", Playback(), 8.0),
        };
        var cache = new List<Result>();
        foreach (var (name, events, tileSeconds) in cases)
        {
            cache.Add(Replay(name, events, tileSeconds, predictive: false, fps));
            cache.Add(Replay(name, events, tileSeconds, predictive: true, fps));
        }

        // In the current single-flight native renderer, predictive cache
        // changes must never create extra GPU frames. Render-cost cases
        // illustrate budget pressure and maximum achievable frame delivery
        // under a fixed 2s audio-clock deadline trace, not GPU measurements.
        var gpu = new List<GpuScenario>();
        foreach (var duration in new[] { 8d, 25d, 45d, 90d })
        {
            var budget = new GpuPreviewWorkloadBudget();
            for (var i = 0; i < 20; i++)
                budget.ObserveRender(duration, fps);
            var requests = fps * 2;
            var served = Math.Min(requests,
                (int)Math.Floor(2000d / duration));
            gpu.Add(new GpuScenario(duration, requests,
                served, requests - served, budget.SlowWindows));
        }
        return new Report("deterministic scheduler trace model",
            "virtual one-worker FFV1 tile duration and modeled native frame cost; NOT hardware throughput",
            DateTimeOffset.UtcNow, cache, gpu);
    }

    private static Result Replay(string scenario, TraceEvent[] trace,
        double tileRenderSeconds, bool predictive, int fps)
    {
        const int tileFrames = BackgroundPreviewCache.SegmentFrames;
        const int tileCount = 40;
        var predictor = new PreviewNavigationPredictor();
        var ready = new HashSet<int>();
        var pending = new List<int>();
        var active = -1;
        var finishing = double.PositiveInfinity;
        var hits = 0;
        var misses = 0;
        var cancels = 0;
        var completed = 0;
        var maxPlanned = 0;
        var coldWait = 0d;
        var previousFrame = -1;
        var direction = 1;
        const long baseTicks = 10_000_000_000L;

        void StartNext(double time)
        {
            while (pending.Count > 0)
            {
                var next = pending[0];
                pending.RemoveAt(0);
                if (ready.Contains(next) || next == active) continue;
                active = next;
                finishing = time + tileRenderSeconds;
                return;
            }
            active = -1;
            finishing = double.PositiveInfinity;
        }
        void Advance(double time)
        {
            while (active >= 0 && finishing <= time)
            {
                var endedAt = finishing;
                ready.Add(active);
                completed++;
                StartNext(endedAt);
            }
        }

        foreach (var evt in trace)
        {
            Advance(evt.AtSeconds);
            var center = Math.Clamp(evt.Frame / tileFrames, 0, tileCount - 1);
            if (ready.Contains(center)) hits++;
            else misses++;
            if (previousFrame >= 0 && evt.Frame != previousFrame)
                direction = evt.Frame > previousFrame ? 1 : -1;
            var now = baseTicks + (long)(evt.AtSeconds * Stopwatch.Frequency);
            predictor.ObserveFrame(evt.Frame, now, playback: evt.Playing);
            var hints = predictive
                ? predictor.Hints(evt.Playing, false, tileCount,
                    fps, tileRenderSeconds, now)
                : new PreviewSchedulingPolicy.CacheHints(
                    Direction: direction, Playing: evt.Playing);
            var wanted = PreviewSchedulingPolicy.CachePriority(center,
                tileCount, hints);
            maxPlanned = Math.Max(maxPlanned, wanted.Count);
            // Preserve any nearby active tile if still relevant, but drop
            // work more than two tiles away, as the production worker does.
            if (active >= 0 && Math.Abs(active - center) > 2)
            {
                cancels++;
                active = -1;
                finishing = double.PositiveInfinity;
            }
            pending = wanted.Where(tile => !ready.Contains(tile) &&
                tile != active).ToList();
            if (active < 0) StartNext(evt.AtSeconds);
            // Time until this requested tile could complete if the user
            // held position. This is modeled worker latency, not UI time.
            if (!ready.Contains(center))
            {
                if (active == center)
                    coldWait += Math.Max(0, finishing - evt.AtSeconds);
                else
                {
                    var ahead = pending.IndexOf(center);
                    if (ahead >= 0)
                        coldWait += (active >= 0
                            ? Math.Max(0, finishing - evt.AtSeconds) : 0)
                            + (ahead + 1) * tileRenderSeconds;
                }
            }
            previousFrame = evt.Frame;
        }
        return new Result(scenario, predictive ? "PR117 predictive" :
            "PR116 directional", trace.Length, hits, misses, cancels,
            completed, Math.Round(coldWait, 3), maxPlanned);
    }
}
