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
        bool HighMemoryPressure = false);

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
        for (var step = 1; step <= Math.Max(ahead, behind); step++)
        {
            var primary = center + (forward ? step : -step);
            var secondary = center - (forward ? step : -step);
            var mainBudget = ahead;
            var otherBudget = behind;
            if (step <= mainBudget && primary >= 0 && primary < segmentCount)
                result.Add(primary);
            if (step <= otherBudget && secondary >= 0 && secondary < segmentCount)
                result.Add(secondary);
        }
        return result;
    }

    /// <summary>Don't throw away costly FFV1 jobs for a one-tile playhead
    /// movement. Large jumps preempt immediately, whether the old render
    /// is CPU- or hardware-assisted.</summary>
    internal static bool PreemptCacheTile(int activeTile, int newCenter) =>
        activeTile >= 0 && Math.Abs((long)activeTile - newCenter) > 2;

    /// <summary>A native GPU image is too old to present when the audio
    /// clock has already requested more than two subsequent frames.
    /// Keep the source's exact rational frame rate, not rounded 30 FPS.</summary>
    internal static bool ObsoleteGpuDeadline(int renderedFrame,
        int latestAudioFrame, int permittedLag = 2) =>
        renderedFrame >= 0 && latestAudioFrame >= 0 &&
        (long)latestAudioFrame - renderedFrame > permittedLag;

    /// <summary>Never starve GPU presentation under sustained overload.
    /// An obsolete GPU image can be safely dropped if another frame
    /// was displayed recently. After a long gap, displaying an older
    /// image is preferable to indefinitely showing a black/stale screen;
    /// the audio clock still owns the next requested timestamp.</summary>
    internal static bool DiscardLateGpuFrame(int renderedFrame,
        int latestAudioFrame, bool recentlyPresented) =>
        recentlyPresented &&
        ObsoleteGpuDeadline(renderedFrame, latestAudioFrame);

    /// <summary>Repeated audio-clock callbacks for the exact same
    /// rational frame are coalesced; a plan swap or surface reinitialization
    /// resets the accepted frame and allows a fresh render.</summary>
    internal static bool DuplicateGpuDeadline(int frame,
        int lastSubmittedFrame, bool samePlan) =>
        samePlan && frame >= 0 && frame == lastSubmittedFrame;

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
