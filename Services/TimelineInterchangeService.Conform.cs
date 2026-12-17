using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal static partial class TimelineInterchangeService
{
    /// <summary>Conservative automatic conform only when the missing
    /// reference actually carries nonzero source timecode and an online
    /// project asset agrees on basename, timecode, streams and length.
    /// Never guess between multiple matching camera files.</summary>
    private static double ResolveSourceOffset(MediaAsset asset, SequenceFrameRate rate,
        double sourceStart, double? availableStart, bool unresolvedTimecode = false)
    {
        if (availableStart.HasValue) return availableStart.Value;
        var nativeTimecode = SourceTimecodeSeconds(asset, rate);
        if (unresolvedTimecode)
        {
            if (asset.InterchangeUnresolvedTimecode) return 0;
            if (nativeTimecode is null && !string.IsNullOrWhiteSpace(asset.SourceTimecode)) return double.NaN;
            return nativeTimecode ?? 0;
        }
        var timecode = nativeTimecode ?? 0;
        return timecode > 0 && sourceStart >= timecode - .5 ? timecode : 0;
    }

    internal static MediaAsset? UniquePathMatch(IEnumerable<MediaAsset> candidates)
    {
        var matches = candidates.Take(2).ToArray();
        if (matches.Length > 1)
            throw new InvalidDataException("Multiple project assets match the interchange media path; resolve the duplicate references first.");
        return matches.SingleOrDefault();
    }

    // Until an EDL recording is located, provisional clip coordinates are
    // absolute source timecode seconds. On relink subtract the verified
    // native timecode origin exactly once, rather than guessing a file in.
    internal static bool TryRelinkOrigin(MediaAsset original, MediaAsset target, out double offset)
    {
        offset = 0;
        if (!original.InterchangeOffline) return true;
        var fallback = SequenceFrameRate.Nearest(original.NominalFramesPerSecond) ?? SequenceFrameRate.Fps25;
        var actual = SourceTimecodeSeconds(target, fallback);
        if (original.InterchangeUnresolvedTimecode)
        {
            // No timecode tag: zero-origin source remains possible, but
            // every projected edit must still fit the real recording.
            if (actual is null && !string.IsNullOrWhiteSpace(target.SourceTimecode)) return false;
            offset = actual ?? 0;
            return double.IsFinite(offset) && offset >= 0;
        }
        if (!string.IsNullOrWhiteSpace(original.SourceTimecode))
        {
            var expected = SourceTimecodeSeconds(original, fallback);
            return actual is not null && expected is not null &&
                Math.Abs(expected.Value - actual.Value) <= .5 / fallback.Value;
        }
        return true;
    }

    // Nonzero declared available-range origins are source identity evidence.
    // Zero is also used by file-relative formats, so it is not a claim
    // about the recording's physical timecode. Check every individual
    // requirement, including conflicting origins hidden by aggregation.
    internal static bool MatchesDeclaredSourceOrigins(MediaAsset asset, MediaNeed need, SequenceFrameRate rate)
    {
        bool Matches(double? expected, SequenceFrameRate itemRate)
        {
            if (expected is not > 0) return true;
            var actual = SourceTimecodeSeconds(asset, itemRate);
            return actual.HasValue && Math.Abs(actual.Value - expected.Value) <= .5 / itemRate.Value + 1e-9;
        }
        return Matches(need.SourceTimecodeSeconds, rate) &&
            (need.Requirements is null || need.Requirements.All(item =>
                Matches(item.AvailableStart, item.FrameRate ?? rate)));
    }

    internal static bool HasConflictingDeclaredOrigins(MediaNeed need, SequenceFrameRate rate)
    {
        var origins = (need.Requirements ?? Array.Empty<SourceRequirement>())
            .Where(r => r.AvailableStart is > 0).ToArray();
        if (origins.Length < 2) return false;
        var minimum = origins.Min(r => r.AvailableStart!.Value);
        var maximum = origins.Max(r => r.AvailableStart!.Value);
        return maximum - minimum > origins.Min(r => .5 / (r.FrameRate ?? rate).Value) + 1e-9;
    }

    internal static bool CoversMediaNeed(MediaAsset asset, MediaNeed need, SequenceFrameRate rate)
    {
        if (!MatchesDeclaredSourceOrigins(asset, need, rate)) return false;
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
            var start = item.SourceStart - ResolveSourceOffset(asset, itemRate, item.SourceStart, item.AvailableStart, item.UnresolvedTimecode);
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
        var matches = assets.Where(a => !a.IsMissing &&
            CoversMediaNeed(a, need, rate) &&
            (string.Equals(Path.GetFileName(a.FilePath), name, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(Path.GetFileName(a.OriginalFilePath), name, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        ambiguous = matches.Length > 1;
        return matches.Length == 1 ? matches[0] : null;
    }
}
