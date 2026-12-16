namespace CrypticVideo.Services;

/// <summary>Bound one-shot full-sequence graphs before opening decoders.
/// The ordinary preview window path remains available for larger projects.
/// This is a conservative delay-buffer estimate, not total FFmpeg RSS.</summary>
internal static class AudioReferencePolicy
{
    internal const int MaxInputs = 32;
    internal const long MaxEstimatedDelayBytes = 128L * 1024 * 1024;

    internal static bool CanRender(RenderSequence sequence)
    {
        var audio = TimelinePreviewGraph.ForAudio(sequence);
        if (TimelineNestedGraph.LeafInputs(audio).Count > MaxInputs) return false;
        double seconds = 0;
        bool Visit(RenderSequence current, int depth)
        {
            if (depth > 4) return false;
            foreach (var clip in current.Clips)
            {
                if (!double.IsFinite(clip.Start) || clip.Start < 0) return false;
                seconds += clip.Start;
                // Worst-case double stereo plus six-channel final graph margin.
                if (seconds * 48000 * 32 > MaxEstimatedDelayBytes) return false;
                if (clip.NestedSequence is { } child && !Visit(child, depth + 1)) return false;
            }
            return true;
        }
        return Visit(audio, 0);
    }
}
