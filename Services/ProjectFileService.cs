using System.Collections.Concurrent;
using System.Text.Json;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Versioned, human-readable project file. The document stores references to
/// media, not media bytes. Paths are relative to the project file whenever
/// possible so that a folder containing the project and media can be moved.
/// </summary>
internal static partial class ProjectFileService
{
    public const string Extension = ".crypticvideo";
    public const int CurrentVersion = 29;
    internal const long MaximumProjectBytes = 32L * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new CompactProjectMaskConverter() }
    };

    public static string UntitledAutosavePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CrypticVideo", "Autosave", "Untitled.crypticvideo.autosave");

    public static string AutosavePath(string? projectPath) =>
        projectPath is null ? UntitledAutosavePath : projectPath + ".autosave";

    public static ProjectFile Capture(EditorProject project, string outputPath, bool swapped,
        double leftWidth, double rightWidth,bool includeMasks=true)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(outputPath))!;
        return new ProjectFile
        {
            Version = CurrentVersion,
            ProjectName = project.ProjectName,
            ColourSettings = project.ColourSettings,
            PlayheadSeconds = project.PlayheadSeconds,
            ZoomPixelsPerSecond = project.ZoomPixelsPerSecond,
            AudioTracks = project.AudioTracks.ToList(),
            Tracks = project.Tracks.ToList(),
            MasterAudio = project.MasterAudio,
            LockedTracks = project.LockedTracks.ToArray(),
            Markers = project.Markers.ToList(),
            MediaInspectorSwapped = swapped,
            LeftDockWidth = Math.Clamp(leftWidth, 150, 5000),
            RightDockWidth = Math.Clamp(rightWidth, 150, 5000),
            MediaBins = project.MediaBins.ToList(),
            SmartCollections = project.SmartCollections.ToList(),
            Media = project.Media.Select(m => new MediaEntry
            {
                Id = m.Id,
                Path = MakePortablePath(directory, m.FilePath),
                OriginalPath = string.IsNullOrWhiteSpace(m.OriginalFilePath)
                    ? "" : MakePortablePath(directory, m.OriginalFilePath),
                ConformedPath = string.IsNullOrWhiteSpace(m.ConformedFilePath)
                    ? "" : MakePortablePath(directory, m.ConformedFilePath),
                DurationSeconds = m.DurationSeconds,
                HasVideo = m.HasVideo,
                HasAudio = m.HasAudio,
                Width = m.Width,
                Height = m.Height,
                FramesPerSecond = m.FramesPerSecond,
                NominalFramesPerSecond = m.NominalFramesPerSecond,
                VariableFrameCadence = m.VariableFrameCadence,
                VideoCodec = m.VideoCodec, AudioCodec = m.AudioCodec,
                PixelFormat = m.PixelFormat, AudioSampleRate = m.AudioSampleRate,
                AudioChannelLayout = m.AudioChannelLayout,
                AudioStreamCount = m.AudioStreamCount,
                AudioChannelCount = m.AudioChannelCount,
                RotationDegrees = m.RotationDegrees,
                SourceTimecode = m.SourceTimecode,
                InterchangeOffline = m.InterchangeOffline,
                InterchangeUnresolvedTimecode = m.InterchangeUnresolvedTimecode,
                InterchangeIdentity = m.InterchangeIdentity,
                SourceSettings = m.SourceSettings, Camera = m.Camera, SourceGeneration = m.SourceGeneration,
                ColourInfo = m.ColourInfo,
                BinId = m.BinId, Tags = m.Tags, Rating = m.Rating,
                Notes = m.Notes, ContentSha256 = m.ContentSha256,
                FingerprintSize = m.FingerprintSize,
                FingerprintWriteTicks = m.FingerprintWriteTicks
            }).ToList(),
            // The legacy top-level Clips field is retained for compatibility.
            // Version 5 stores the complete collection in Sequences instead.
            ActiveSequenceId = project.ActiveSequenceId,
            Sequences = project.Sequences.Select(seq => new SequenceEntry
            {
                Id = seq.Id, Name = seq.Name,
                PlayheadSeconds = seq.PlayheadSeconds,
                ZoomPixelsPerSecond = seq.ZoomPixelsPerSecond,
                Settings = seq.Settings,
                LockedTracks = seq.LockedTracks.ToArray(),
                Tracks = seq.Tracks.ToList(),
                Markers = seq.Markers.ToList(),
                AudioTracks = seq.AudioTracks.ToList(),
                MasterAudio = seq.MasterAudio,
                MulticamGroups = seq.MulticamGroups.ToList(),
                ReviewComments = seq.ReviewComments.ToList(),
                ReviewVersions = seq.ReviewVersions.ToList(),
                ReviewSignoffs = seq.ReviewSignoffs.ToList(),
                PrerenderRegions = ManualPrerenderRange.Normalize(seq.PrerenderRegions,
                    seq.DurationSeconds, seq.Settings.FrameRate).ToList(),
                Clips = seq.Clips.Select(clip => CaptureClip(clip, directory,includeMasks)).ToList()
            }).ToList()
        };
    }

    /// <summary>Validate the exact proposed document before publishing an
    /// interchange transaction. Both arguments are detached save snapshots.
    /// No file or live model is modified.</summary>
    internal static void ValidateInterchangeAdmission(ProjectFile current, ProjectFile imported,
        IReadOnlySet<string> addedMediaIds, IReadOnlySet<string> expandedMediaIds)
    {
        var byId = current.Media.ToDictionary(m => m.Id, StringComparer.Ordinal);
        foreach (var asset in imported.Media)
        {
            if (addedMediaIds.Contains(asset.Id))
                current.Media.Add(asset);
            else if (expandedMediaIds.Contains(asset.Id))
            {
                var old = byId[asset.Id];
                old.DurationSeconds = Math.Max(old.DurationSeconds, asset.DurationSeconds);
                old.HasVideo |= asset.HasVideo;
                old.HasAudio |= asset.HasAudio;
                old.AudioStreamCount = asset.AudioStreamCount;
                old.AudioChannelCount = asset.AudioChannelCount;
            }
        }
        current.Sequences.AddRange(imported.Sequences);
        current.ActiveSequenceId = imported.ActiveSequenceId;
        current.PlayheadSeconds = imported.PlayheadSeconds;
        current.ZoomPixelsPerSecond = imported.ZoomPixelsPerSecond;
        current.Tracks = imported.Tracks;
        current.AudioTracks = imported.AudioTracks;
        current.MasterAudio = imported.MasterAudio;
        current.LockedTracks = imported.LockedTracks;
        current.Markers = imported.Markers;
        Validate(current);
        using var counter = new BoundedProjectWriteStream(Stream.Null, MaximumProjectBytes);
        JsonSerializer.Serialize(counter, current, JsonOptions);
    }

    internal static void ValidateInterchangeCounts(int sequences, int media, long clips)
    {
        if (sequences > MaxSequences || media > MaxMedia || clips > MaxClips)
            throw new InvalidDataException($"Interchange would exceed the project limits ({MaxSequences} sequences, {MaxMedia} media files, {MaxClips} clips).");
    }

    // Exact serialized size of the rest of the document (no large
    // contour copies or full JSON buffer). A conservative mask admission
    // leaves room for paths/dock values that can differ at the next save.
    internal static long MeasureWithoutMasks(EditorProject project)
    {
        var document=Capture(project,UntitledAutosavePath,false,250,250,includeMasks:false);
        using var counter=new BoundedProjectWriteStream(Stream.Null,MaximumProjectBytes);
        JsonSerializer.Serialize(counter,document,JsonOptions);
        return counter.Length;
    }

    // Validate the prospective full project without mutating the live model.
    // Keep headroom for future edits, path changes and bounded source history.
    internal static void ValidateTranscriptChange(EditorProject project, MediaAsset asset, SourceMediaSettings next, string? outputPath)
    {
        if (next.Transcript is null) return; // clearing must remain possible
        using var transcriptSize = new BoundedProjectWriteStream(Stream.Null, 4L * 1024 * 1024);
        JsonSerializer.Serialize(transcriptSize, next.Transcript, JsonOptions);
        var document = Capture(project, outputPath ?? UntitledAutosavePath, false, 250, 250);
        document.Media.Single(m => m.Id == asset.Id).SourceSettings = next;
        using var counter = new BoundedProjectWriteStream(Stream.Null, MaximumProjectBytes - 1024 * 1024);
        JsonSerializer.Serialize(counter, document, JsonOptions);
    }

    internal static void ValidateTranscriptTimelineSize(EditorProject project)
    {
        var document = Capture(project, UntitledAutosavePath, false, 250, 250);
        using var counter = new BoundedProjectWriteStream(Stream.Null, MaximumProjectBytes - 1024 * 1024);
        JsonSerializer.Serialize(counter, document, JsonOptions);
    }

    private static ColorGrade? PortableGrade(ColorGrade? grade, string directory)
    {
        if (grade?.CubeLutPath is not { Length: > 0 } path) return grade;
        return grade with { CubeLutPath = MakePortablePath(directory, path) };
    }

    private static ColorGrade? AbsoluteGrade(ColorGrade? grade, string directory)
    {
        if (grade?.CubeLutPath is not { Length: > 0 } path) return grade;
        return grade with { CubeLutPath = Path.GetFullPath(
            Path.IsPathFullyQualified(path) ? path : Path.Combine(directory, path)) };
    }

    private static ClipEntry CaptureClip(TimelineClip c, string directory,bool includeMasks) => new()
    {
        Id = c.Id, Name = c.Name, MediaId = c.MediaId,
        SourceSequenceId = c.SourceSequenceId,
        LinkGroupId = c.LinkGroupId,
        MulticamGroupId = c.MulticamGroupId, MulticamAngleId = c.MulticamAngleId,
        TrackIndex = c.TrackIndex, Start = c.Start, Duration = c.Duration,
        SourceIn = c.SourceIn, IsAudio = c.IsAudio,
        IsAdjustmentLayer = c.IsAdjustmentLayer,
        AdjustmentStrength = c.AdjustmentStrength,
        SuppressEmbeddedAudio = c.SuppressEmbeddedAudio,
        DialogueCleanup = c.DialogueCleanup.DeepCopy(),
        CaptionWords = c.CaptionWords.ToList(),
        CaptionSpeaker = c.CaptionSpeaker, CaptionGroupId = c.CaptionGroupId,
        CaptionPreset = c.CaptionPreset,
        RotationDegrees = c.RotationDegrees, Zoom = c.Zoom,
        PositionX = c.PositionX, PositionY = c.PositionY, Fit = c.Fit,
        VolumeDb = c.VolumeDb, EffectPreset = c.EffectPreset,
        Stabilization = c.Stabilization, VideoKey = c.VideoKey,
        TimeRemap = c.TimeRemap.DeepCopy(),
        Opacity = c.Opacity, BlendMode = c.BlendMode, Grade = PortableGrade(c.Grade, directory),
        Masks = includeMasks?c.Masks.Select(mask => mask.DeepCopy()).ToList():new List<ClipMask>(),
        EffectStack = c.EffectStack.Select(effect => effect with
        {
            Grade = PortableGrade(effect.Grade, directory)
        }).ToList(),
        Vst3Effects = c.Vst3Effects.ToList(),
        VideoTransition = c.VideoTransition,
        VideoTransitionSoftness = c.VideoTransitionSoftness,
        VideoTransitionEasing = c.VideoTransitionEasing,
        VideoFadeIn = c.VideoFadeIn, VideoFadeOut = c.VideoFadeOut,
        AudioTransition = c.AudioTransition,
        AudioFadeIn = c.AudioFadeIn, AudioFadeOut = c.AudioFadeOut,
        Title = c.Title,
        Keyframes = c.Keyframes.Select(k => new KeyframeEntry
        {
            Property = k.Property, Time = k.Time, Value = k.Value, Easing = k.Easing,
            BezierOut = k.BezierOut, BezierIn = k.BezierIn,
            BezierTimeOut = k.BezierTimeOut, BezierTimeIn = k.BezierTimeIn
        }).ToList()
    };

    /// <summary>
    /// Size and write time of each project file this process saved, by full
    /// path. While a file still matches, it is known to be a complete, valid
    /// project, so rotating it into a backup need not read and check it again.
    /// </summary>
    private static readonly ConcurrentDictionary<string, (long Length, DateTime WrittenUtc)> Saved =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="path"/> is unchanged since this process saved it.</summary>
    internal static bool IsUnchangedSinceSaved(string path)
    {
        var target = Path.GetFullPath(path);
        if (!Saved.TryGetValue(target, out var saved)) return false;
        var info = new FileInfo(target);
        return info.Exists && info.Length == saved.Length && info.LastWriteTimeUtc == saved.WrittenUtc;
    }

    /// <summary>
    /// Write a captured project to disk. <see cref="Capture"/> copies the
    /// editor's state into records the editor never changes, so the slow part
    /// (serialising, writing and flushing, rotating backups) runs on a worker
    /// thread and the editor stays responsive while a large project saves.
    /// </summary>
    public static Task SaveAsync(ProjectFile project, string path,
        CancellationToken token = default) =>
        Task.Run(() => WriteAsync(project, path, token, null), token);

    // Per-operation checkpoints used only by the reliability harness. No
    // mutable global hooks or change to normal editor call sites.
    internal enum SaveStage { FirstWrite, BeforeFlush, BeforeRecovery, RecoveryCopied, BeforeCommit }
    internal static Task SaveWithCheckpointsAsync(ProjectFile project, string path,
        Action<SaveStage> checkpoint, CancellationToken token) =>
        Task.Run(() => WriteAsync(project, path, token, checkpoint), token);

    private static async Task WriteAsync(ProjectFile project, string path, CancellationToken token,
        Action<SaveStage>? checkpoint)
    {
        void Reach(SaveStage stage)
        {
            checkpoint?.Invoke(stage);
            token.ThrowIfCancellationRequested();
        }
        var target = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);

        // Same-directory temporary file + atomic replace. An interrupted
        // serialization cannot truncate the user's previous project file.
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            // Stream UTF-8 directly to the bounded staging file. Do not
            // allocate a complete JSON string or byte array before the limit.
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 64 * 1024, FileOptions.Asynchronous))
            {
                using var bounded = new BoundedProjectWriteStream(file, MaximumProjectBytes,
                    checkpoint is null ? null : () => Reach(SaveStage.FirstWrite));
                await JsonSerializer.SerializeAsync(bounded, project, JsonOptions, token);
                Reach(SaveStage.BeforeFlush);
                await bounded.FlushAsync(token);
                file.Flush(flushToDisk: true);
            }
            Reach(SaveStage.BeforeRecovery);
            // Rotate only fully readable project snapshots. A failed save
            // never changes the previous target, nor its recovery versions.
            try
            {
                await RecoveryJournal.SnapshotPreviousAsync(target, token,
                    checkpoint is null ? null : () => Reach(SaveStage.RecoveryCopied));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // An inaccessible backup folder must never prevent the
                // primary atomic project save.
                DiagnosticsLog.Write("Could not rotate project recovery copies", ex);
            }
            Reach(SaveStage.BeforeCommit);
            File.Move(temporary, target, overwrite: true);
            var written = new FileInfo(target);
            Saved[target] = (written.Length, written.LastWriteTimeUtc);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public static async Task<ProjectFile> ReadAsync(string path, CancellationToken token = default)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("The project file was not found.", path);
        if (info.Length > MaximumProjectBytes)
            throw new InvalidDataException("Project file is unexpectedly large (maximum 32 MB).");

        var json = await File.ReadAllTextAsync(path, token);
        ProjectFile data;
        try
        {
            data = JsonSerializer.Deserialize<ProjectFile>(json, JsonOptions)
                ?? throw new InvalidDataException("Empty project document.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("This file is not a valid CrypticVideo project.", ex);
        }
        CheckVersion(data.Version);
        Repair(data);
        MigrateLegacyMaskFeather(data);
        Validate(data);
        return data;
    }

    internal static void MigrateLegacyMaskFeather(ProjectFile data)
    {
        if(data.Version>=24)return;
        IEnumerable<ClipEntry> clips=data.Version>=5?data.Sequences.SelectMany(s=>s.Clips):data.Clips;
        foreach(var clip in clips)
        {
            for(var i=0;i<clip.Masks.Count;i++)
            {
                var m=clip.Masks[i];
                // Draft PR5 projects may already have advanced contours.
                if(m.Shape==ClipMaskShape.Polygon && m.Application!=MaskApplication.CornerPin &&
                    !m.HasVariableFeather && m.MotionBlurSeconds==0 &&
                    m.TrackingMode==MaskTrackingMode.Translation && m.CombineMode==MaskCombineMode.Add &&
                    !(m.PolygonVertices?.Any(v=>v.HasHandles)??false) &&
                    !(m.PolygonKeys?.Any(k=>k.Generated || k.Vertices.Any(v=>v.HasHandles))??false))
                    clip.Masks[i]=m with { FeatherMode=MaskFeatherMode.LegacyBox };
            }
        }
    }

    public static EditorProject ToModel(ProjectFile data, string projectPath)
    {
        Validate(data);
        MigrateLegacyMaskFeather(data);
        var directory = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        var result = new EditorProject
        {
            ProjectName = data.ProjectName,
            ColourSettings = data.ColourSettings ?? new ColourManagementSettings(),
            PlayheadSeconds = data.PlayheadSeconds,
            ZoomPixelsPerSecond = data.ZoomPixelsPerSecond,
            AudioTracks = (data.AudioTracks ?? Enumerable.Range(0, 5)
                .Select(_ => new AudioTrackSettings()).ToList()).ToArray(),
            MasterAudio = data.MasterAudio ?? new MasterAudioSettings(),
            LockedTracks = (data.LockedTracks ?? new bool[5]).ToArray()
        };

        if (data.Version >= 10)
            result.ActiveSequence.Tracks = data.Tracks.ToList();
        result.Markers.AddRange(data.Markers ?? new List<TimelineMarker>());

        foreach (var item in data.Media)
            result.Media.Add(new MediaAsset
            {
                Id = item.Id,
                FilePath = Path.GetFullPath(Path.IsPathFullyQualified(item.Path)
                    ? item.Path : Path.Combine(directory, item.Path)),
                OriginalFilePath = string.IsNullOrWhiteSpace(item.OriginalPath)
                    ? "" : Path.GetFullPath(Path.IsPathFullyQualified(item.OriginalPath)
                        ? item.OriginalPath : Path.Combine(directory, item.OriginalPath)),
                ConformedFilePath = string.IsNullOrWhiteSpace(item.ConformedPath)
                    ? "" : Path.GetFullPath(Path.IsPathFullyQualified(item.ConformedPath)
                        ? item.ConformedPath : Path.Combine(directory, item.ConformedPath)),
                DurationSeconds = item.DurationSeconds,
                HasVideo = item.HasVideo,
                HasAudio = item.HasAudio,
                Width = item.Width,
                Height = item.Height,
                FramesPerSecond = item.FramesPerSecond,
                NominalFramesPerSecond = item.NominalFramesPerSecond,
                VariableFrameCadence = item.VariableFrameCadence,
                VideoCodec = item.VideoCodec ?? "", AudioCodec = item.AudioCodec ?? "",
                PixelFormat = item.PixelFormat ?? "",
                AudioSampleRate = item.AudioSampleRate,
                AudioChannelLayout = item.AudioChannelLayout ?? "",
                AudioStreamCount = item.AudioStreamCount,
                AudioChannelCount = item.AudioChannelCount,
                RotationDegrees = item.RotationDegrees,
                SourceTimecode = item.SourceTimecode ?? "",
                InterchangeOffline = item.InterchangeOffline,
                InterchangeUnresolvedTimecode = item.InterchangeOffline && item.InterchangeUnresolvedTimecode,
                InterchangeIdentity = item.InterchangeIdentity ?? "",
                SourceSettings = item.SourceSettings ?? new(), Camera = item.Camera ?? new(),
                SourceGeneration = item.SourceGeneration ?? "",
                ColourInfo = item.ColourInfo ?? new MediaColourInfo(),
                BinId = item.BinId ?? "", Tags = item.Tags ?? "",
                Rating = item.Rating, Notes = item.Notes ?? "",
                ContentSha256 = item.ContentSha256 ?? "",
                FingerprintSize = item.FingerprintSize,
                FingerprintWriteTicks = item.FingerprintWriteTicks
            });
        if (data.Version >= 14)
        {
            result.MediaBins.AddRange(data.MediaBins);
            result.SmartCollections.AddRange(data.SmartCollections);
        }

        if (data.Version >= 5)
        {
            // Restore all timelines before selecting one, including inactive
            // sequences. Legacy projects retain their single timeline.
            result.Sequences.Clear();
            foreach (var entry in data.Sequences)
            {
                var seq = new EditorSequence
                {
                    Id = entry.Id, Name = entry.Name,
                    PlayheadSeconds = entry.PlayheadSeconds,
                    ZoomPixelsPerSecond = entry.ZoomPixelsPerSecond,
                    // Every project before v21 used a fixed 1920x1080 30 fps canvas.
                    Settings = data.Version >= 21 && entry.Settings is not null
                        ? entry.Settings : SequenceSettings.Default,
                    LockedTracks = entry.LockedTracks.ToArray(),
                    AudioTracks = entry.AudioTracks.ToArray(),
                    Tracks = data.Version >= 10
                        ? entry.Tracks.ToList() : TimelineTrack.Defaults(),
                    MasterAudio = entry.MasterAudio
                };
                seq.Markers.AddRange(entry.Markers);
                if (data.Version >= 19)
                {
                    seq.ReviewComments.AddRange(entry.ReviewComments);
                    seq.ReviewVersions.AddRange(entry.ReviewVersions);
                    seq.ReviewSignoffs.AddRange(entry.ReviewSignoffs);
                }
                if (data.Version >= 12)
                    seq.MulticamGroups.AddRange(entry.MulticamGroups);
                foreach (var clip in entry.Clips)
                    seq.Clips.Add(RestoreClip(clip, directory));
                seq.PrerenderRegions.AddRange(ManualPrerenderRange.Normalize(entry.PrerenderRegions,
                    seq.DurationSeconds, seq.Settings.FrameRate));
                result.Sequences.Add(seq);
            }
            result.SelectSequence(data.ActiveSequenceId);
        }
        else
        {
            foreach (var item in data.Clips)
                result.Clips.Add(RestoreClip(item, directory));
        }

        return result;
    }

    private static TimelineClip RestoreClip(ClipEntry item, string directory)
    {
        var clip = new TimelineClip
        {
            Id = item.Id, Name = item.Name, MediaId = item.MediaId,
            SourceSequenceId = item.SourceSequenceId,
            LinkGroupId = item.LinkGroupId ?? "",
            MulticamGroupId = item.MulticamGroupId ?? "",
            MulticamAngleId = item.MulticamAngleId ?? "",
            TrackIndex = item.TrackIndex,
            Start = item.Start, Duration = item.Duration, SourceIn = item.SourceIn,
            IsAudio = item.IsAudio,
            IsAdjustmentLayer = item.IsAdjustmentLayer,
            AdjustmentStrength = item.AdjustmentStrength,
            SuppressEmbeddedAudio = item.SuppressEmbeddedAudio,
            DialogueCleanup = item.DialogueCleanup?.DeepCopy() ?? new(),
            CaptionSpeaker = item.CaptionSpeaker ?? "",
            CaptionGroupId = item.CaptionGroupId ?? "",
            CaptionPreset = item.CaptionPreset,
            RotationDegrees = item.RotationDegrees,
            Zoom = item.Zoom, PositionX = item.PositionX, PositionY = item.PositionY,
            Fit = item.Fit,
            VolumeDb = item.VolumeDb, EffectPreset = item.EffectPreset,
            Opacity = item.Opacity, BlendMode = item.BlendMode,
            Grade = AbsoluteGrade(item.Grade, directory) ?? new ColorGrade(),
            Stabilization = item.Stabilization ?? new VideoStabilizationSettings(),
            VideoKey = item.VideoKey ?? new VideoKeySettings(),
            TimeRemap = (item.TimeRemap ?? new ClipTimeRemap()).DeepCopy(),
            VideoTransition = item.VideoTransition,
            VideoTransitionSoftness = item.VideoTransitionSoftness,
            VideoTransitionEasing = item.VideoTransitionEasing,
            VideoFadeIn = item.VideoFadeIn, VideoFadeOut = item.VideoFadeOut,
            AudioTransition = item.AudioTransition,
            AudioFadeIn = item.AudioFadeIn, AudioFadeOut = item.AudioFadeOut,
            Title = item.Title
        };
        clip.CaptionWords.AddRange(item.CaptionWords ?? new List<CaptionWordTiming>());
        clip.Keyframes.AddRange((item.Keyframes ?? new()).Select(k =>
            new ClipKeyframe(k.Property, k.Time, k.Value, k.Easing)
            { BezierOut = k.BezierOut, BezierIn = k.BezierIn,
              BezierTimeOut = k.BezierTimeOut, BezierTimeIn = k.BezierTimeIn }));
        clip.Masks.AddRange(item.Masks ?? new List<ClipMask>());
        clip.EffectStack.AddRange((item.EffectStack ?? new List<StackEffect>()).Select(
            effect => effect with { Grade = AbsoluteGrade(effect.Grade, directory) }));
        clip.Vst3Effects.AddRange(item.Vst3Effects ?? new List<Vst3EffectInstance>());
        return clip;
    }

    private static string MakePortablePath(string projectDirectory, string mediaPath)
    {
        var absolute = Path.GetFullPath(mediaPath);
        var relative = Path.GetRelativePath(projectDirectory, absolute);
        // On Windows, files from another volume must retain absolute paths.
        return Path.IsPathFullyQualified(relative) ? absolute : relative;
    }
}

