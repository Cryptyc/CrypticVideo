using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal static partial class TimelineInterchangeService
{
    /// <summary>Conservative automatic conform only when the missing
    /// reference actually carries nonzero source timecode and an online
    /// project asset agrees on basename, timecode, streams and length.
    /// Never guess between multiple matching camera files.</summary>
    internal static bool CoversMediaNeed(MediaAsset asset, MediaNeed need, SequenceFrameRate rate) =>
        (asset.IsStillImage || (double.IsFinite(asset.DurationSeconds) &&
            asset.DurationSeconds + .5 / rate.Value >= need.RequiredSeconds)) &&
        (!need.OnVideo || asset.HasVideo) && (!need.OnAudio || asset.HasAudio);

    internal static MediaAsset? FindConformCandidate(MediaNeed need,
        IEnumerable<MediaAsset> assets, SequenceFrameRate rate, out bool ambiguous)
    {
        ambiguous = false;
        if (need.SourceTimecodeSeconds is not > 0 || !double.IsFinite(need.RequiredSeconds))
            return null;
        var name = Path.GetFileName(need.Path);
        var expected = SequenceTimecode.FrameAt(need.SourceTimecodeSeconds.Value, rate);
        var settings = SequenceSettings.Default with { FrameRate = rate };
        var matches = assets.Where(a => !a.IsMissing &&
            CoversMediaNeed(a, need, rate) &&
            (string.Equals(Path.GetFileName(a.FilePath), name, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(Path.GetFileName(a.OriginalFilePath), name, StringComparison.OrdinalIgnoreCase)) &&
            SourceTimecodeFrames(a, settings) == expected).Take(2).ToArray();
        ambiguous = matches.Length > 1;
        return matches.Length == 1 ? matches[0] : null;
    }
}
