using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal sealed record MediaFingerprint(
    string Id, string FilePath, string Sha256, long Size, long LastWriteTicks);
internal sealed record MediaLibraryProgress(int Completed, int Total, string Detail);
internal sealed record MediaRelinkSuggestion(string AssetId, string Path,
    MediaAsset Probe, MediaSourceFileStamp Stamp);

/// <summary>Queries over project-owned media metadata. Saved smart collections
/// reuse the exact same matcher as the free-text Media Bin search.</summary>
internal static class MediaLibraryService
{
    public static IReadOnlyList<MediaAsset> Filter(EditorProject project,
        IEnumerable<MediaAsset> candidates, string query,
        IReadOnlySet<string>? duplicateIds = null,
        IReadOnlyDictionary<string, IntelligentMediaSearch.TagSummary>? generatedTags = null)
    {
        return FilterSnapshot(candidates, Terms(query), UsedMedia(project), duplicateIds, generatedTags);
    }

    internal static string[] Terms(string query) =>
Regex.Matches(query ?? "", "(?:[^\\s\"]+:\"[^\"]*\"|\"[^\"]*\"|\\S+)")
            .Select(hit => hit.Value.Trim().Replace("\"", ""))
            .Where(term => term.Length > 0).Take(32).ToArray();

    internal static IReadOnlySet<string> UsedMedia(EditorProject project) =>
        project.Sequences
            .SelectMany(sequence => sequence.Clips)
            .Where(clip => !string.IsNullOrEmpty(clip.MediaId))
            .Select(clip => clip.MediaId)
            .ToHashSet(StringComparer.Ordinal);

    internal static IReadOnlyList<MediaAsset> FilterSnapshot(IEnumerable<MediaAsset> candidates,
        string[] terms, IReadOnlySet<string> used, IReadOnlySet<string>? duplicates,
        IReadOnlyDictionary<string, IntelligentMediaSearch.TagSummary>? generatedTags = null) =>
        candidates.Where(asset => terms.All(term => Matches(asset, term, used, duplicates, generatedTags))).ToArray();

    // Capture mutable metadata on the dispatcher. Source settings are immutable
    // records replaced by source transactions; no project collections reach workers.
    internal static MediaAsset Snapshot(MediaAsset a) => new()
    {
        Id = a.Id, FilePath = a.FilePath, OriginalFilePath = a.OriginalFilePath,
        ConformedFilePath = a.ConformedFilePath, DurationSeconds = a.DurationSeconds,
        HasVideo = a.HasVideo, HasAudio = a.HasAudio, Width = a.Width, Height = a.Height,
        FramesPerSecond = a.FramesPerSecond, NominalFramesPerSecond = a.NominalFramesPerSecond,
        VariableFrameCadence = a.VariableFrameCadence,
        VideoCodec = a.VideoCodec, AudioCodec = a.AudioCodec, PixelFormat = a.PixelFormat,
        AudioSampleRate = a.AudioSampleRate, AudioChannelLayout = a.AudioChannelLayout,
        AudioStreamCount = a.AudioStreamCount,
        AudioChannelCount = a.AudioChannelCount,
        RotationDegrees = a.RotationDegrees, SourceTimecode = a.SourceTimecode,
        InterchangeOffline = a.InterchangeOffline, InterchangeUnresolvedTimecode = a.InterchangeUnresolvedTimecode,
        InterchangeIdentity = a.InterchangeIdentity,
        SourceSettings = a.SourceSettings, SourceGeneration = a.SourceGeneration, Camera = a.Camera,
        ColourInfo = a.ColourInfo, BinId = a.BinId, Tags = a.Tags, Rating = a.Rating, Notes = a.Notes,
        ContentSha256 = a.ContentSha256, FingerprintSize = a.FingerprintSize, FingerprintWriteTicks = a.FingerprintWriteTicks
    };