internal sealed class ProjectFile
{
    /// <summary>
    /// What <see cref="ProjectFileService.ReadAsync"/> had to fix or leave out
    /// to open this file, one sentence each. Empty for an undamaged project.
    /// The file on disk is unchanged until the project is saved.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> LoadRepairs { get; } = new();

    public int Version { get; set; }
    public string ProjectName { get; set; } = "Untitled Project";
    public ColourManagementSettings? ColourSettings { get; set; } = new();
    public double PlayheadSeconds { get; set; }
    public double ZoomPixelsPerSecond { get; set; } = 24;
    public bool MediaInspectorSwapped { get; set; }
    public double LeftDockWidth { get; set; } = 310;
    public double RightDockWidth { get; set; } = 290;
    public List<AudioTrackSettings> AudioTracks { get; set; } =
        Enumerable.Range(0, 5).Select(_ => new AudioTrackSettings()).ToList();
    public List<TimelineTrack> Tracks { get; set; } = TimelineTrack.Defaults();
    public MasterAudioSettings MasterAudio { get; set; } = new();
    public bool[] LockedTracks { get; set; } = new bool[5];
    public List<TimelineMarker> Markers { get; set; } = new();
    public List<MediaEntry> Media { get; set; } = new();
    public List<MediaBin> MediaBins { get; set; } = new();
    public List<MediaSmartCollection> SmartCollections { get; set; } = new();
    public List<ClipEntry> Clips { get; set; } = new();
    public string ActiveSequenceId { get; set; } = "";
    public List<SequenceEntry> Sequences { get; set; } = new();
}

