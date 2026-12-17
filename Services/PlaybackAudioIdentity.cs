using System.Globalization;
using System.Text;

namespace CrypticVideo.Services;

/// <summary>
/// Describes everything the continuous preview audio producer feeds FFmpeg
/// for a timeline snapshot: the audible leaf inputs (path and input span),
/// the complete audio-only filter graph and the timeline length.
///
/// Two snapshots with equal identities produce identical preview audio.
/// An edit that leaves the identity unchanged (a colour grade, transform,
/// mask, title or video-only transition) can therefore replace just the
/// video compositor while the WaveOut device, PCM lookahead and audio clock
/// keep running. The identity is derived from the same graph builder the
/// audio producer uses, so a new audio feature is covered automatically
/// rather than through a hand-maintained list of "audio" properties.
/// </summary>
internal static class PlaybackAudioIdentity
{
    public static string Of(RenderSequence sequence, bool surround = false)
    {
        using var timing = RendererProfiler.Measure("Playback audio identity");
        var audio = TimelinePreviewGraph.ForAudio(sequence);
        var text = new StringBuilder(1024);
        text.Append("duration=")
            .Append(sequence.DurationSeconds.ToString("R", CultureInfo.InvariantCulture))
            .Append(";fps=").Append(sequence.FrameRate.Ffmpeg)
            .Append('\n');

        // Mirrors FfmpegTimelinePreviewPlayer.StartProcess(video: false):
        // the audio mixer always opens original media, never proxies.
        foreach (var clip in TimelineNestedGraph.LeafInputs(audio))
        {
            var (seek, span) = TimeRemapFilterBuilder.InputSpan(
                clip, sequence.FramesPerSecond);
            text.Append("input=").Append(clip.SourcePath.Length).Append(':').Append(clip.SourcePath)
                .Append(";generation=").Append(clip.SourceGeneration.Length).Append(':')
                .Append(clip.SourceGeneration)
                .Append(";still=").Append(clip.IsStillImage ? '1' : '0')
                .Append(";ss=").Append(seek.ToString("R", CultureInfo.InvariantCulture))
                .Append(";t=").Append(span.ToString("R", CultureInfo.InvariantCulture))
                .Append('\n');
        }

        text.Append(surround ? "layout=5.1\n" : "layout=stereo\n");
        text.Append(TimelinePreviewGraph.AudioFilter(audio, surround));
        return text.ToString();
    }
}
