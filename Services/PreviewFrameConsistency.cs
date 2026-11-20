using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Common frame-time and preview-generation checks. The UI, decoder and
/// asynchronous still callbacks must agree on which pixels belong to the
/// current project, proxy set and playback generation.
/// </summary>
internal static class PreviewFrameConsistency
{
    internal static bool AcceptPlayback(int generation, bool playing,
        int activeGeneration, long capturedRevision, long projectRevision) =>
        playing && generation >= 0 && generation == activeGeneration &&
        capturedRevision == projectRevision;

    /// <summary>As above, and the frame must come from the generation's
    /// current video compositor. A video-only edit replaces the compositor
    /// while audio keeps playing; lookahead frames of the replaced graph
    /// must never be shown under the new revision.</summary>
    internal static bool AcceptPlayback(int generation, bool playing,
        int activeGeneration, long capturedRevision, long projectRevision,
        int frameVideoGraph, int activeVideoGraph) =>
        AcceptPlayback(generation, playing, activeGeneration,
            capturedRevision, projectRevision) &&
        frameVideoGraph == activeVideoGraph;

    internal static bool AcceptStill(bool cancelled, long capturedRevision,
        long projectRevision, int capturedProxyRevision, int proxyRevision) =>
        !cancelled && capturedRevision == projectRevision &&
        capturedProxyRevision == proxyRevision;

    internal static int FrameAt(double seconds, SequenceFrameRate rate) =>
        (int)Math.Min(int.MaxValue, SequenceTimecode.FrameAt(
            double.IsFinite(seconds) ? seconds : 0, rate));

    // Permit the sequence's end-of-timeline cursor to sit on the first frame
    // AFTER the last playable frame. Never seek before zero or beyond that.
    private static long LastCursorFrame(double duration, SequenceFrameRate rate) =>
        (long)Math.Ceiling(Math.Max(0, double.IsFinite(duration) ? duration : 0)
            * rate.Value - 1e-8);

    internal static double Snap(double seconds, double duration,
        SequenceFrameRate rate)
    {
        if (!double.IsFinite(seconds)) seconds = 0;
        var last = LastCursorFrame(duration, rate);
        return SequenceTimecode.SecondsAt(
            Math.Clamp(SequenceTimecode.FrameAt(seconds, rate), 0, last), rate);
    }

    internal static double Step(double seconds, long deltaFrames, double duration,
        SequenceFrameRate rate)
    {
        var frame = SequenceTimecode.FrameAt(
            double.IsFinite(seconds) ? seconds : 0, rate);
        var last = LastCursorFrame(duration, rate);
        return SequenceTimecode.SecondsAt(Math.Clamp(frame + deltaFrames, 0, last), rate);
    }
}
