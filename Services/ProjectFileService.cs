using System.Text.Json;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Versioned, human-readable project file. The document stores references to
/// media, not media bytes. Paths are relative to the project file whenever
/// possible so that a folder containing the project and media can be moved.
/// </summary>
internal static class ProjectFileService
{
    public const string Extension = ".crypticvideo";
    public const int CurrentVersion = 21;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static string UntitledAutosavePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CrypticVideo", "Autosave", "Untitled.crypticvideo.autosave");

    public static string AutosavePath(string? projectPath) =>
        projectPath is null ? UntitledAutosavePath : projectPath + ".autosave";

    public static ProjectFile Capture(EditorProject project, string outputPath, bool swapped,
        double leftWidth, double rightWidth)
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
                VideoCodec = m.VideoCodec, AudioCodec = m.AudioCodec,
                PixelFormat = m.PixelFormat, AudioSampleRate = m.AudioSampleRate,
                AudioChannelLayout = m.AudioChannelLayout,
                RotationDegrees = m.RotationDegrees,
                SourceTimecode = m.SourceTimecode,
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
                Clips = seq.Clips.Select(clip => CaptureClip(clip, directory)).ToList()
            }).ToList()
        };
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

    private static ClipEntry CaptureClip(TimelineClip c, string directory) => new()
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
        Opacity = c.Opacity, Grade = PortableGrade(c.Grade, directory),
        Masks = c.Masks.Select(mask => mask.DeepCopy()).ToList(),
        EffectStack = c.EffectStack.Select(effect => effect with
        {
            Grade = PortableGrade(effect.Grade, directory)
        }).ToList(),
        VideoTransition = c.VideoTransition,
        VideoTransitionSoftness = c.VideoTransitionSoftness,
        VideoTransitionEasing = c.VideoTransitionEasing,
        VideoFadeIn = c.VideoFadeIn, VideoFadeOut = c.VideoFadeOut,
        AudioTransition = c.AudioTransition,
        AudioFadeIn = c.AudioFadeIn, AudioFadeOut = c.AudioFadeOut,
        Title = c.Title,
        Keyframes = c.Keyframes.Select(k => new KeyframeEntry
        {
            Property = k.Property, Time = k.Time, Value = k.Value, Easing = k.Easing
        }).ToList()
    };

    public static async Task SaveAsync(ProjectFile project, string path,
        CancellationToken token = default)
    {
        var target = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);

        // Same-directory temporary file + atomic replace. An interrupted
        // serialization cannot truncate the user's previous project file.
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var json = JsonSerializer.Serialize(project, JsonOptions);
            await AtomicFile.WriteFlushedAsync(temporary, json, token);
            token.ThrowIfCancellationRequested();
            // Rotate only fully readable project snapshots. A failed save
            // never changes the previous target, nor its recovery versions.
            try
            {
                await RecoveryJournal.SnapshotPreviousAsync(target, token);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // An inaccessible backup folder must never prevent the
                // primary atomic project save.
                DiagnosticsLog.Write("Could not rotate project recovery copies", ex);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: true);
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
        if (info.Length > 32 * 1024 * 1024)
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
        Validate(data);
        return data;
    }

    public static EditorProject ToModel(ProjectFile data, string projectPath)
    {
        Validate(data);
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
                VideoCodec = item.VideoCodec ?? "", AudioCodec = item.AudioCodec ?? "",
                PixelFormat = item.PixelFormat ?? "",
                AudioSampleRate = item.AudioSampleRate,
                AudioChannelLayout = item.AudioChannelLayout ?? "",
                RotationDegrees = item.RotationDegrees,
                SourceTimecode = item.SourceTimecode ?? "",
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
            Opacity = item.Opacity, Grade = AbsoluteGrade(item.Grade, directory) ?? new ColorGrade(),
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
            new ClipKeyframe(k.Property, k.Time, k.Value, k.Easing)));
        clip.Masks.AddRange(item.Masks ?? new List<ClipMask>());
        clip.EffectStack.AddRange((item.EffectStack ?? new List<StackEffect>()).Select(
            effect => effect with { Grade = AbsoluteGrade(effect.Grade, directory) }));
        return clip;
    }

    private static string MakePortablePath(string projectDirectory, string mediaPath)
    {
        var absolute = Path.GetFullPath(mediaPath);
        var relative = Path.GetRelativePath(projectDirectory, absolute);
        // On Windows, files from another volume must retain absolute paths.
        return Path.IsPathFullyQualified(relative) ? absolute : relative;
    }

    private static void Validate(ProjectFile data)
    {
        if (data.Version is not (1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 16 or 17 or 18 or 19 or 20 or CurrentVersion))
            throw new InvalidDataException($"Unsupported project version {data.Version}; expected 1–{CurrentVersion}.");
        if (data.Media is null || data.Clips is null)
            throw new InvalidDataException("Project media or timeline data is missing.");
        var sequenceFiles = data.Version >= 5 ? data.Sequences : new List<SequenceEntry>();
        if (sequenceFiles is null)
            throw new InvalidDataException("Project sequences are missing.");
        if (data.Version >= 5)
        {
            if (sequenceFiles.Count is < 1 or > 128 ||
                string.IsNullOrEmpty(data.ActiveSequenceId) ||
                sequenceFiles.Any(seq => seq is null ||
                    string.IsNullOrWhiteSpace(seq.Id) || seq.Id.Length > 128 ||
                    string.IsNullOrWhiteSpace(seq.Name) || seq.Name.Length > 128 ||
                    seq.Clips is null || seq.Clips.Count > 100000 ||
                    (data.Version >= 12 &&
                        (seq.MulticamGroups is null || seq.MulticamGroups.Count > 32 ||
                         seq.MulticamGroups.Any(g => g is null) ||
                         seq.MulticamGroups.Select(g => g.Id).Distinct(
                             StringComparer.Ordinal).Count() != seq.MulticamGroups.Count)) ||
                    !ValidNonnegative(seq.PlayheadSeconds) ||
                    !TimelineZoom.IsValid(seq.ZoomPixelsPerSecond) ||
                    (data.Version >= 21 && !SequenceSettings.IsValid(seq.Settings)) ||
                    seq.LockedTracks is null || seq.AudioTracks is null ||
                    (data.Version < 10
                        ? seq.LockedTracks.Length != 5 || seq.AudioTracks.Count != 5
                        : !ValidTracks(seq.Tracks) ||
                          seq.LockedTracks.Length != seq.Tracks.Count ||
                          seq.AudioTracks.Count != seq.Tracks.Count) ||
                    seq.AudioTracks.Any(a => !ValidAudioStrip(a)) ||
                    !ValidMasterBus(seq.MasterAudio) ||
                    seq.Markers is null || seq.Markers.Count > 10000 ||
                    seq.Markers.Any(m => m is null ||
                        string.IsNullOrWhiteSpace(m.Id) || m.Id.Length > 128 ||
                        string.IsNullOrWhiteSpace(m.Name) || m.Name.Length > 128 ||
                        !ValidNonnegative(m.Time) || m.Time > 24 * 3600) ||
                    seq.Markers.Select(m => m.Id).Distinct(StringComparer.Ordinal)
                        .Count() != seq.Markers.Count ||
                    (data.Version >= 19 && !ReviewRules.ValidCollection(
                        seq.ReviewComments, seq.ReviewVersions, seq.ReviewSignoffs))) ||
                sequenceFiles.Select(seq => seq.Id).Distinct(StringComparer.Ordinal).Count() != sequenceFiles.Count ||
                !sequenceFiles.Any(seq => seq.Id == data.ActiveSequenceId))
                throw new InvalidDataException("Invalid project sequence definitions.");
        }
        var allClips = data.Version >= 5
            ? sequenceFiles.SelectMany(seq => seq.Clips).ToArray()
            : data.Clips.ToArray();
        if (data.Media.Count > 20000 || allClips.Length > 100000)
            throw new InvalidDataException("The project exceeds supported media or clip limits.");
        if (string.IsNullOrWhiteSpace(data.ProjectName) || data.ProjectName.Length > 512)
            throw new InvalidDataException("Invalid project name.");
        if (!ColourManagementSettings.IsValid(data.ColourSettings))
            throw new InvalidDataException("Invalid HDR or colour management settings.");
        if (!ValidNonnegative(data.PlayheadSeconds) ||
            !TimelineZoom.IsValid(data.ZoomPixelsPerSecond))
            throw new InvalidDataException("Invalid project playhead or timeline zoom.");
        if (!double.IsFinite(data.LeftDockWidth) || !double.IsFinite(data.RightDockWidth) ||
            data.LeftDockWidth < 150 || data.RightDockWidth < 150 ||
            data.LeftDockWidth > 5000 || data.RightDockWidth > 5000)
            throw new InvalidDataException("Invalid saved workspace width.");

        if (data.AudioTracks is null ||
            (data.Version < 10 ? data.AudioTracks.Count != 5 :
                !ValidTracks(data.Tracks) || data.AudioTracks.Count != data.Tracks.Count) ||
            data.AudioTracks.Any(strip => !ValidAudioStrip(strip)) ||
            !ValidMasterBus(data.MasterAudio))
            throw new InvalidDataException("Invalid audio mixer settings.");

        if (data.LockedTracks is null ||
            (data.Version < 10 ? data.LockedTracks.Length != 5 :
                data.LockedTracks.Length != data.Tracks.Count) ||
            data.Markers is null || data.Markers.Count > 10000 ||
            data.Markers.Any(marker => marker is null ||
                string.IsNullOrWhiteSpace(marker.Id) || marker.Id.Length > 128 ||
                string.IsNullOrWhiteSpace(marker.Name) || marker.Name.Length > 128 ||
                !ValidNonnegative(marker.Time) || marker.Time > 24 * 3600) ||
            data.Markers.Select(m => m.Id).Distinct(StringComparer.Ordinal).Count() !=
                data.Markers.Count)
            throw new InvalidDataException("Invalid timeline markers or track locks.");

        if (data.Version >= 14 &&
            !MediaOrganization.IsValid(data.MediaBins, data.SmartCollections))
            throw new InvalidDataException("Invalid media bins or saved smart collections.");
        var folderIds = new HashSet<string>(
            (data.MediaBins ?? new List<MediaBin>()).Select(bin => bin.Id),
            StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in data.Media)
        {
            if (string.IsNullOrWhiteSpace(item.Id) || !ids.Add(item.Id) ||
                string.IsNullOrWhiteSpace(item.Path) ||
                (item.OriginalPath?.Length ?? 0) > 4096 ||
                (item.ConformedPath?.Length ?? 0) > 4096 ||
                !ValidPositive(item.DurationSeconds) ||
                (!item.HasAudio && !item.HasVideo) ||
                item.Width < 0 || item.Height < 0 ||
                !ValidNonnegative(item.FramesPerSecond) ||
                !ValidNonnegative(item.NominalFramesPerSecond) ||
                item.AudioSampleRate is < 0 or > 768000 ||
                Math.Abs(item.RotationDegrees) > 3600 ||
                (item.VideoCodec?.Length ?? 0) > 128 ||
                (item.AudioCodec?.Length ?? 0) > 128 ||
                (item.PixelFormat?.Length ?? 0) > 128 ||
                (item.AudioChannelLayout?.Length ?? 0) > 128 ||
                (item.SourceTimecode?.Length ?? 0) > 128 ||
                !MediaColourInfo.IsValid(item.ColourInfo) ||
                !MediaOrganization.IsValidAsset(item.BinId, item.Tags, item.Rating,
                    item.Notes, item.ContentSha256, item.FingerprintSize,
                    item.FingerprintWriteTicks, folderIds))
                throw new InvalidDataException("Invalid or duplicated imported media entry.");
        }

        var mediaById = data.Media.ToDictionary(item => item.Id, StringComparer.Ordinal);
        if (data.Version >= 12)
            foreach (var sequence in sequenceFiles)
                foreach (var group in sequence.MulticamGroups)
                    if (!ValidMulticamGroup(group, mediaById))
                        throw new InvalidDataException(
                            "Invalid multicam group or missing camera/audio source.");
        var clipIds = new HashSet<string>(StringComparer.Ordinal);
        var trackOwners = new Dictionary<ClipEntry, List<TimelineTrack>>(
            ReferenceEqualityComparer.Instance);
        var multicamOwners = new Dictionary<ClipEntry, IReadOnlyList<MulticamGroup>>(
            ReferenceEqualityComparer.Instance);
        if (data.Version >= 10)
            foreach (var seq in sequenceFiles)
                foreach (var entry in seq.Clips)
                    trackOwners[entry] = seq.Tracks;
        if (data.Version >= 12)
            foreach (var seq in sequenceFiles)
                foreach (var entry in seq.Clips)
                    multicamOwners[entry] = seq.MulticamGroups;
        var sequenceIds = sequenceFiles.Select(seq => seq.Id)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var clip in allClips)
        {
            var definitions = data.Version >= 10
                ? trackOwners.GetValueOrDefault(clip, data.Tracks) : null;
            var groups = multicamOwners.GetValueOrDefault(clip);
            var group = groups?.FirstOrDefault(g => g.Id == clip.MulticamGroupId);
            var angle = group?.FindAngle(clip.MulticamAngleId ?? string.Empty);
            var validMulticam = string.IsNullOrEmpty(clip.MulticamGroupId)
                ? string.IsNullOrEmpty(clip.MulticamAngleId)
                : group is not null && angle is not null &&
                  !clip.IsAudio && string.IsNullOrEmpty(clip.SourceSequenceId) &&
                  clip.Title is null && clip.MediaId == angle.MediaId &&
                  clip.SourceIn + .025 >= angle.OffsetSeconds &&
                  mediaById.TryGetValue(clip.MediaId, out var angleMedia) &&
                  clip.SourceIn + clip.Duration <= angleMedia.DurationSeconds + .05;
            var validTrack = definitions is null ?
                clip.TrackIndex is >= 0 and <= 4 :
                clip.TrackIndex >= 0 && clip.TrackIndex < definitions.Count &&
                (definitions[clip.TrackIndex].Kind == TimelineTrackKind.Audio) == clip.IsAudio;
            if (string.IsNullOrWhiteSpace(clip.Id) || !clipIds.Add(clip.Id) ||
                string.IsNullOrWhiteSpace(clip.Name) ||
                !validTrack || !validMulticam ||
                (clip.MulticamGroupId?.Length ?? 0) > 128 ||
                (clip.MulticamAngleId?.Length ?? 0) > 128 ||
                !ValidNonnegative(clip.Start) || !ValidPositive(clip.Duration) ||
                !ValidNonnegative(clip.SourceIn) ||
                !double.IsFinite(clip.AdjustmentStrength) ||
                clip.AdjustmentStrength is < 0 or > 1 ||
                (clip.IsAdjustmentLayer &&
                    (clip.IsAudio || !string.IsNullOrEmpty(clip.MediaId) ||
                     clip.Title is not null ||
                     !string.IsNullOrEmpty(clip.SourceSequenceId) ||
                     !string.IsNullOrEmpty(clip.MulticamGroupId) ||
                     clip.TimeRemap is { Enabled: true } ||
                     clip.Stabilization is { Enabled: true } ||
                     clip.VideoKey is { Mode: not VideoKeyMode.Off } ||
                     clip.RotationDegrees != 0 || clip.Zoom != 1 ||
                     clip.PositionX != 0 || clip.PositionY != 0 ||
                     clip.VolumeDb != 0 ||
                     clip.AudioTransition != AudioTransitionKind.None ||
                     clip.AudioFadeIn != 0 || clip.AudioFadeOut != 0)) ||
                (!clip.IsAdjustmentLayer && clip.AdjustmentStrength != 1) ||
                !double.IsFinite(clip.RotationDegrees) || Math.Abs(clip.RotationDegrees) > 180 ||
                !double.IsFinite(clip.Zoom) || clip.Zoom < 0.25 || clip.Zoom > 4 ||
                !Enum.IsDefined(clip.Fit) || (clip.IsAudio && clip.Fit != CanvasFit.Fit) ||
                !double.IsFinite(clip.PositionX) || Math.Abs(clip.PositionX) > 960 ||
                !double.IsFinite(clip.PositionY) || Math.Abs(clip.PositionY) > 540 ||
                !double.IsFinite(clip.VolumeDb) || clip.VolumeDb < -60 || clip.VolumeDb > 12 ||
                (clip.LinkGroupId?.Length ?? 0) > 128 ||
                !Enum.IsDefined(clip.EffectPreset) ||
                !VideoStabilizationSettings.IsValid(clip.Stabilization) ||
                !VideoKeySettings.IsValid(clip.VideoKey) ||
                !ClipTimeRemap.IsValid(clip.TimeRemap) ||
                !DialogueCleanupSettings.IsValid(clip.DialogueCleanup) ||
                clip.CaptionWords is null ||
                !CaptionWordTiming.Valid(clip.CaptionWords, clip.Duration) ||
                (clip.CaptionWords.Count > 0 && clip.Title?.Layout != TitleLayout.Caption) ||
                (clip.CaptionSpeaker?.Length ?? 0) > 64 ||
                clip.CaptionPreset is < 0 or > 5 ||
                (clip.CaptionGroupId?.Length ?? 0) > 64 ||
                (clip.CaptionGroupId is { Length: > 0 } &&
                    clip.Title?.Layout != TitleLayout.Caption) ||
                (clip.TimeRemap!.Enabled &&
                    (clip.Title is not null ||
                     !string.IsNullOrEmpty(clip.SourceSequenceId) ||
                     !string.IsNullOrEmpty(clip.MulticamGroupId))) ||
                (clip.VideoKey!.Mode != VideoKeyMode.Off &&
                    (clip.IsAudio || clip.Title is not null ||
                     !string.IsNullOrEmpty(clip.SourceSequenceId))) ||
                (clip.Stabilization!.Enabled &&
                    (clip.IsAudio || clip.Title is not null ||
                     !string.IsNullOrEmpty(clip.SourceSequenceId))) ||
                clip.Masks is null ||
                clip.Masks.Count > ClipMask.MaxPerClip ||
                (clip.IsAudio && clip.Masks.Count > 0) ||
                clip.Masks.Any(mask => !ClipMask.IsValid(mask, clip.Duration)) ||
                clip.Masks.Select(mask => mask.Id).Distinct(StringComparer.Ordinal).Count() != clip.Masks.Count ||
                clip.EffectStack is null ||
                clip.EffectStack.Count > StackEffectRules.MaxPerClip ||
                clip.EffectStack.Any(effect =>
                    !StackEffectRules.IsValid(effect, clip.IsAudio)) ||
                clip.EffectStack.Select(effect => effect.Id)
                    .Distinct(StringComparer.Ordinal).Count() != clip.EffectStack.Count ||
                (clip.Grade is not null && !ColorGrade.IsValid(clip.Grade)) ||
                (clip.IsAudio && clip.Grade is { IsNeutral: false }) ||
                !Enum.IsDefined(clip.VideoTransition) ||
                !Enum.IsDefined(clip.VideoTransitionEasing) ||
                !double.IsFinite(clip.VideoTransitionSoftness) ||
                clip.VideoTransitionSoftness is < 0 or > .25 ||
                (clip.IsAdjustmentLayer && !ProfessionalTransitionLibrary
                    .AllowedOnAdjustmentLayer(clip.VideoTransition)) ||
                (clip.IsAudio && ProfessionalTransitionLibrary.IsProfessional(
                    clip.VideoTransition)) ||
                !Enum.IsDefined(clip.AudioTransition) ||
                !double.IsFinite(clip.Opacity) || clip.Opacity is < 0 or > 1 ||
                !ValidNonnegative(clip.VideoFadeIn) || !ValidNonnegative(clip.VideoFadeOut) ||
                !ValidNonnegative(clip.AudioFadeIn) || !ValidNonnegative(clip.AudioFadeOut) ||
                clip.VideoFadeIn + clip.VideoFadeOut > clip.Duration + 1e-6 ||
                clip.AudioFadeIn + clip.AudioFadeOut > clip.Duration + 1e-6 ||
                (definitions is null && clip.IsAudio != (clip.TrackIndex >= 3)) ||
                (!string.IsNullOrEmpty(clip.MediaId) && !ids.Contains(clip.MediaId)) ||
                (!string.IsNullOrEmpty(clip.SourceSequenceId) &&
                    (!sequenceIds.Contains(clip.SourceSequenceId) ||
                     !string.IsNullOrEmpty(clip.MediaId) || clip.Title is not null)))
                throw new InvalidDataException("Invalid clip entry or broken media reference.");

            if (clip.Title is { } title)
            {
                if (clip.IsAudio || (definitions is null && clip.TrackIndex >= 3) ||
                    !string.IsNullOrEmpty(clip.MediaId))
                    throw new InvalidDataException("Titles must be video clips without a media reference.");
                GraphicOverlayService.Validate(title);
            }

            if (!string.IsNullOrEmpty(clip.MediaId))
            {
                var asset = mediaById[clip.MediaId];
                if (clip.IsAudio ? !asset.HasAudio : !asset.HasVideo)
                    throw new InvalidDataException("A clip refers to a media stream that does not exist.");
                if (clip.VideoKey!.Mode != VideoKeyMode.Off &&
                    (!asset.HasVideo || GraphicOverlayService.IsImageFile(asset.Path)))
                    throw new InvalidDataException(
                        "Video keying requires moving video footage.");
                if (clip.TimeRemap!.Enabled)
                {
                    var range = clip.TimeRemap.SourceRange(
                        clip.SourceIn, clip.Duration);
                    if (GraphicOverlayService.IsImageFile(asset.Path) ||
                        range.Minimum < -.02 ||
                        range.Maximum > asset.DurationSeconds + .05)
                        throw new InvalidDataException(
                            "Time-remapped clip exceeds its source media.");
                }
                if (clip.Stabilization!.Enabled &&
                    (!asset.HasVideo || GraphicOverlayService.IsImageFile(asset.Path)))
                    throw new InvalidDataException(
                        "Video stabilisation requires a moving video source.");
            }

            if ((clip.Keyframes?.Count ?? 0) > 2048)
                throw new InvalidDataException("A clip has too many keyframes.");
            var unique = new HashSet<(ClipKeyframeProperty Property, long Frame)>();
            foreach (var keyframe in clip.Keyframes ?? new())
            {
                var permitted = keyframe.Property switch
                {
                    ClipKeyframeProperty.Rotation => keyframe.Value is >= -180 and <= 180,
                    ClipKeyframeProperty.Zoom => keyframe.Value is >= .25 and <= 4,
                    ClipKeyframeProperty.PositionX => keyframe.Value is >= -960 and <= 960,
                    ClipKeyframeProperty.PositionY => keyframe.Value is >= -540 and <= 540,
                    ClipKeyframeProperty.VolumeDb => keyframe.Value is >= -60 and <= 12,
                    ClipKeyframeProperty.AdjustmentStrength =>
                        clip.IsAdjustmentLayer && keyframe.Value is >= 0 and <= 1,
                    _ => false
                };
                if (!Enum.IsDefined(keyframe.Property) || !Enum.IsDefined(keyframe.Easing) ||
                    (clip.IsAdjustmentLayer &&
                        keyframe.Property != ClipKeyframeProperty.AdjustmentStrength) ||
                    !double.IsFinite(keyframe.Time) ||
                    keyframe.Time < 0 || keyframe.Time > clip.Duration + 1e-6 ||
                    !double.IsFinite(keyframe.Value) || !permitted ||
                    // 240 buckets/s separates distinct frames at every supported rate (≤60 fps).
                    !unique.Add((keyframe.Property, (long)Math.Round(keyframe.Time * 240))))
                    throw new InvalidDataException("Invalid or duplicate clip keyframe.");
            }
        }

        if (data.Version >= 5)
        {
            var byId = sequenceFiles.ToDictionary(seq => seq.Id, StringComparer.Ordinal);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var visiting = new HashSet<string>(StringComparer.Ordinal);
            void Walk(string id)
            {
                if (visited.Contains(id)) return;
                if (!visiting.Add(id))
                    throw new InvalidDataException("Nested sequences contain a reference cycle.");
                foreach (var reference in byId[id].Clips
                    .Select(c => c.SourceSequenceId)
                    .Where(sourceId => !string.IsNullOrEmpty(sourceId)))
                    Walk(reference!);
                visiting.Remove(id);
                visited.Add(id);
            }
            foreach (var id in byId.Keys) Walk(id);
        }
    }

    private static bool ValidMulticamGroup(MulticamGroup? group,
        IReadOnlyDictionary<string, MediaEntry> media)
    {
        if (group is null ||
            string.IsNullOrWhiteSpace(group.Id) || group.Id.Length > 128 ||
            string.IsNullOrWhiteSpace(group.Name) || group.Name.Length > 80 ||
            !Enum.IsDefined(group.SyncMethod) ||
            group.Angles is null || group.Angles.Count is < 2 or > 8 ||
            (group.AudioMediaId?.Length ?? 0) > 128)
            return false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var sources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var angle in group.Angles)
        {
            if (angle is null ||
                string.IsNullOrWhiteSpace(angle.Id) || angle.Id.Length > 128 ||
                string.IsNullOrWhiteSpace(angle.MediaId) ||
                !ids.Add(angle.Id) || !sources.Add(angle.MediaId) ||
                !media.TryGetValue(angle.MediaId, out var source) ||
                !source.HasVideo || GraphicOverlayService.IsImageFile(source.Path) ||
                !ValidNonnegative(angle.OffsetSeconds) ||
                angle.OffsetSeconds >= source.DurationSeconds)
                return false;
        }
        return string.IsNullOrEmpty(group.AudioMediaId) ||
            (sources.Contains(group.AudioMediaId) &&
             media[group.AudioMediaId].HasAudio);
    }

    private static bool ValidTracks(List<TimelineTrack>? tracks)
    {
        if (tracks is null || tracks.Count is < 2 or > EditorProject.MaxTracks ||
            tracks.Any(track => !TimelineTrack.IsValid(track)) ||
            tracks.Select(track => track.Id).Distinct(StringComparer.Ordinal).Count()
                != tracks.Count) return false;
        var video = tracks.Count(track => track.Kind == TimelineTrackKind.Video);
        return video > 0 && video < tracks.Count &&
            tracks.Take(video).All(track => track.Kind == TimelineTrackKind.Video) &&
            tracks.Skip(video).All(track => track.Kind == TimelineTrackKind.Audio);
    }

    private static bool ValidAudioStrip(AudioTrackSettings? strip) =>
        strip is not null &&
        InRange(strip.GainDb, -60, 12) &&
        InRange(strip.Pan, -1, 1) &&
        InRange(strip.EqLowDb, -15, 15) &&
        InRange(strip.EqMidDb, -15, 15) &&
        InRange(strip.EqHighDb, -15, 15) &&
        InRange(strip.CompressorThresholdDb, -48, 0) &&
        InRange(strip.CompressorRatio, 1, 10) &&
        InRange(strip.NoiseReductionDb, 0, 30) &&
        AudioAutomation.Valid(strip.GainAutomation, -60, 12) &&
        AudioAutomation.Valid(strip.PanAutomation, -1, 1) &&
        InRange(strip.DuckThresholdDb, -60, -6) &&
        InRange(strip.DuckRatio, 1, 20) &&
        InRange(strip.DuckAttackMs, 1, 1000) &&
        InRange(strip.DuckReleaseMs, 20, 3000);

    private static bool ValidMasterBus(MasterAudioSettings? master) =>
        master is not null &&
        InRange(master.GainDb, -24, 12) &&
        InRange(master.LimiterCeilingDb, -12, 0) &&
        InRange(master.TargetLufs, -30, -8) &&
        InRange(master.TruePeakDb, -9, -.1);

    private static bool InRange(double value, double min, double max) =>
        double.IsFinite(value) && value >= min && value <= max;
    private static bool ValidNonnegative(double value) => double.IsFinite(value) && value >= 0;
    private static bool ValidPositive(double value) => double.IsFinite(value) && value > 0;
}

internal sealed class ProjectFile
{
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
    public string VideoCodec { get; set; } = "";
    public string AudioCodec { get; set; } = "";
    public string PixelFormat { get; set; } = "";
    public int AudioSampleRate { get; set; }
    public string AudioChannelLayout { get; set; } = "";
    public int RotationDegrees { get; set; }
    public string SourceTimecode { get; set; } = "";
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
    public ColorGrade? Grade { get; set; }
    public List<StackEffect> EffectStack { get; set; } = new();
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
}
