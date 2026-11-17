using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal enum SubtitleDeliveryMode
{
    BurnIn, EmbedMovText, SidecarSrt
}

/// <summary>Build a stable subtitle payload from the immutable queued render
/// snapshot, independently of the editor's live active sequence. Consecutive
/// karaoke segments collapse back into a single logical subtitle cue.</summary>
internal static class CaptionDeliveryService
{
    public static IReadOnlyList<CaptionCue> SnapshotCues(RenderSequence sequence)
    {
        var clips = sequence.Clips
            .Where(c => c.CaptionText is not null)
            .OrderBy(c => c.Start).ToArray();
        var cues = new List<CaptionCue>();
        for (var i = 0; i < clips.Length;)
        {
            var first = clips[i];
            var j = i + 1;
            if (!string.IsNullOrEmpty(first.CaptionGroupId))
            {
                while (j < clips.Length &&
                    clips[j].CaptionGroupId == first.CaptionGroupId &&
                    clips[j].CaptionText == first.CaptionText &&
                    Math.Abs(clips[j].Start - clips[j - 1].Start -
                        clips[j - 1].Duration) < .04)
                    j++;
            }
            var end = clips[j - 1].Start + clips[j - 1].Duration;
            if (end > first.Start && first.CaptionText is { Length: > 0 } text)
                cues.Add(new CaptionCue(first.Start, end, text));
            i = j;
        }
        return cues;
    }

    public static RenderSequence WithoutBurnedCaptions(RenderSequence sequence) =>
        sequence with
        {
            Clips = sequence.Clips.Where(c => c.CaptionText is null)
                .Select(c => c.NestedSequence is null ? c :
                    c with { NestedSequence = WithoutBurnedCaptions(c.NestedSequence) })
                .ToArray()
        };
}
