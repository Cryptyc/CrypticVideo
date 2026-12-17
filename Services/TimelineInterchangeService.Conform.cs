using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal static partial class TimelineInterchangeService
{
    /// <summary>Conservative automatic conform only when the missing
    /// reference actually carries nonzero source timecode and an online
    /// project asset agrees on basename, timecode, streams and length.
    /// Never guess between multiple matching camera files.</summary>
    private static double ResolveSourceOffset(MediaAsset asset, SequenceFrameRate rate,
        double sourceStart, double? availableStart)
    {
        var timecode = SourceTimecodeFrames(asset, SequenceSettings.Default with { FrameRate = rate }) / rate.Value;
        return availableStart ?? (timecode > 0 && sourceStart >= timecode - .5 ? timecode : 0);
    }

    internal static bool CoversMediaNeed(MediaAsset asset, MediaNeed need, SequenceFrameRate rate)
    {
        if (need.OnVideo && !asset.HasVideo || need.OnAudio && !asset.HasAudio) return false;
        if (asset.IsStillImage) return true;
        if (!double.IsFinite(asset.DurationSeconds) || asset.DurationSeconds <= 0) return false;
        if (need.Requirements is null || need.Requirements.Count == 0)
            return asset.DurationSeconds + .5 / rate.Value >= need.RequiredSeconds;
        // The declared available range sizes an offline placeholder, not a
        // requirement to possess the entire original recording. Validate
        // actual editorial source intervals in their own sequence timebase.
        foreach (var item in need.Requirements)
        {
            var itemRate = item.FrameRate ?? rate;
            var start = item.SourceStart - ResolveSourceOffset(asset, itemRate, item.SourceStart, item.AvailableStart);
            if (start < -.5 / itemRate.Value) return false;
            var span = item.Freeze ? 1 / itemRate.Value :
                SequenceTimecode.SnapSeconds(item.Duration, itemRate) *
                Math.Clamp(Math.Abs(item.Speed), ClipTimeRemap.MinimumSpeed, ClipTimeRemap.MaximumSpeed);
            if (!double.IsFinite(start + span) || start + span > asset.DurationSeconds + .5 / itemRate.Value)
                return false;
        }
        return true;
    }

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
