using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal enum ArchiveProxyMode { Exclude, IncludeReady, Regenerate }

internal sealed record ProjectArchiveOptions(
    string Destination, bool CreateZip, bool TrimUnusedMedia,
    double HandleSeconds, ArchiveProxyMode Proxies);

internal sealed record ProjectArchiveProgress(int Completed, int Total, string Description);
internal sealed record ProjectArchiveResult(string Path, int MediaCount,
    int TrimmedCount, int ProxyCount, IReadOnlyList<string> Warnings);

internal sealed record ArchiveFileEntry(string RelativePath, long Bytes, string Sha256);
internal sealed record ArchiveManifest(int SchemaVersion, DateTimeOffset CreatedUtc,
    string ProjectFile, IReadOnlyList<ArchiveFileEntry> Files,
    IReadOnlyList<string> Warnings, IReadOnlyList<string> RequiredFontFamilies);

/// <summary>Builds a completely separate, relocatable project copy, staging
/// every output before an atomic publish. Never changes source files or
/// the currently opened EditorProject.</summary>
internal static class ProjectArchiveService
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    internal static string ArchiveIdToken(string id) =>
        Convert.ToHexString(SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(id)))[..24].ToLowerInvariant();

    private static string N(double x) =>
        x.ToString("0.######", CultureInfo.InvariantCulture);

    internal static async Task<ProjectArchiveResult> CreateAsync(
        ProjectFile document, string sourceProjectDirectory,
        ProjectArchiveOptions options, IProgress<ProjectArchiveProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(options.Proxies) ||
            !double.IsFinite(options.HandleSeconds) ||
            options.HandleSeconds is < 0 or > 30)
            throw new ArgumentException("Invalid consolidation settings.");
        var destination = Path.GetFullPath(options.Destination);
        var parent = Path.GetDirectoryName(destination)!;
        var bundleName = options.CreateZip
            ? Path.GetFileNameWithoutExtension(destination)
            : Path.GetFileName(destination);
        if (string.IsNullOrWhiteSpace(bundleName))
            throw new ArgumentException("Choose an archive name.");
        var published = destination;
        if (File.Exists(published) || Directory.Exists(published))
            throw new IOException("The archive destination already exists. Choose a new name.");
        if (options.CreateZip &&
            !Path.GetExtension(destination).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Archive packages require a .zip destination.");
        Directory.CreateDirectory(parent);
        var stage = Path.Combine(parent, ".crypticvideo-archive-" +
            Guid.NewGuid().ToString("N"));
        var partialZip = Path.Combine(parent, ".crypticvideo-archive-" +
            Guid.NewGuid().ToString("N") + ".zip");
        var warnings = new List<string>();
        var media = document.Media.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var usedIds = document.Sequences.SelectMany(s => s.Clips)
            .Where(c => !string.IsNullOrWhiteSpace(c.MediaId))
            .Select(c => c.MediaId)
            .Concat(document.Sequences.SelectMany(s => s.MulticamGroups)
                .SelectMany(g => g.Angles.Select(a => a.MediaId)
                    .Append(g.AudioMediaId)))
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal).ToArray();

        if (usedIds.Any(id => !media.ContainsKey(id)))
            throw new InvalidDataException("Some clips or multicam groups reference unknown media.");
        // Clone via standard project serialization rather than editing live
        // objects; this retains all nested sequences, masks, grades and keys.
        var json = JsonSerializer.Serialize(document, Json);
        var copy = JsonSerializer.Deserialize<ProjectFile>(json, Json) ??
            throw new InvalidDataException("Project snapshot serialization failed.");
        copy.Media = copy.Media.Where(m => usedIds.Contains(m.Id, StringComparer.Ordinal))
            .ToList();
        var sourceDirectory = Path.GetFullPath(sourceProjectDirectory);
        var inputs = copy.Media.ToDictionary(m => m.Id, m =>
            Absolute(sourceDirectory, m.Path), StringComparer.Ordinal);
        foreach (var (id, path) in inputs)
            if (!File.Exists(path) || new FileInfo(path).Length == 0)
                throw new IOException("Source media is offline or empty: " +
                    media[id].Path + ". Relink it before consolidation.");

        // Collect dependent LUTs, including inactive sequences and effect stacks.
        var luts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var clip in copy.Sequences.SelectMany(s => s.Clips))
        {
            void AddLut(string? source)
            {
                if (string.IsNullOrWhiteSpace(source)) return;
                var absolute = Absolute(sourceDirectory, source);
                if (!File.Exists(absolute))
                    throw new IOException("Required colour LUT is offline: " + source);
                if (!luts.ContainsKey(absolute))
                    luts.Add(absolute, $"LUTs/lut_{luts.Count:D4}.cube");
            }
            AddLut(clip.Grade?.CubeLutPath);
            foreach (var fx in clip.EffectStack ?? new())
                AddLut(fx.Grade?.CubeLutPath);
        }

        var estimated = inputs.Values.Select(p => new FileInfo(p).Length).Sum() +
            luts.Keys.Sum(p => new FileInfo(p).Length);
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(parent)!);
            if (drive.IsReady && drive.AvailableFreeSpace < estimated * 1.05)
                throw new IOException("Insufficient disk space for the consolidated sources. " +
                    "Choose a destination with additional free space.");
        }
        catch (ArgumentException) { /* UNC/network filesystem; copy still verifies sizes */ }

        var complete = 0;
        var total = inputs.Count + luts.Count + 3;
        var trimmed = 0;
        var proxied = 0;
        try
        {
            Directory.CreateDirectory(stage);
            Directory.CreateDirectory(Path.Combine(stage, "Media"));
            Directory.CreateDirectory(Path.Combine(stage, "LUTs"));

            foreach (var entry in copy.Media)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var original = inputs[entry.Id];
                var extension = Path.GetExtension(original);
                var assetClips = copy.Sequences.SelectMany(s => s.Clips)
                    .Where(c => c.MediaId == entry.Id).ToArray();
                var multicam = copy.Sequences.SelectMany(s => s.MulticamGroups)
                    .Any(g => g.AudioMediaId == entry.Id ||
                        g.Angles.Any(a => a.MediaId == entry.Id));
                var canTrim = options.TrimUnusedMedia && assetClips.Length > 0 &&
                    !multicam && !GraphicOverlayService.IsImageFile(original) &&
                    entry.SourceSettings?.Transcript is null &&
                    (entry.SourceSettings?.RequiredEnd ?? 0) == 0 &&
                    (entry.SourceSettings?.MarkerList.Count ?? 0) == 0 &&
                    (entry.SourceSettings?.AudioMapping ?? SourceAudioMapping.Original) == SourceAudioMapping.Original &&
                    !assetClips.Any(c => c.TimeRemap?.Enabled == true ||
                        c.Stabilization?.Enabled == true || c.Masks?.Any(m => m.Track is { Count: > 0 } || m.PolygonKeys is { Count: > 0 }) == true ||
                        (c.DialogueCleanup is { } cleanup && SourceProcessingService.HasSampledAnalysis(cleanup))) &&
                    entry.ColourInfo is { BitDepth: <= 8, Rgb: false } &&
                    entry.ColourInfo?.Profile == VideoColourSpace.Rec709 &&
                    entry.DurationSeconds > 0;
                // Keep frame boundaries and handles. Use one continuous
                // source span per media ID so every timeline reference
                // can be rebased without changing link/sequence semantics.
                var from = 0.0;
                var to = entry.DurationSeconds;
                if (canTrim)
                {
                    from = Math.Max(0, assetClips.Min(c => c.SourceIn) -
                        options.HandleSeconds);
                    to = Math.Min(entry.DurationSeconds,
                        assetClips.Max(c => c.SourceIn + c.Duration) +
                        options.HandleSeconds);
                    var sourceFps = entry.FramesPerSecond is > 0 and <= 240
                        ? entry.FramesPerSecond : 30;
                    from = Math.Floor(from * sourceFps) / sourceFps;
                    to = Math.Ceiling(to * sourceFps) / sourceFps;
                    to = Math.Min(to, entry.DurationSeconds);
                    canTrim = to - from > .1 &&
                        to - from < entry.DurationSeconds - .1;
                }
                if (options.TrimUnusedMedia && !canTrim && assetClips.Length > 0)
                    warnings.Add("Kept full original for " + Path.GetFileName(entry.Path) +
                        " (source annotations/channel mapping, multicam, remap, stabilization, still or too little unused footage).");
                var name = "source_" + ArchiveIdToken(entry.Id) +
                    (canTrim ? ".mkv" : extension.ToLowerInvariant());
                var relative = "Media/" + name;
                var output = Path.Combine(stage, "Media", name);
                progress?.Report(new ProjectArchiveProgress(complete, total,
                    "Collecting " + Path.GetFileName(original)));
                if (canTrim)
                {
                    await TranscodeSegmentAsync(original, output, from,
                        to - from, entry.HasVideo, entry.HasAudio, cancellationToken);
                    var info = await FfmpegMediaService.ProbeAsync(output, cancellationToken);
                    if (info.DurationSeconds + .05 < to - from ||
                        info.HasVideo != entry.HasVideo ||
                        info.HasAudio != entry.HasAudio ||
                        info.Width != entry.Width || info.Height != entry.Height ||
                        entry.HasAudio && (entry.AudioStreamCount == 1 && info.AudioStreamCount != 1 ||
                            entry.AudioChannelCount.HasValue && entry.AudioChannelCount != info.AudioChannelCount))
                        throw new InvalidDataException(
                            "Trimmed source failed stream, dimensions or duration verification.");
                    // Clip positions remain the same; only source offsets
                    // shift to account for the new beginning of the file.
                    foreach (var clip in assetClips) clip.SourceIn -= from;
                    entry.SourceGeneration = Guid.NewGuid().ToString("N");
                    entry.DurationSeconds = info.DurationSeconds;
                    entry.FramesPerSecond = info.FramesPerSecond;
                    entry.Width = info.Width;
                    entry.Height = info.Height;
                    entry.HasVideo = info.HasVideo;
                    entry.HasAudio = info.HasAudio;
                    entry.NominalFramesPerSecond = info.NominalFramesPerSecond;
                    entry.VariableFrameCadence = info.VariableFrameCadence;
                    entry.VideoCodec = info.VideoCodec;
                    entry.AudioCodec = info.AudioCodec;
                    entry.PixelFormat = info.PixelFormat;
                    entry.AudioSampleRate = info.AudioSampleRate;
                    entry.AudioChannelLayout = info.AudioChannelLayout;
                    entry.AudioStreamCount = info.AudioStreamCount;
                    entry.AudioChannelCount = info.AudioChannelCount;
                    entry.RotationDegrees = info.RotationDegrees;
                    entry.SourceTimecode = info.SourceTimecode;
                    // Preserve the original verified Rec.709 source
                    // interpretation (including manual colour overrides).
                    // The trimmed FFV1 container may have fewer stream tags.
                    trimmed++;
                }
                else await CopyFileAsync(original, output, cancellationToken);
                entry.Path = relative;
                // Portable archives contain the active media only. Do not
                // retain absolute paths to external camera originals or
                // local conformed-cache copies in the archived project.
                entry.OriginalPath = "";
                entry.ConformedPath = "";
                // A newly created file cannot reuse the original fingerprint.
                entry.ContentSha256 = "";
                entry.FingerprintSize = 0;
                entry.FingerprintWriteTicks = 0;
                complete++;
                progress?.Report(new ProjectArchiveProgress(complete, total,
                    "Collected " + Path.GetFileName(original)));
            }

            foreach (var (source, relative) in luts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await CopyFileAsync(source,
                    Path.Combine(stage, relative.Replace('/', Path.DirectorySeparatorChar)),
                    cancellationToken);
                complete++;
                progress?.Report(new ProjectArchiveProgress(complete, total,
                    "Collected colour LUT " + Path.GetFileName(source)));
            }
            foreach (var clip in copy.Sequences.SelectMany(s => s.Clips))
            {
                if (clip.Grade?.CubeLutPath is { Length: > 0 } path)
                    clip.Grade = clip.Grade with
                    { CubeLutPath = luts[Absolute(sourceDirectory, path)] };
                for (var i = 0; i < clip.EffectStack.Count; i++)
                {
                    var fx = clip.EffectStack[i];
                    if (fx.Grade?.CubeLutPath is not { Length: > 0 } lut) continue;
                    clip.EffectStack[i] = fx with { Grade = fx.Grade with
                    { CubeLutPath = luts[Absolute(sourceDirectory, lut)] } };
                }
            }

            // Proxy management is a supplemental portable cache. The
            // primary media remain authoritative and independently playable.
            if (options.Proxies != ArchiveProxyMode.Exclude)
            {
                var proxyDir = Path.Combine(stage, "Proxies");
                Directory.CreateDirectory(proxyDir);
                foreach (var entry in copy.Media.Where(m =>
                    m.HasVideo && m.Width * (long)m.Height >= 1920L * 1080))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var output = Path.Combine(proxyDir, ArchiveIdToken(entry.Id) + ".mp4");
                    var source = inputs[entry.Id];
                    var existing = !inputs.ContainsKey(entry.Id) ? null :
                        ProxyMediaService.ReadyProxyForFile(source);
                    if (options.Proxies == ArchiveProxyMode.IncludeReady &&
                        !CanUseOriginalProxy(entry.Id, document, copy))
                        existing = null; // trimmed media need a new proxy.
                    if (options.Proxies == ArchiveProxyMode.IncludeReady &&
                        existing is null)
                    {
                        warnings.Add("No current ready proxy for " + Path.GetFileName(entry.Path) +
                            "; recipient can regenerate it on project open.");
                        continue;
                    }
                    if (options.Proxies == ArchiveProxyMode.IncludeReady)
                        await CopyFileAsync(existing!, output, cancellationToken);
                    else
                        await GenerateProxyAsync(Path.Combine(stage,
                            entry.Path.Replace('/', Path.DirectorySeparatorChar)),
                            output, cancellationToken);
                    proxied++;
                }
            }

            var projectFile = "Project.crypticvideo";
            var projectPath = Path.Combine(stage, projectFile);
            await ProjectFileService.SaveAsync(copy, projectPath, cancellationToken);
            var loaded = await ProjectFileService.ReadAsync(projectPath, cancellationToken);
            var model = ProjectFileService.ToModel(loaded, projectPath);
            if (model.Media.Any(m => m.IsMissing))
                throw new InvalidDataException("Archive verification found offline media.");
            if (model.Sequences.SelectMany(s => s.Clips)
                .Any(c => c.Grade.CubeLutPath is { Length: > 0 } lut && !File.Exists(lut) ||
                    c.EffectStack.Any(e => e.Grade?.CubeLutPath is { Length: > 0 } p && !File.Exists(p))))
                throw new InvalidDataException("Archived colour LUT is missing.");

            complete++;
            progress?.Report(new ProjectArchiveProgress(complete, total,
                "Verifying archive and creating checksums"));
            var files = new List<ArchiveFileEntry>();
            foreach (var path in Directory.EnumerateFiles(stage, "*",
                SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(stage, path).Replace('\\', '/');
                using var admission = await GlobalResourceManager.Shared.AcquireAsync(
                    GlobalResourceManager.Priority.Normal, 1, 1, cancellationToken, "Archive checksum");
                await using var stream = File.OpenRead(path);
                var digest = await SHA256.HashDataAsync(stream, admission.Token);
                files.Add(new ArchiveFileEntry(relative, stream.Length,
                    Convert.ToHexString(digest)));
            }
            var fonts = copy.Sequences.SelectMany(s => s.Clips)
                .Where(clip => clip.Title is not null)
                .Select(clip => clip.Title!.FontFamily)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (fonts.Length > 0)
                warnings.Add("Title font families are listed in the manifest, " +
                    "but fonts are not copied: install licensed fonts on the destination.");
            var manifest = new ArchiveManifest(1, DateTimeOffset.UtcNow,
                projectFile, files, warnings, fonts);
            await File.WriteAllTextAsync(Path.Combine(stage, "archive-manifest.json"),
                JsonSerializer.Serialize(manifest, Json), cancellationToken);
            complete++;
            if (options.CreateZip)
            {
                progress?.Report(new ProjectArchiveProgress(complete, total,
                    "Compressing verified archive"));
                // Unlike ZipFile.CreateFromDirectory, streaming each entry
                // supports cancellation while compressing multi-GB footage.
                using var admission = await GlobalResourceManager.Shared.AcquireAsync(
                    GlobalResourceManager.Priority.Normal, 2, 2, cancellationToken, "Archive compression");
                await using (var output = new FileStream(partialZip,
                    FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    1024 * 1024, FileOptions.Asynchronous))
                using (var archive = new ZipArchive(output, ZipArchiveMode.Create,
                    leaveOpen: true))
                {
                    foreach (var file in Directory.EnumerateFiles(stage, "*",
                        SearchOption.AllDirectories))
                    {
                        admission.Token.ThrowIfCancellationRequested();
                        var relative = Path.GetRelativePath(stage, file).Replace('\\', '/');
                        var entry = archive.CreateEntry(relative, CompressionLevel.Optimal);
                        await using var src = new FileStream(file, FileMode.Open,
                            FileAccess.Read, FileShare.Read,
                            1024 * 1024, FileOptions.Asynchronous);
                        using var compressed = entry.Open();
                        await src.CopyToAsync(compressed, 1024 * 1024,
                            admission.Token);
                    }
                }
                admission.Token.ThrowIfCancellationRequested();
                File.Move(partialZip, published);
            }
            else Directory.Move(stage, published);
            progress?.Report(new ProjectArchiveProgress(total, total,
                "Consolidated project published"));
            return new ProjectArchiveResult(published, copy.Media.Count,
                trimmed, proxied, warnings);
        }
        finally
        {
            if (Directory.Exists(stage))
                try { Directory.Delete(stage, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            if (File.Exists(partialZip))
                try { File.Delete(partialZip); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
        }
    }

    private static bool CanUseOriginalProxy(string id, ProjectFile original,
        ProjectFile bundled)
    {
        var prior = original.Media.FirstOrDefault(m => m.Id == id);
        var now = bundled.Media.FirstOrDefault(m => m.Id == id);
        return prior is not null && now is not null &&
            Math.Abs(prior.DurationSeconds - now.DurationSeconds) < .02;
    }

    private static string Absolute(string directory, string path) =>
        Path.GetFullPath(Path.IsPathFullyQualified(path) ?
            path : Path.Combine(directory, path));

    private static async Task CopyFileAsync(string source, string destination,
        CancellationToken cancellationToken)
    {
        using var admission = await GlobalResourceManager.Shared.AcquireAsync(
            GlobalResourceManager.Priority.Normal, 1, 2, cancellationToken, "Archive media copy");
        cancellationToken = admission.Token;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await using (var input = new FileStream(source, FileMode.Open,
            FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous))
        await using (var output = new FileStream(destination, FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous))
        {
            await input.CopyToAsync(output, 1024 * 1024, cancellationToken);
            await output.FlushAsync(cancellationToken);
        }
        if (new FileInfo(source).Length != new FileInfo(destination).Length)
            throw new IOException("Copied source size mismatch.");
        // Detect same-size mutations or storage faults before publishing.
        await using var original = File.OpenRead(source);
        await using var copied = File.OpenRead(destination);
        var left = await SHA256.HashDataAsync(original, cancellationToken);
        var right = await SHA256.HashDataAsync(copied, cancellationToken);
        if (!left.AsSpan().SequenceEqual(right))
            throw new IOException("Copied source content failed SHA-256 verification.");
    }

    private static async Task TranscodeSegmentAsync(string source, string output,
        double from, double duration, bool video, bool audio, CancellationToken token)
    {
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-nostdin",
            "-i", source, "-ss", N(from), "-t", N(duration)
        };
        if (video) args.AddRange(new[] { "-map", "0:v:0", "-c:v", "ffv1", "-level", "3" });
        else args.Add("-vn");
        if (audio) args.AddRange(new[] { "-map", "0:a:0", "-c:a", "flac" });
        else args.Add("-an");
        args.AddRange(new[] { "-sn", "-dn", "-y", output });
        await RunFfmpegAsync(args, token);
    }

    private static async Task GenerateProxyAsync(string source, string output,
        CancellationToken token)
    {
        var args = new[]
        {
            "-hide_banner", "-loglevel", "error", "-nostdin",
            "-i", source, "-map", "0:v:0", "-an", "-sn", "-dn",
            "-vf", "fps=30,scale=960:540:force_original_aspect_ratio=decrease:force_divisible_by=2,setsar=1",
            "-c:v", "mpeg4", "-q:v", "5", "-g", "30", "-bf", "0",
            "-pix_fmt", "yuv420p", "-movflags", "+faststart", "-y", output
        };
        await RunFfmpegAsync(args, token);
    }

    private static async Task RunFfmpegAsync(IEnumerable<string> arguments,
        CancellationToken token)
    {
        var info = new ProcessStartInfo
        {
            FileName = FfmpegMediaService.FindTool("ffmpeg"),
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        await using var child = await ChildProcess.StartScheduledAsync(info, "FFmpeg for project consolidation", token,
            GlobalResourceManager.Priority.Normal, cpu: 2, disk: 2);
        token = child.ExecutionToken;
        var process = child.Process;
        await process.WaitForExitAsync(token);
        var errors = await child.Errors;
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new InvalidDataException("FFmpeg consolidation failed: " +
                errors[^Math.Min(errors.Length, 1000)..]);
    }
}
