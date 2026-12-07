using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// One deterministic policy shared by cache planning and native GPU
/// presentation. Decisions depend on frame/tile positions, never wall clock
/// time or mutable editor objects, so they can be regression-tested without
/// Windows, FFmpeg or GPU hardware.
/// </summary>
internal static class PreviewSchedulingPolicy
{
    internal readonly record struct CacheHints(
        int Direction = 1, bool Playing = false,
        bool HighMemoryPressure = false,
        int PredictedTile = -1, double PredictionConfidence = 0,
        int RevisitTile = -1);

    /// <summary>Priority-ordered lossless FFV1 segments. Playing prefers
    /// future tiles, stationary editing keeps both neighbours, reverse
    /// shuttle favors backwards. No work beyond the bounded frame range.</summary>
    internal static IReadOnlyList<int> CachePriority(
        int center, int segmentCount, CacheHints hints)
    {
        if (segmentCount < 1) return Array.Empty<int>();
        center = Math.Clamp(center, 0, segmentCount - 1);
        var forward = hints.Direction >= 0;
        var ahead = hints.HighMemoryPressure ? 1 :
            hints.Playing ? 5 : 3;
        var behind = hints.HighMemoryPressure ? 1 :
            hints.Playing ? 1 : 3;
        var result = new List<int> { center };
        // Prediction only REORDERS the existing budget: current always
        // wins, low-confidence guesses never create extra FFmpeg jobs,
        // and memory pressure disables speculative long-distance hints.
        var budget = 1 + ahead + behind;
        void TryAdd(int index)
        {
            if (index >= 0 && index < segmentCount &&
                !result.Contains(index) && result.Count < budget)
                result.Add(index);
        }

        if (!hints.HighMemoryPressure &&
            hints.PredictionConfidence >= .65 &&
            hints.PredictedTile >= 0 &&
            Math.Abs((long)hints.PredictedTile - center) <= 6)
            TryAdd(hints.PredictedTile);
        // CacheHints is a record struct. Callers using default(CacheHints)
        // have RevisitTile == 0 even though the constructor default is -1.
        // Require observed navigation confidence before promoting a revisit.
        if (!hints.Playing && !hints.HighMemoryPressure &&
            hints.PredictionConfidence > 0 &&
            hints.RevisitTile >= 0 &&
            Math.Abs((long)hints.RevisitTile - center) <= 3)
            TryAdd(hints.RevisitTile);

        for (var step = 1; step <= Math.Max(ahead, behind); step++)
        {
            var primary = center + (forward ? step : -step);
            var secondary = center - (forward ? step : -step);
            var mainBudget = ahead;
            var otherBudget = behind;
            if (step <= mainBudget) TryAdd(primary);
            if (step <= otherBudget) TryAdd(secondary);
        }
        return result;
    }

    /// <summary>Don't throw away costly FFV1 jobs for a one-tile playhead
    /// movement. Large jumps preempt immediately, whether the old render
    /// is CPU- or hardware-assisted.</summary>
    internal static bool PreemptCacheTile(int activeTile, int newCenter) =>
        activeTile >= 0 && Math.Abs((long)activeTile - newCenter) > 2;

    /// <summary>Keeping a nearby FFV1 job is safe only while it still
    /// represents the current tile's filter graph and inputs. Effect,
    /// proxy and source changes can invalidate a tile without moving
    /// the playhead even one frame.</summary>
    internal static bool PreemptChangedCacheJob(int activeTile, int newCenter,
        string activeKey, string? expectedKey) =>
        PreemptCacheTile(activeTile, newCenter) ||
        expectedKey is null ||
        !StringComparer.Ordinal.Equals(activeKey, expectedKey);

    /// <summary>Frame stepping should not throw away seconds of useful
    /// nearby FFV1 work. A sustained drag, a large seek, or GPU-first
    /// presentation can still preempt it immediately. Content changes
    /// are handled separately at planning time by key comparison.</summary>
    internal static bool PreemptForForeground(int activeTile, int? targetTile,
        bool sustainedScrub) =>
        sustainedScrub || targetTile is null || activeTile < 0 ||
        Math.Abs((long)activeTile - targetTile.Value) > 1;