    internal static async Task<string[]> FilterAsync(MediaAsset[] candidates, MediaAsset[] all,
        string[] terms, IReadOnlySet<string> used, CancellationToken token)
    {
        using var lease = await GlobalResourceManager.Shared.AcquireAsync(GlobalResourceManager.Priority.Normal,
            1, 1, token, "Filter media library").ConfigureAwait(false);
        token = lease.Token;
        var duplicates = terms.Any(t => t.Equals("duplicate", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("duplicates", StringComparison.OrdinalIgnoreCase)) ? DuplicateIds(all) : null;
        bool dialogue = terms.Any(t => t.StartsWith("dialogue:", StringComparison.OrdinalIgnoreCase));
        bool tags = terms.Any(t => new[] { "visual:", "audio:", "scene:" }.Any(p => t.StartsWith(p, StringComparison.OrdinalIgnoreCase)));
        var found = new List<MediaAsset>();
        foreach (var asset in candidates)
        {
            token.ThrowIfCancellationRequested();
            IReadOnlyDictionary<string, IntelligentMediaSearch.TagSummary>? summary = null;
            if ((tags || dialogue) && await IntelligentMediaSearch.ReadTagsAsync(asset, dialogue, token).ConfigureAwait(false) is { } item)
                summary = new Dictionary<string, IntelligentMediaSearch.TagSummary> { [asset.Id] = item };
            if (terms.All(term => Matches(asset, term, used, duplicates, summary))) found.Add(asset);
        }
        return found.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).Select(a => a.Id).ToArray();
    }