internal sealed class SequenceEntry
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public double PlayheadSeconds { get; set; }
    public double ZoomPixelsPerSecond { get; set; } = 24;
    public SequenceSettings? Settings { get; set; }
    public bool[] LockedTracks { get; set; } = new bool[5];
    public List<TimelineTrack> Tracks { get; set; } = TimelineTrack.Defaults();
    public List<TimelineMarker> Markers { get; set; } = new();
    public List<AudioTrackSettings> AudioTracks { get; set; } =
        Enumerable.Range(0, 5).Select(_ => new AudioTrackSettings()).ToList();
    public MasterAudioSettings MasterAudio { get; set; } = new();
    public List<ClipEntry> Clips { get; set; } = new();
    public List<MulticamGroup> MulticamGroups { get; set; } = new();
    public List<ReviewComment> ReviewComments { get; set; } = new();
    public List<ReviewVersion> ReviewVersions { get; set; } = new();
    public List<ReviewSignoff> ReviewSignoffs { get; set; } = new();
    public List<ManualPrerenderRange>? PrerenderRegions { get; set; } = new();
}

internal sealed class MediaEntry
{
    public string Id { get; set; } = "";
    public string Path { get; set; } = "";
    public string OriginalPath { get; set; } = "";
    public string ConformedPath { get; set; } = "";
    public double DurationSeconds { get; set; }
    public bool HasVideo { get; set; }
    public bool HasAudio { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double FramesPerSecond { get; set; }
    public double NominalFramesPerSecond { get; set; }
    public bool? VariableFrameCadence { get; set; }
    public string VideoCodec { get; set; } = "";
    public string AudioCodec { get; set; } = "";
    public string PixelFormat { get; set; } = "";
    public int AudioSampleRate { get; set; }
    public string AudioChannelLayout { get; set; } = "";
    public int? AudioStreamCount { get; set; }
    public int? AudioChannelCount { get; set; }
    public int RotationDegrees { get; set; }
    public string SourceTimecode { get; set; } = "";
    public bool InterchangeOffline { get; set; }
    public bool InterchangeUnresolvedTimecode { get; set; }
    public string InterchangeIdentity { get; set; } = "";
    public SourceMediaSettings? SourceSettings { get; set; } = new();
    public string? SourceGeneration { get; set; } = "";
    public CameraMetadata? Camera { get; set; } = new();
    public MediaColourInfo? ColourInfo { get; set; } = new();
    public string BinId { get; set; } = "";
    public string Tags { get; set; } = "";
    public int Rating { get; set; }
    public string Notes { get; set; } = "";
    public string ContentSha256 { get; set; } = "";
    public long FingerprintSize { get; set; }
    public long FingerprintWriteTicks { get; set; }
}

internal sealed class ClipEntry
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string MediaId { get; set; } = "";
    public string? SourceSequenceId { get; set; }
    public string LinkGroupId { get; set; } = "";
    public string MulticamGroupId { get; set; } = "";
    public string MulticamAngleId { get; set; } = "";
    public int TrackIndex { get; set; }
    public double Start { get; set; }
    public double Duration { get; set; }
    public double SourceIn { get; set; }
    public bool IsAudio { get; set; }
    public bool IsAdjustmentLayer { get; set; }
    public double AdjustmentStrength { get; set; } = 1;
    public bool SuppressEmbeddedAudio { get; set; }
    public DialogueCleanupSettings? DialogueCleanup { get; set; }
    public List<CaptionWordTiming> CaptionWords { get; set; } = new();
    public string CaptionSpeaker { get; set; } = "";
    public string CaptionGroupId { get; set; } = "";
    public int CaptionPreset { get; set; }
    public double RotationDegrees { get; set; }
    public double Zoom { get; set; } = 1;
    /// <summary>v21+. Absent in older files, which always fitted.</summary>
    public CanvasFit Fit { get; set; }
    public double PositionX { get; set; }
    public double PositionY { get; set; }
    public double VolumeDb { get; set; }
    public ClipEffectPreset EffectPreset { get; set; }
    public VideoStabilizationSettings? Stabilization { get; set; } = new();
    public VideoKeySettings? VideoKey { get; set; } = new();
    public ClipTimeRemap? TimeRemap { get; set; } = new();
    public double Opacity { get; set; } = 1;
    /// <summary>Format 22. Missing in older files, which means Normal.</summary>
    public ClipBlendMode BlendMode { get; set; }
    public ColorGrade? Grade { get; set; }
    public List<StackEffect> EffectStack { get; set; } = new();
    public List<Vst3EffectInstance> Vst3Effects { get; set; } = new();
    public List<ClipMask> Masks { get; set; } = new();
    public VideoTransitionKind VideoTransition { get; set; }
    public double VideoTransitionSoftness { get; set; }
    public KeyframeEasing VideoTransitionEasing { get; set; } =
        KeyframeEasing.Linear;
    public double VideoFadeIn { get; set; }
    public double VideoFadeOut { get; set; }
    public AudioTransitionKind AudioTransition { get; set; }
    public double AudioFadeIn { get; set; }
    public double AudioFadeOut { get; set; }
    public TitleGraphic? Title { get; set; }
    public List<KeyframeEntry> Keyframes { get; set; } = new();
}

internal sealed class KeyframeEntry
{
    public ClipKeyframeProperty Property { get; set; }
    public double Time { get; set; }
    public double Value { get; set; }
    public KeyframeEasing Easing { get; set; } = KeyframeEasing.Linear;
    public double BezierOut { get; set; }
    public double BezierIn { get; set; }
    public double BezierTimeOut { get; set; } = 1.0 / 3;
    public double BezierTimeIn { get; set; } = 2.0 / 3;
}
