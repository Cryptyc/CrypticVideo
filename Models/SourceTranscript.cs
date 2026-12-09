namespace CrypticVideo.Models;

/// <summary>Raw recording coordinates, not clip-relative or sequence coordinates.
/// Estimated word boundaries are explicitly distinguished from timed words.</summary>
public sealed record TranscriptWord(string Text, double Start, double End, bool Estimated, string Speaker = "");
public sealed record TranscriptPassage(string Text, double Start, double End,
    string Speaker, IReadOnlyList<TranscriptWord> Words);
public sealed record TranscriptSpeechRegion(double Start, double End);
public sealed record TranscriptRecordingStamp(long Size, long LastWriteTicks);
public sealed record SourceTranscript(string Generation, IReadOnlyList<TranscriptPassage> Passages,
    IReadOnlyList<TranscriptSpeechRegion>? SpeechRegions = null,
    TranscriptRecordingStamp? RecordingStamp = null, double? AnalyzedThroughSeconds = null)
{
    public static bool Valid(SourceTranscript? transcript, double duration, bool audio)
    {
        if (transcript is null) return true;
        if (!audio || !double.IsFinite(duration) || duration <= 0 || transcript.Generation is null || transcript.Generation.Length > 128 ||
            transcript.Passages is null || transcript.Passages.Count > 50000 ||
            transcript.RecordingStamp is { Size: <= 0 } or { LastWriteTicks: <= 0 } ||
            transcript.AnalyzedThroughSeconds is { } through && (!double.IsFinite(through) || through < 0 || through > duration + .05)) return false;
        var last = 0d;
        var words = 0;
        foreach (var p in transcript.Passages)
        {
            if (p is null || string.IsNullOrWhiteSpace(p.Text) || p.Text.Length > 4096 ||
                p.Speaker is null || p.Speaker.Length > 128 ||
                !double.IsFinite(p.Start) || !double.IsFinite(p.End) ||
                p.Start < 0 || p.Start < last - 1e-7 || p.End <= p.Start || p.End > duration + 1e-7 ||
                p.Words is null || p.Words.Count > 500) return false;
            last = p.Start;
            words += p.Words.Count;
            if (words > 100000) return false;
            var previous = p.Start;
            foreach (var w in p.Words)
            {
                if (w is null || string.IsNullOrWhiteSpace(w.Text) || w.Text.Length > 256 || w.Speaker is null || w.Speaker.Length > 128 ||
                    !double.IsFinite(w.Start) || !double.IsFinite(w.End) ||
                    w.Start < previous - 1e-7 || w.End < w.Start || (!w.Estimated && w.End <= w.Start) || w.End > p.End + 1e-7)
                    return false;
                previous = w.End;
            }
        }
        if (transcript.SpeechRegions is { } speech)
        {
            if (speech.Count > 100000) return false;
            var previousEnd = 0d;
            foreach (var region in speech)
            {
                if (region is null || !double.IsFinite(region.Start) || !double.IsFinite(region.End) ||
                    region.Start < previousEnd - 1e-7 || region.End <= region.Start || region.End > duration + 1e-7 ||
                    (transcript.AnalyzedThroughSeconds is { } analyzed && region.End > analyzed + 1e-7))
                    return false;
                previousEnd = region.End;
            }
        }
        return true;
    }
}
