using System.Globalization;
using System.Text;

namespace CrypticVideo.Services;

/// <summary>Video-only signature for keeping the existing software decoder
/// through audio mixer edits. Use the render filter plus all leaf source
/// identities, settings and media offsets; no audio controls are included.</summary>
internal static class PlaybackVideoIdentity
{
    public static string Of(RenderSequence sequence)
    {
        var video = TimelinePreviewGraph.ForVideo(sequence);
        var text = new StringBuilder();
        text.Append(sequence.DurationSeconds.ToString("R", CultureInfo.InvariantCulture))
            .Append('|').Append(sequence.FrameRate.Ffmpeg).Append('|')
            .Append(sequence.Settings.Width).Append('x').Append(sequence.Settings.Height).AppendLine();
        foreach (var clip in TimelineNestedGraph.LeafInputs(video))
        {
            var path = clip.PreviewVideoPath is { Length: > 0 } proxy ? proxy : clip.SourcePath;
            var (seek, span) = TimeRemapFilterBuilder.InputSpan(clip, sequence.FramesPerSecond);
            text.Append(path.Length).Append(':').Append(path)
                .Append('|').Append(clip.SourceGeneration)
                .Append('|').Append(clip.IsStillImage)
                .Append('|').Append(seek.ToString("R", CultureInfo.InvariantCulture))
                .Append('|').Append(span.ToString("R", CultureInfo.InvariantCulture)).AppendLine();
        }
        text.Append(TimelinePreviewGraph.VideoFilter(video));
        return text.ToString();
    }
}
