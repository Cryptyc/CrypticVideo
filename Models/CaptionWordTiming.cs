namespace CrypticVideo.Models;

/// <summary>Word timing is relative to its owning caption clip, in seconds.
/// Imported Whisper SRT cues lack word alignment: generated timings are
/// estimates until they are refined by the editor or imported from ASS \k tags.</summary>
public sealed record CaptionWordTiming(string Text, double Start, double End)
{
    public static bool Valid(IReadOnlyList<CaptionWordTiming>? words, double duration)
    {
        if (words is null) return true;
        if (words.Count > 200 || !double.IsFinite(duration) || duration <= 0)
            return false;
        var end = 0d;
        foreach (var word in words)
        {
            if (word is null || string.IsNullOrWhiteSpace(word.Text) ||
                word.Text.Length > 100 || !double.IsFinite(word.Start) ||
                !double.IsFinite(word.End) || word.Start < end - 1e-6 ||
                word.Start < 0 || word.End <= word.Start ||
                word.End > duration + 1e-5)
                return false;
            end = word.End;
        }
        return true;
    }
}
