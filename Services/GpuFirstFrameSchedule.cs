using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Lightweight rational-timebase planner for Phase 6 GPU-first playback.
/// Each deadline is a timestamp only: no CPU decoded BGRA frame is created.
/// </summary>
internal static class GpuFirstFrameSchedule
{
    internal static int FrameAt(double seconds, SequenceFrameRate rate) =>
        (int)Math.Min(int.MaxValue, SequenceTimecode.FrameAt(seconds, rate));

    /// <summary>Exclusive frame bound, including a partial final frame.</summary>
    internal static long LastExclusive(double duration, SequenceFrameRate rate) =>
        double.IsFinite(duration) && duration > 0
            ? (long)Math.Ceiling(duration * rate.Value - 1e-8)
            : 0;

    /// <summary>The native compositor can be audio-clock driven only while
    /// its immutable graph is still current. Never silently render stale
    /// layers or use this mode for an unsupported GPU plan.</summary>
    internal static bool IsEligible(bool nativeReady, bool planPresent,
        bool sameProject, bool sameSequence, long plannedRevision,
        long currentRevision, int plannedProxyRevision, int currentProxyRevision) =>
        nativeReady && planPresent && sameProject && sameSequence &&
        plannedRevision == currentRevision &&
        plannedProxyRevision == currentProxyRevision;
}