    /// <summary>A native GPU image is too old to present when the audio
    /// clock has already requested more than two subsequent frames.
    /// Keep the source's exact rational frame rate, not rounded 30 FPS.</summary>
    internal static bool ObsoleteGpuDeadline(int renderedFrame,
        int latestAudioFrame, int permittedLag = 2) =>
        renderedFrame >= 0 && latestAudioFrame >= 0 &&
        (long)latestAudioFrame - renderedFrame > permittedLag;

    /// <summary>With only one native render in flight there is no newer
    /// completed image to substitute for a late one. Dropping by elapsed
    /// audio deadlines alone would turn a 10 fps GPU into a 3 fps viewer.
    /// Discard only if the viewer has already received a *newer* frame.
    /// The transport/seek epoch is checked independently by the surface.</summary>
    internal static bool DiscardLateGpuFrame(int renderedFrame,
        int latestAudioFrame, int latestSubmittedFrame) =>
        ObsoleteGpuDeadline(renderedFrame, latestAudioFrame) &&
        latestSubmittedFrame > renderedFrame;

    /// <summary>Repeated audio-clock callbacks for the exact same
    /// rational frame are coalesced; a plan swap or surface reinitialization
    /// resets the accepted frame and allows a fresh render.</summary>
    internal static bool DuplicateGpuDeadline(int frame,
        int lastSubmittedFrame, bool samePlan) =>
        samePlan && frame >= 0 && frame == lastSubmittedFrame;

    /// <summary>A timer belongs to the latest immutable cache snapshot
    /// only while its generation is unchanged and it is not cancelled.</summary>
    internal static bool CurrentCachePlan(long planned, long latest,
        bool cancelled) =>
        !cancelled && planned == latest;

    /// <summary>Never hide the five-second native render watchdog behind
    /// duplicate deadline coalescing. Only an in-flight operation can hang.</summary>
    internal static bool StalledGpuRender(bool rendering, TimeSpan elapsed) =>
        rendering && elapsed > TimeSpan.FromSeconds(5);

    internal static bool StalledGpuImport(bool importPending,
        TimeSpan elapsedSinceSubmission) =>
        importPending && elapsedSinceSubmission > TimeSpan.FromSeconds(3);

    internal static int GpuFrame(double seconds, SequenceFrameRate rate) =>
        GpuFirstFrameSchedule.FrameAt(seconds, rate);
}

/// <summary>
/// Hysteretic playback-pressure regulator. Pauses background FFV1
/// composition only after sustained bad preview intervals, recovers after
/// sustained healthy intervals. This avoids flapping on one irregular
/// telemetry sample or when a frame skips a presentation deadline.
/// </summary>
internal sealed class PreviewRenderPressure
{
    private int _slowStreak;
    private int _healthyStreak;
    internal bool ThrottleCache { get; private set; }
    internal int SlowWindows { get; private set; }

    internal bool Observe(int presented, int dropped, double maxLateMs)
    {
        var total = Math.Max(0, presented) + Math.Max(0, dropped);
        if (total == 0) return ThrottleCache;
        var poor = dropped > 0 && dropped / (double)total >= .12 ||
            maxLateMs >= 90;
        if (poor)
        {
            _healthyStreak = 0;
            _slowStreak = Math.Min(4, _slowStreak + 1);
            if (_slowStreak >= 2) ThrottleCache = true;
        }
        else
        {
            _slowStreak = 0;
            _healthyStreak = Math.Min(4, _healthyStreak + 1);
            if (_healthyStreak >= 3) ThrottleCache = false;
        }
        SlowWindows = ThrottleCache ? 2 : _slowStreak > 0 ? 1 : 0;
        return ThrottleCache;
    }

    internal void Reset()
    {
        _slowStreak = 0;
        _healthyStreak = 0;
        ThrottleCache = false;
        SlowWindows = 0;
    }
}