    private static bool Matches(MediaAsset asset, string token,
        IReadOnlySet<string> used, IReadOnlySet<string>? duplicates,
        IReadOnlyDictionary<string, IntelligentMediaSearch.TagSummary>? generatedTags)
    {
        bool Has(string text, string search) =>
            text.Contains(search, StringComparison.OrdinalIgnoreCase);
        if (token.Equals("hdr", StringComparison.OrdinalIgnoreCase))
            return asset.ColourInfo.Profile != VideoColourSpace.Rec709;
        if (token.StartsWith("colour:", StringComparison.OrdinalIgnoreCase) ||
            token.StartsWith("color:", StringComparison.OrdinalIgnoreCase))
        {
            var v = token[(token.IndexOf(':') + 1)..].ToLowerInvariant();
            return v switch
            {
                "hdr" => asset.ColourInfo.Profile != VideoColourSpace.Rec709,
                "pq" or "hdr10" => asset.ColourInfo.Profile == VideoColourSpace.Rec2020Pq,
                "hlg" => asset.ColourInfo.Profile == VideoColourSpace.Rec2020Hlg,
                "sdr" or "709" => asset.ColourInfo.Profile == VideoColourSpace.Rec709,
                _ => false
            };
        }
        if (token.StartsWith("bitdepth>=", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(token[10..], out var bitDepth))
            return asset.ColourInfo.BitDepth >= bitDepth;
        foreach (var kind in new[] { "visual", "audio", "scene" })
            if (token.StartsWith(kind + ":", StringComparison.OrdinalIgnoreCase))
                return IntelligentMediaSearch.TagMatches(asset, kind, token[(kind.Length + 1)..], generatedTags);
        if (token.StartsWith("dialogue:", StringComparison.OrdinalIgnoreCase))
            return IntelligentMediaSearch.DialogueMatches(asset, token[9..], generatedTags);
        if (token.StartsWith("tag:", StringComparison.OrdinalIgnoreCase))
            return asset.Tags.Split(',').Any(tag =>
                Has(tag.Trim(), token[4..]));
        if (token.StartsWith("type:", StringComparison.OrdinalIgnoreCase))
            return token[5..].ToLowerInvariant() switch
            {
                "video" => asset.HasVideo && !asset.IsStillImage,
                "audio" => asset.HasAudio && !asset.HasVideo,
                "image" or "still" => asset.IsStillImage,
                "av" => asset.HasVideo && asset.HasAudio && !asset.IsStillImage,
                _ => false
            };
        if (token.StartsWith("status:", StringComparison.OrdinalIgnoreCase))
            return token[7..].ToLowerInvariant() switch
            {
                "missing" or "offline" => asset.IsMissing,
                "online" => !asset.IsMissing,
                _ => false
            };
        if (token.StartsWith("usage:", StringComparison.OrdinalIgnoreCase))
            return token[6..].ToLowerInvariant() switch
            {
                "used" => used.Contains(asset.Id),
                "unused" => !used.Contains(asset.Id),
                _ => false
            };
        if (token.Equals("duplicate", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("duplicates", StringComparison.OrdinalIgnoreCase))
            return duplicates?.Contains(asset.Id) == true;
        if (token.Equals("favourite", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("favorite", StringComparison.OrdinalIgnoreCase))
            return asset.Rating >= 4;
        var grade = Regex.Match(token, @"^rating(?<op>>=|<=|=|:)(?<n>[0-5])$",
            RegexOptions.IgnoreCase);
        if (grade.Success)
        {
            var value = int.Parse(grade.Groups["n"].Value,
                CultureInfo.InvariantCulture);
            return grade.Groups["op"].Value switch
            {
                ">=" => asset.Rating >= value,
                "<=" => asset.Rating <= value,
                _ => asset.Rating == value
            };
        }
        var numeric = Regex.Match(token,
            @"^(?<key>width|height|fps|duration)(?<op>>=|<=|>|<|=|:)(?<n>\d+(?:\.\d+)?)$",
            RegexOptions.IgnoreCase);
        if (numeric.Success &&
            double.TryParse(numeric.Groups["n"].Value, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var target))
        {
            var actual = numeric.Groups["key"].Value.ToLowerInvariant() switch
            {
                "width" => asset.Width, "height" => asset.Height,
                "fps" => asset.FramesPerSecond, _ => asset.DurationSeconds
            };
            return numeric.Groups["op"].Value switch
            {
                ">=" => actual >= target,
                "<=" => actual <= target,
                ">" => actual > target,
                "<" => actual < target,
                _ => Math.Abs(actual - target) < .001
            };
        }
        if (token.StartsWith("path:", StringComparison.OrdinalIgnoreCase))
            return Has(asset.FilePath, token[5..]);
        if (token.StartsWith("note:", StringComparison.OrdinalIgnoreCase))
            return Has(asset.Notes, token[5..]);
        return Has(asset.Name, token) || Has(asset.FilePath, token) ||
               Has(asset.Tags, token) || Has(asset.Notes, token) ||
               Has(asset.Kind, token) || Has($"{asset.Width}x{asset.Height}", token) ||
               Has(asset.Camera.ToString(), token) || Has(asset.SourceTimecode, token) ||
               asset.SourceSettings.MarkerList.Any(m => Has(m.Name, token)) ||
               asset.SourceSettings.SubclipList.Any(s => Has(s.Name, token));
    }

    public static bool FingerprintCurrent(MediaAsset asset)
    {
        if (asset.ContentSha256.Length != 64) return false;
        try
        {
            var file = new FileInfo(asset.FilePath);
            return file.Exists && file.Length == asset.FingerprintSize &&
                file.LastWriteTimeUtc.Ticks == asset.FingerprintWriteTicks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException) { return false; }
    }

    public static IReadOnlySet<string> DuplicateIds(IEnumerable<MediaAsset> media)
    {
        var valid = media.Where(FingerprintCurrent).ToArray();
        return valid.GroupBy(m => (m.FingerprintSize, m.ContentSha256))
            .Where(group => group.Count() > 1)
            .SelectMany(group => group.Select(asset => asset.Id))
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Exact-content duplicates, not similarly named/encoded shots.
    /// First group by file size, then hash candidate files incrementally.
    /// Reuse a saved SHA only when size and mtime still match.</summary>
    public static Task<IReadOnlyList<MediaFingerprint>> ScanDuplicatesAsync(
        IReadOnlyList<MediaAsset> assets, IProgress<MediaLibraryProgress>? progress,
        CancellationToken token) => Task.Run(async () =>
    {
        using var admission = await GlobalResourceManager.Shared.AcquireAsync(
            GlobalResourceManager.Priority.Normal, 1, 1, token, "Duplicate media scan");
        token = admission.Token;
        var candidates = new List<MediaAsset>();
        foreach (var asset in assets)
        {
            token.ThrowIfCancellationRequested();
            if (!asset.IsMissing) candidates.Add(asset);
        }
        var sizes = new List<(MediaAsset Asset, long Size)>();
        foreach (var asset in candidates)
        {
            try
            {
                var info = new FileInfo(asset.FilePath);
                if (info.Exists && info.Length > 0)
                    sizes.Add((asset, info.Length));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException) { }
        }
        var needHash = sizes.GroupBy(pair => pair.Size)
            .Where(group => group.Count() > 1)
            .SelectMany(group => group.Select(pair => pair.Asset)).ToArray();
        var results = new List<MediaFingerprint>(needHash.Length);
        var count = 0;
        foreach (var asset in needHash)
        {
            token.ThrowIfCancellationRequested();
            progress?.Report(new MediaLibraryProgress(count, needHash.Length,
                "Checking " + asset.Name));
            try
            {
                var file = new FileInfo(asset.FilePath);
                var size = file.Length;
                var modified = file.LastWriteTimeUtc.Ticks;
                string sha;
                if (FingerprintCurrent(asset))
                    sha = asset.ContentSha256;
                else
                {
                    await using var stream = new FileStream(asset.FilePath,
                        FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                        1024 * 128, FileOptions.Asynchronous |
                        FileOptions.SequentialScan);
                    var hash = await SHA256.HashDataAsync(stream, token);
                    sha = Convert.ToHexString(hash).ToLowerInvariant();
                }
                file.Refresh();
                if (file.Exists && file.Length == size &&
                    file.LastWriteTimeUtc.Ticks == modified)
                    results.Add(new MediaFingerprint(asset.Id, asset.FilePath,
                        sha, size, modified));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException) { }
            count++;
        }
        progress?.Report(new MediaLibraryProgress(count, needHash.Length,
            "Duplicate analysis complete"));
        return (IReadOnlyList<MediaFingerprint>)results;
    }, token);

    /// <summary>Search a replacement folder recursively. Candidate paths
    /// must have the same basename, matching media stream types and codec
    /// geometry, and satisfy every timeline reference to that source.
    /// Ambiguous matches are deliberately excluded.</summary>
    public static async Task<IReadOnlyList<MediaRelinkSuggestion>> FindRelinksAsync(
        IReadOnlyList<MediaAsset> missing, string folder,
        IReadOnlyDictionary<string, double> maxSourceEnd,
        IProgress<MediaLibraryProgress>? progress, CancellationToken token)
    {
        if (!Directory.Exists(folder))
            throw new DirectoryNotFoundException("The selected relink folder does not exist.");
        var wanted = missing.GroupBy(asset => asset.Name,
            StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key,
                group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        // Do not recursively enumerate folders on the Avalonia UI thread.
        // Slow network drives and large footage trees must remain cancellable.
        var paths = await Task.Run(async () =>
        {
            using var admission = await GlobalResourceManager.Shared.AcquireAsync(
                GlobalResourceManager.Priority.Normal, 1, 1, token, "Find missing media");
            var scanToken = admission.Token;
            var found = new Dictionary<string, List<string>>(
                StringComparer.OrdinalIgnoreCase);
            var pending = new Stack<string>();
            pending.Push(folder);
            var enumerated = 0;
            while (pending.Count > 0)
            {
                scanToken.ThrowIfCancellationRequested();
                var dir = pending.Pop();
                try
                {
                    foreach (var path in Directory.EnumerateFiles(dir))
                    {
                        if (++enumerated > 100000)
                            throw new InvalidOperationException(
                                "Folder contains over 100,000 files. " +
                                "Choose a narrower folder.");
                        var name = Path.GetFileName(path);
                        if (!wanted.ContainsKey(name)) continue;
                        if (!found.TryGetValue(name, out var matches))
                            found[name] = matches = new List<string>();
                        if (matches.Count < 10) matches.Add(path);
                    }
                    foreach (var next in Directory.EnumerateDirectories(dir))
                        if ((File.GetAttributes(next) & FileAttributes.ReparsePoint) == 0)
                            pending.Push(next);
                }
                catch (UnauthorizedAccessException) { }
                catch (IOException) { }
            }
            return found;
        }, token);
        var suggestions = new List<MediaRelinkSuggestion>();
        var completed = 0;
        foreach (var source in missing)
        {
            token.ThrowIfCancellationRequested();
            progress?.Report(new MediaLibraryProgress(completed, missing.Count,
                "Matching " + source.Name));
            var valid = new List<MediaRelinkSuggestion>();
            foreach (var path in paths.GetValueOrDefault(source.Name) ??
                new List<string>())
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var stamp = MediaSourceFileStamp.Capture(path);
                    var probe = await FfmpegMediaService.ProbeAsync(path, token);
                    if (!stamp.Matches(probe.FilePath) || !IsSuitableReplacement(source, probe,
                            maxSourceEnd.GetValueOrDefault(source.Id),
                            strictDuration: true))
                        continue;
                    await VerifyEquivalentRecordingAsync(source, probe, stamp, token);
                    if (stamp.Matches(probe.FilePath))
                        valid.Add(new MediaRelinkSuggestion(source.Id, path, probe, stamp));
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException
                    or InvalidOperationException or UnauthorizedAccessException) { }
            }
            if (valid.Count == 1) suggestions.Add(valid[0]);
            completed++;
        }
        progress?.Report(new MediaLibraryProgress(completed, missing.Count,
            "Relink search complete"));
        return suggestions;
    }

    /// <summary>Current bounds across every sequence. Preserve the full old
    /// span for alternate multicam angles even when not currently cut in.</summary>
    public static double RequiredSourceEnd(EditorProject project, MediaAsset asset)
    {
        var end = project.Sequences.SelectMany(s => s.Clips)
            .Where(c => c.MediaId == asset.Id && !asset.IsStillImage)
            .Select(c => c.SourceRange().Maximum).DefaultIfEmpty(0).Max();
        end = Math.Max(end, asset.SourceSettings.RequiredEnd);
        if (project.Sequences.Any(s => s.MulticamGroups.Any(g =>
            g.AudioMediaId == asset.Id || g.Angles.Any(a => a.MediaId == asset.Id))))
            end = Math.Max(end, asset.DurationSeconds);
        return end;
    }

    public static bool HasConflictingPath(EditorProject project, MediaAsset asset, string path) =>
        project.Media.Any(m => m.Id != asset.Id && !string.IsNullOrWhiteSpace(m.FilePath) &&
            string.Equals(Path.GetFullPath(m.FilePath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));

    internal static MediaAsset? ResolveSourceSelection(IReadOnlyList<MediaAsset> sources, string? requestedId) =>
        requestedId is null ? sources.FirstOrDefault(m => !m.IsMissing) ?? sources.FirstOrDefault()
            : sources.FirstOrDefault(m => m.Id == requestedId);

    // Preserve the known first-stream topology throughout the source
    // lifecycle, including after a placeholder has been promoted. Legacy
    // unknown counts are not asserted; multi-stream sources may still be
    // conformed to their first stream, which is the native playback source.
    internal static bool PreservesAudioTopology(MediaAsset original, MediaAsset target) =>
        !original.HasAudio ||
        ((original.AudioStreamCount != 1 || target.AudioStreamCount == 1) &&
         (!original.AudioChannelCount.HasValue || original.AudioChannelCount == target.AudioChannelCount));

    public static bool IsSuitableReplacement(MediaAsset original, MediaAsset probe,
        double requiredEnd, bool strictDuration = false)
    {
        if (!PreservesAudioTopology(original, probe)) return false;
        if (original.InterchangeOffline)
        {
            if (!TimelineInterchangeService.TryRelinkOrigin(original, probe, out var offset))
                return false;
            if (original.HasVideo && !probe.HasVideo || original.HasAudio && !probe.HasAudio ||
                !probe.IsStillImage && probe.DurationSeconds + .05 < Math.Max(0, requiredEnd - offset) ||
                !SourceMediaSettings.IsValid(original.SourceSettings with { Transcript = null }, probe.DurationSeconds,
                    probe.HasVideo, probe.HasAudio, probe.AudioChannelLayout))
                return false;
            return original.IsStillImage == probe.IsStillImage ||
                original.InterchangeIdentity.Length > 0 && !probe.IsStillImage;
        }
        if (probe.HasVideo != original.HasVideo ||
            probe.HasAudio != original.HasAudio ||
            probe.DurationSeconds + .05 < requiredEnd ||
            !SourceMediaSettings.IsValid(original.SourceSettings with { Transcript = null }, probe.DurationSeconds,
                probe.HasVideo, probe.HasAudio, probe.AudioChannelLayout))
            return false;
        if (original.Width > 0 && probe.Width != original.Width ||
            original.Height > 0 && probe.Height != original.Height)
            return false;
        if (original.FramesPerSecond > 1 && probe.FramesPerSecond > 1 &&
            Math.Abs(original.FramesPerSecond - probe.FramesPerSecond) > .1)
            return false;
        if (original.IsStillImage != probe.IsStillImage)
            return false;
        if (strictDuration && !original.IsStillImage &&
            Math.Abs(original.DurationSeconds - probe.DurationSeconds) >
                Math.Max(.5, original.DurationSeconds * .01))
            return false;
        return true;
    }

    internal static bool VerifiedEquivalentRecording(MediaAsset original, MediaAsset replacement) =>
        original.ContentSha256.Length == 64 && original.FingerprintSize == replacement.FingerprintSize &&
        string.Equals(original.ContentSha256, replacement.ContentSha256, StringComparison.OrdinalIgnoreCase) &&
        (original.IsMissing || FingerprintCurrent(original)) && FingerprintCurrent(replacement);

    internal static async Task VerifyEquivalentRecordingAsync(MediaAsset original, MediaAsset candidate,
        MediaSourceFileStamp stamp, CancellationToken token = default)
    {
        // Only hash candidates when we have a previously recorded digest to
        // compare. An unknown or transcoded recording is never assumed equal.
        if (original.ContentSha256.Length != 64 || original.FingerprintSize != stamp.Size ||
            (!original.IsMissing && !FingerprintCurrent(original))) return;
        using var admission = await GlobalResourceManager.Shared.AcquireAsync(
            GlobalResourceManager.Priority.Normal, 1, 1, token, "Verify relink recording");
        token = admission.Token;
        await using var stream = new FileStream(candidate.FilePath, FileMode.Open, FileAccess.Read,
            FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).ToLowerInvariant();
        if (!stamp.Matches(candidate.FilePath)) return;
        candidate.ContentSha256 = hash;
        candidate.FingerprintSize = stamp.Size;
        candidate.FingerprintWriteTicks = stamp.LastWriteTicks;
    }

    public static MediaAsset WithRelinkedFile(MediaAsset original, MediaAsset replacement) =>
        new()
        {
            Id = original.Id, FilePath = replacement.FilePath,
            DurationSeconds = replacement.DurationSeconds,
            HasVideo = replacement.HasVideo, HasAudio = replacement.HasAudio,
            Width = replacement.Width, Height = replacement.Height,
            FramesPerSecond = replacement.FramesPerSecond,
            NominalFramesPerSecond = replacement.NominalFramesPerSecond,
            VariableFrameCadence = replacement.VariableFrameCadence,
            VideoCodec = replacement.VideoCodec, AudioCodec = replacement.AudioCodec,
            PixelFormat = replacement.PixelFormat,
            AudioSampleRate = replacement.AudioSampleRate,
            AudioChannelLayout = replacement.AudioChannelLayout,
            AudioStreamCount = replacement.AudioStreamCount,
            AudioChannelCount = replacement.AudioChannelCount,
            RotationDegrees = replacement.RotationDegrees,
            SourceTimecode = replacement.SourceTimecode,
            InterchangeIdentity = original.InterchangeIdentity,
            BinId = original.BinId, Tags = original.Tags, Rating = original.Rating,
            Notes = original.Notes,
            SourceSettings = original.SourceSettings, Camera = replacement.Camera,
            SourceGeneration = VerifiedEquivalentRecording(original, replacement)
                ? original.SourceGeneration : Guid.NewGuid().ToString("N"),
            ContentSha256 = FingerprintCurrent(replacement) ? replacement.ContentSha256 : "",
            FingerprintSize = FingerprintCurrent(replacement) ? replacement.FingerprintSize : 0,
            FingerprintWriteTicks = FingerprintCurrent(replacement) ? replacement.FingerprintWriteTicks : 0,
            // Reprobe the source tags/bit depth; retain intentional user
            // overrides, which are project annotations rather than file tags.
            ColourInfo = replacement.ColourInfo with
            { Override = original.ColourInfo.Override }
            // Only the freshly verified candidate fingerprint is carried.
        };
}
