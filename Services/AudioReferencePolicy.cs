namespace CrypticVideo.Services;

/// <summary>Bound one-shot full-sequence graphs before opening decoders.
/// The ordinary preview window path remains available for larger projects.
/// This is a conservative delay-buffer estimate, not total FFmpeg RSS.</summary>
internal static class AudioReferencePolicy
{
    internal const int MaxInputs = 32;
    internal const long MaxEstimatedDelayBytes = 128L * 1024 * 1024;

    internal static string BuildGraph(RenderSequence audio, bool surround)
    {
        var graph = TimelinePreviewGraph.AudioFilter(audio, surround);
        if (!graph.EndsWith("[aout]", StringComparison.Ordinal))
            throw new InvalidDataException("Export-reference graph has no final PCM output.");
        var frames = Vst3PcmWave.Frames(audio.DurationSeconds)
            .ToString(System.Globalization.CultureInfo.InvariantCulture);
        // Preserve the exact rounded sample timeline even at fractional fps.
        return graph[..^6] + "[referenceRaw];[referenceRaw]apad=whole_len=" + frames +
            ",atrim=end_sample=" + frames + ",asetpts=PTS-STARTPTS[aout]";
    }

    internal static bool CanRender(RenderSequence sequence, bool surround = false)
    {
        var audio = TimelinePreviewGraph.ForAudio(sequence);
        if (TimelineNestedGraph.LeafInputs(audio).Count > MaxInputs) return false;
        double delayBytes = 0;
        bool Visit(RenderSequence current, int depth, bool bed)
        {
            if (depth > 4) return false;
            foreach (var clip in current.Clips)
            {
                if (!double.IsFinite(clip.Start) || clip.Start < 0) return false;
                var native = bed && NativeSurroundRouting.IsTrack(current, clip.TrackIndex);
                // Double samples plus a factor of two for filter buffering.
                delayBytes += clip.Start * 48000 * (native ? 96 : 32);
                if (delayBytes > MaxEstimatedDelayBytes) return false;
                if (clip.NestedSequence is { } child && !Visit(child, depth + 1, native)) return false;
            }
            return true;
        }
        return Visit(audio, 0, surround);
    }
}
