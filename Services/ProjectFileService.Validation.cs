using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// The final check of a project file before it becomes an editor project.
/// Every refusal names the sequence, clip or media file and the value at
/// fault. The item checks are shared with <see cref="Repair"/>, which drops
/// an item that still fails them rather than refusing the whole project.
/// </summary>
internal static partial class ProjectFileService
{
    private const int MaxSequences = 128;
    private const int MaxMedia = 20000;
    private const int MaxClips = 100000;
    private const int MaxMarkers = 10000;
    private const int MaxMulticamGroups = 32;
    private const int MaxKeyframes = 2048;
    private const double MaxMarkerSeconds = 24 * 3600;

    private static void CheckVersion(int version)
    {
        if (version > CurrentVersion)
            throw new InvalidDataException(
                $"This project was saved by a newer version of CrypticVideo (project format {version}). " +
                $"This version opens formats 1 to {CurrentVersion}.");
        if (version < 1)
            throw new InvalidDataException(
                $"Unknown project format {version}. CrypticVideo opens formats 1 to {CurrentVersion}.");
    }

    private static void Validate(ProjectFile data)
    {
        CheckVersion(data.Version);
        if (data.Media is null) throw new InvalidDataException("The project has no media list.");
        if (data.Clips is null) throw new InvalidDataException("The project has no clip list.");
        var sequenceFiles = data.Version >= 5 ? data.Sequences : new List<SequenceEntry>();
        if (sequenceFiles is null) throw new InvalidDataException("The project has no sequence list.");
        if (data.Version >= 5)
        {
            if (sequenceFiles.Count is < 1 or > MaxSequences)
                throw new InvalidDataException(
                    $"The project has {sequenceFiles.Count} sequences; it needs 1 to {MaxSequences}.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < sequenceFiles.Count; i++)
            {
                var seq = sequenceFiles[i];
                if (SequenceProblem(seq, data.Version) is { } problem)
                    throw Problem(SequenceLabel(seq, i), problem);
                if (!seen.Add(seq!.Id))
                    throw Problem(SequenceLabel(seq, i), "another sequence has the same ID");
            }
            if (string.IsNullOrEmpty(data.ActiveSequenceId) || !seen.Contains(data.ActiveSequenceId))
                throw new InvalidDataException("The project's active sequence is missing.");
        }
        var allClips = data.Version >= 5
            ? sequenceFiles.SelectMany(seq => seq.Clips).ToArray()
            : data.Clips.ToArray();
        if (data.Media.Count > MaxMedia)
            throw new InvalidDataException($"The project has more than {MaxMedia} media files.");
        if (allClips.Length > MaxClips)
            throw new InvalidDataException($"The project has more than {MaxClips} clips.");
        if (string.IsNullOrWhiteSpace(data.ProjectName) || data.ProjectName.Length > 512)
            throw new InvalidDataException("The project name is missing or longer than 512 characters.");
        if (!ColourManagementSettings.IsValid(data.ColourSettings))
            throw new InvalidDataException("The project's HDR and colour management settings are invalid.");
        if (!ValidNonnegative(data.PlayheadSeconds))
            throw new InvalidDataException("The project's playhead position is invalid.");
        if (!TimelineZoom.IsValid(data.ZoomPixelsPerSecond))
            throw new InvalidDataException("The project's timeline zoom is out of range.");
        if (!ValidDockWidth(data.LeftDockWidth) || !ValidDockWidth(data.RightDockWidth))
            throw new InvalidDataException("The saved workspace panel widths are out of range.");
        if (TrackLayoutProblem(data.Version, data.Tracks, data.LockedTracks,
                data.AudioTracks, data.MasterAudio) is { } layout)
            throw Problem("Project timeline", layout);
        if (MarkerProblem(data.Markers) is { } markers)
            throw Problem("Project timeline", markers);

        if (data.Version >= 14 &&
            !MediaOrganization.IsValid(data.MediaBins, data.SmartCollections))
            throw new InvalidDataException("The media bins or saved smart collections are invalid.");
        var folderIds = FolderIds(data);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in data.Media)
        {
            if (MediaProblem(item, folderIds) is { } problem)
                throw Problem(MediaLabel(item), problem);
            if (!ids.Add(item!.Id))
                throw Problem(MediaLabel(item), "another media file has the same ID");
        }

        var mediaById = data.Media.ToDictionary(item => item.Id, StringComparer.Ordinal);
        if (data.Version >= 12)
            foreach (var sequence in sequenceFiles)
                foreach (var group in sequence.MulticamGroups)
                    if (MulticamProblem(group, mediaById) is { } problem)
                        throw Problem($"Multicam group “{group.Name}” in “{sequence.Name}”", problem);

        var clipIds = new HashSet<string>(StringComparer.Ordinal);
        var sequenceIds = sequenceFiles.Select(seq => seq.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var (clips, context, sequenceName) in ClipLists(data, mediaById, sequenceIds))
            foreach (var clip in clips)
            {
                if (ClipProblem(clip, context) is { } problem)
                    throw Problem(ClipLabel(clip, sequenceName), problem);
                if (!clipIds.Add(clip.Id))
                    throw Problem(ClipLabel(clip, sequenceName), "another clip has the same ID");
            }

        if (data.Version >= 5 && NestingCycle(sequenceFiles) is { } cycle)
            throw new InvalidDataException(
                $"Sequence “{cycle.Name}” contains itself through nested sequence clips.");
    }

    /// <summary>Each clip list with what its clips are checked against: the legacy single timeline, or every sequence.</summary>
    private static IEnumerable<(List<ClipEntry> Clips, ClipContext Context, string? SequenceName)> ClipLists(
        ProjectFile data, IReadOnlyDictionary<string, MediaEntry> media, IReadOnlySet<string> sequenceIds)
    {
        if (data.Version < 5)
        {
            yield return (data.Clips, new ClipContext(null, null, media, sequenceIds), null);
            yield break;
        }
        foreach (var seq in data.Sequences)
            yield return (seq.Clips, new ClipContext(
                data.Version >= 10 ? seq.Tracks : null,
                data.Version >= 12 ? seq.MulticamGroups : null,
                media, sequenceIds, (data.Version >= 21 ? seq.Settings : SequenceSettings.Default)?.FrameRate.Value ?? 30), seq.Name);
    }

    private static SequenceEntry? NestingCycle(List<SequenceEntry> sequences)
    {
        var byId = sequences.ToDictionary(seq => seq.Id, StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        SequenceEntry? Walk(string id)
        {
            if (visited.Contains(id)) return null;
            if (!visiting.Add(id)) return byId[id];
            foreach (var reference in byId[id].Clips
                .Select(c => c.SourceSequenceId)
                .Where(sourceId => !string.IsNullOrEmpty(sourceId)))
                if (Walk(reference!) is { } cycle) return cycle;
            visiting.Remove(id);
            visited.Add(id);
            return null;
        }
        foreach (var id in byId.Keys)
            if (Walk(id) is { } cycle) return cycle;
        return null;
    }

    private static InvalidDataException Problem(string where, string problem) =>
        new($"{where}: {problem}.");

    private static string SequenceLabel(SequenceEntry? seq, int index) =>
        string.IsNullOrWhiteSpace(seq?.Name) ? $"Sequence {index + 1}" : $"Sequence “{seq.Name}”";

    private static string MediaLabel(MediaEntry? item)
    {
        var name = string.IsNullOrWhiteSpace(item?.Path) ? item?.Id : Path.GetFileName(item.Path);
        return string.IsNullOrWhiteSpace(name) ? "A media file" : $"Media “{name}”";
    }

    private static string ClipLabel(ClipEntry? clip, string? sequenceName)
    {
        var name = string.IsNullOrWhiteSpace(clip?.Name) ? "A clip" : $"Clip “{clip.Name}”";
        return sequenceName is null ? name : $"{name} in “{sequenceName}”";
    }

    private static HashSet<string> FolderIds(ProjectFile data) =>
        new((data.MediaBins ?? new List<MediaBin>()).Select(bin => bin.Id), StringComparer.Ordinal);

    private static string? SequenceProblem(SequenceEntry? seq, int version)
    {
        if (seq is null) return "the sequence entry is empty";
        if (string.IsNullOrWhiteSpace(seq.Id) || seq.Id.Length > 128) return "its ID is missing or too long";
        if (string.IsNullOrWhiteSpace(seq.Name) || seq.Name.Length > 128)
            return "its name is missing or longer than 128 characters";
        if (seq.Clips is null) return "its clip list is missing";
        if (seq.Clips.Count > MaxClips) return $"it has more than {MaxClips} clips";
        if (version >= 12 && MulticamListProblem(seq.MulticamGroups) is { } multicam) return multicam;
        if (!ValidNonnegative(seq.PlayheadSeconds)) return "its playhead position is invalid";
        if (!TimelineZoom.IsValid(seq.ZoomPixelsPerSecond)) return "its timeline zoom is out of range";
        if (version >= 21 && !SequenceSettings.IsValid(seq.Settings))
            return "its canvas size or frame rate is invalid";
        if (TrackLayoutProblem(version, seq.Tracks, seq.LockedTracks, seq.AudioTracks,
                seq.MasterAudio) is { } layout) return layout;
        if (MarkerProblem(seq.Markers) is { } markers) return markers;
        if (version >= 19 && !ReviewRules.ValidCollection(
                seq.ReviewComments, seq.ReviewVersions, seq.ReviewSignoffs))
            return "its review comments, versions or sign-offs are invalid";
        return null;
    }

    private static string? MulticamListProblem(List<MulticamGroup>? groups)
    {
        if (groups is null) return "its multicam group list is missing";
        if (groups.Count > MaxMulticamGroups) return $"it has more than {MaxMulticamGroups} multicam groups";
        if (groups.Any(g => g is null)) return "a multicam group entry is empty";
        if (groups.Select(g => g.Id).Distinct(StringComparer.Ordinal).Count() != groups.Count)
            return "two multicam groups have the same ID";
        return null;
    }

    /// <summary>Tracks, their locks and mixer strips, and the master bus. Projects before format 10 always had five tracks.</summary>
    private static string? TrackLayoutProblem(int version, List<TimelineTrack>? tracks,
        bool[]? locked, List<AudioTrackSettings>? strips, MasterAudioSettings? master)
    {
        if (version >= 10 && TracksProblem(tracks) is { } problem) return problem;
        var count = version < 10 ? 5 : tracks!.Count;
        if (locked is null || locked.Length != count) return "its track locks do not match its tracks";
        if (strips is null || strips.Count != count) return "its mixer strips do not match its tracks";
        for (var i = 0; i < strips.Count; i++)
            if (!ValidAudioStrip(strips[i])) return $"the mixer strip for track {i + 1} has a value out of range";
        if (!ValidMasterBus(master)) return "its master bus has a value out of range or invalid routing graph";
        if (strips.Any(s => !(master!.Buses ?? new()).Accepts(s.Routing))) return "a mixer route points to a missing bus";
        return null;
    }

    private static string? TracksProblem(List<TimelineTrack>? tracks)
    {
        if (tracks is null || tracks.Count is < 2 or > EditorProject.MaxTracks)
            return $"it needs 2 to {EditorProject.MaxTracks} tracks";
        for (var i = 0; i < tracks.Count; i++)
            if (!TimelineTrack.IsValid(tracks[i])) return $"track {i + 1} is invalid";
        if (tracks.Select(track => track.Id).Distinct(StringComparer.Ordinal).Count() != tracks.Count)
            return "two tracks have the same ID";
        var video = tracks.Count(track => track.Kind == TimelineTrackKind.Video);
        if (video == 0 || video == tracks.Count ||
            !tracks.Take(video).All(track => track.Kind == TimelineTrackKind.Video) ||
            !tracks.Skip(video).All(track => track.Kind == TimelineTrackKind.Audio))
            return "it needs video tracks followed by audio tracks, with at least one of each";
        return null;
    }

    private static string? MarkerProblem(List<TimelineMarker>? markers)
    {
        if (markers is null) return "its marker list is missing";
        if (markers.Count > MaxMarkers) return $"it has more than {MaxMarkers} markers";
        foreach (var marker in markers)
            if (!ValidMarker(marker))
                return marker is null ? "a marker entry is empty" : $"the marker “{marker.Name}” is invalid";
        if (markers.Select(m => m.Id).Distinct(StringComparer.Ordinal).Count() != markers.Count)
            return "two markers have the same ID";
        return null;
    }

    private static bool ValidMarker(TimelineMarker? marker) =>
        marker is not null &&
        !string.IsNullOrWhiteSpace(marker.Id) && marker.Id.Length <= 128 &&
        !string.IsNullOrWhiteSpace(marker.Name) && marker.Name.Length <= 128 &&
        ValidNonnegative(marker.Time) && marker.Time <= MaxMarkerSeconds;

    private static bool ValidDockWidth(double width) =>
        double.IsFinite(width) && width is >= 150 and <= 5000;

    private static string? MediaProblem(MediaEntry? item, IReadOnlySet<string> folderIds)
    {
        if (item is null) return "the media entry is empty";
        if (string.IsNullOrWhiteSpace(item.Id)) return "its ID is missing";
        if (string.IsNullOrWhiteSpace(item.Path)) return "its file path is missing";
        if ((item.OriginalPath?.Length ?? 0) > 4096 || (item.ConformedPath?.Length ?? 0) > 4096)
            return "a saved file path is too long";
        if (!ValidPositive(item.DurationSeconds)) return "its duration is unknown";
        if (!item.HasAudio && !item.HasVideo) return "it has neither video nor audio";
        if (item.Width < 0 || item.Height < 0) return "its picture size is invalid";
        if (!ValidNonnegative(item.FramesPerSecond) || !ValidNonnegative(item.NominalFramesPerSecond))
            return "its frame rate is invalid";
        if (item.AudioChannelCount is { } channels && (channels < 0 || item.HasAudio != (channels > 0)))
            return "its audio channel count is invalid";
        if (item.AudioStreamCount is { } streams && (streams < 0 || item.HasAudio != (streams > 0)))
            return "its audio stream count is invalid";
        if (item.AudioSampleRate is < 0 or > 768000) return "its audio sample rate is invalid";
        if (Math.Abs(item.RotationDegrees) > 3600) return "its rotation is invalid";
        if ((item.VideoCodec?.Length ?? 0) > 128 || (item.AudioCodec?.Length ?? 0) > 128 ||
            (item.PixelFormat?.Length ?? 0) > 128 || (item.AudioChannelLayout?.Length ?? 0) > 128 ||
            (item.SourceTimecode?.Length ?? 0) > 128)
            return "a codec, format or timecode name is too long";
        if (!MediaColourInfo.IsValid(item.ColourInfo)) return "its colour information is invalid";
        if (!SourceProcessingService.ValidGeneration(item.SourceGeneration)) return "its source generation is invalid";
        if (!SourceMediaSettings.IsValid(item.SourceSettings, item.DurationSeconds, item.HasVideo,
                item.HasAudio, item.AudioChannelLayout)) return "its source settings are invalid";
        if (item.Camera is not { IsValid: true }) return "its camera metadata is invalid";
        if (!MediaOrganization.IsValidAsset(item.BinId, item.Tags, item.Rating, item.Notes,
                item.ContentSha256, item.FingerprintSize, item.FingerprintWriteTicks, folderIds))
            return "its bin, tags, rating, notes or fingerprint are invalid";
        return null;
    }

    private static string? MulticamProblem(MulticamGroup? group,
        IReadOnlyDictionary<string, MediaEntry> media)
    {
        if (group is null) return "the group entry is empty";
        if (string.IsNullOrWhiteSpace(group.Id) || group.Id.Length > 128 ||
            string.IsNullOrWhiteSpace(group.Name) || group.Name.Length > 80 ||
            !Enum.IsDefined(group.SyncMethod) || (group.AudioMediaId?.Length ?? 0) > 128)
            return "its ID, name or sync method is invalid";
        if (group.Angles is null || group.Angles.Count is < 2 or > 8) return "it needs 2 to 8 camera angles";
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var sources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var angle in group.Angles)
        {
            if (angle is null ||
                string.IsNullOrWhiteSpace(angle.Id) || angle.Id.Length > 128 ||
                string.IsNullOrWhiteSpace(angle.MediaId) ||
                !ids.Add(angle.Id) || !sources.Add(angle.MediaId))
                return "a camera angle is empty or repeated";
            if (!media.TryGetValue(angle.MediaId, out var source) ||
                !source.HasVideo || GraphicOverlayService.IsImageFile(source.Path))
                return "a camera angle's video file is missing";
            if (!ValidNonnegative(angle.OffsetSeconds) || angle.OffsetSeconds >= source.DurationSeconds)
                return "a camera angle's sync offset is outside its video";
        }
        if (!string.IsNullOrEmpty(group.AudioMediaId) &&
            (!sources.Contains(group.AudioMediaId) || !media[group.AudioMediaId].HasAudio))
            return "its audio source is not one of its cameras with sound";
        return null;
    }

    /// <summary>What a clip is checked against: its sequence's tracks and multicam groups (null in older formats), the media and the sequences.</summary>
    private sealed record ClipContext(
        List<TimelineTrack>? Tracks, IReadOnlyList<MulticamGroup>? Groups,
        IReadOnlyDictionary<string, MediaEntry> Media, IReadOnlySet<string> SequenceIds,
        double FramesPerSecond = 30);

    private static bool OnMatchingTrack(ClipEntry clip, List<TimelineTrack>? tracks) =>
        tracks is null
            // Before format 10 there were always three video and two audio tracks.
            ? clip.TrackIndex is >= 0 and <= 4 && clip.IsAudio == (clip.TrackIndex >= 3)
            : clip.TrackIndex >= 0 && clip.TrackIndex < tracks.Count &&
              (tracks[clip.TrackIndex].Kind == TimelineTrackKind.Audio) == clip.IsAudio;

    private static bool ValidMulticamReference(ClipEntry clip, ClipContext context)
    {
        if (string.IsNullOrEmpty(clip.MulticamGroupId)) return string.IsNullOrEmpty(clip.MulticamAngleId);
        var group = context.Groups?.FirstOrDefault(g => g.Id == clip.MulticamGroupId);
        var angle = group?.FindAngle(clip.MulticamAngleId ?? string.Empty);
        return group is not null && angle is not null &&
            !clip.IsAudio && string.IsNullOrEmpty(clip.SourceSequenceId) &&
            clip.Title is null && clip.MediaId == angle.MediaId &&
            clip.SourceIn + .025 >= angle.OffsetSeconds &&
            clip.MediaId is not null &&
            context.Media.TryGetValue(clip.MediaId, out var media) &&
            clip.SourceIn + clip.Duration <= media.DurationSeconds + .05;
    }

    private static bool IsNested(ClipEntry clip) => !string.IsNullOrEmpty(clip.SourceSequenceId);

    private static string? ClipProblem(ClipEntry? clip, ClipContext context)
    {
        if (clip is null) return "the clip entry is empty";
        if (string.IsNullOrWhiteSpace(clip.Id)) return "its ID is missing";
        if (string.IsNullOrWhiteSpace(clip.Name)) return "its name is missing";
        if (!OnMatchingTrack(clip, context.Tracks))
            return $"it is on track {clip.TrackIndex + 1}, which is not {(clip.IsAudio ? "an audio" : "a video")} track";
        if ((clip.MulticamGroupId?.Length ?? 0) > 128 || (clip.MulticamAngleId?.Length ?? 0) > 128)
            return "its multicam IDs are too long";
        if (!ValidMulticamReference(clip, context))
            return "its multicam group or camera angle is missing or does not match its source";
        if (!ValidNonnegative(clip.Start)) return "its start time is invalid";
        if (!ValidPositive(clip.Duration)) return "its duration is invalid";
        if (!ValidNonnegative(clip.SourceIn)) return "its source in-point is invalid";
        if (!double.IsFinite(clip.AdjustmentStrength) || clip.AdjustmentStrength is < 0 or > 1)
            return "its adjustment strength is out of range";
        if (clip.IsAdjustmentLayer &&
            (clip.IsAudio || !string.IsNullOrEmpty(clip.MediaId) || clip.Title is not null ||
             IsNested(clip) || !string.IsNullOrEmpty(clip.MulticamGroupId)))
            return "it is an adjustment layer but also has media, audio, a title or a nested sequence";
        if (clip.IsAdjustmentLayer &&
            (clip.TimeRemap is { Enabled: true } || clip.Stabilization is { Enabled: true } ||
             clip.VideoKey is { Mode: not VideoKeyMode.Off } ||
             clip.RotationDegrees != 0 || clip.Zoom != 1 ||
             clip.PositionX != 0 || clip.PositionY != 0 || clip.VolumeDb != 0 ||
             clip.AudioTransition != AudioTransitionKind.None ||
             clip.AudioFadeIn != 0 || clip.AudioFadeOut != 0))
            return "it is an adjustment layer with transform, audio or clip settings adjustment layers cannot have";
        if (!clip.IsAdjustmentLayer && clip.AdjustmentStrength != 1)
            return "it has an adjustment strength but is not an adjustment layer";
        if (!double.IsFinite(clip.RotationDegrees) || Math.Abs(clip.RotationDegrees) > 180)
            return "its rotation is out of range";
        if (!double.IsFinite(clip.Zoom) || clip.Zoom < 0.25 || clip.Zoom > 4) return "its zoom is out of range";
        if (!Enum.IsDefined(clip.Fit) || (clip.IsAudio && clip.Fit != CanvasFit.Fit))
            return "its canvas fit is invalid";
        if (!double.IsFinite(clip.PositionX) || Math.Abs(clip.PositionX) > 960 ||
            !double.IsFinite(clip.PositionY) || Math.Abs(clip.PositionY) > 540)
            return "its position is out of range";
        if (!double.IsFinite(clip.VolumeDb) || clip.VolumeDb < -60 || clip.VolumeDb > 12)
            return "its volume is out of range";
        if ((clip.LinkGroupId?.Length ?? 0) > 128) return "its link group ID is too long";
        if (!Enum.IsDefined(clip.EffectPreset)) return "its effect preset is unknown";
        if (!VideoStabilizationSettings.IsValid(clip.Stabilization)) return "its stabilisation settings are invalid";
        if (!VideoKeySettings.IsValid(clip.VideoKey)) return "its keying settings are invalid";
        if (!ClipTimeRemap.IsValid(clip.TimeRemap)) return "its time remapping is invalid";
        if (!DialogueCleanupSettings.IsValid(clip.DialogueCleanup)) return "its dialogue cleanup settings are invalid";
        if (clip.CaptionWords is null || !CaptionWordTiming.Valid(clip.CaptionWords, clip.Duration) ||
            (clip.CaptionWords.Count > 0 && clip.Title?.Layout != TitleLayout.Caption))
            return "its caption word timings are invalid";
        if ((clip.CaptionSpeaker?.Length ?? 0) > 64 || clip.CaptionPreset is < 0 or > 5 ||
            (clip.CaptionGroupId?.Length ?? 0) > 64 ||
            (clip.CaptionGroupId is { Length: > 0 } && clip.Title?.Layout != TitleLayout.Caption))
            return "its caption settings are invalid";
        if (clip.TimeRemap!.Enabled &&
            (clip.Title is not null || IsNested(clip) || !string.IsNullOrEmpty(clip.MulticamGroupId)))
            return "it has time remapping turned on, which titles, nested sequences and multicam clips cannot use";
        if (clip.VideoKey!.Mode != VideoKeyMode.Off && (clip.IsAudio || clip.Title is not null || IsNested(clip)))
            return "it has keying turned on, which audio, titles and nested sequences cannot use";
        if (clip.Stabilization!.Enabled && (clip.IsAudio || clip.Title is not null || IsNested(clip)))
            return "it has stabilisation turned on, which audio, titles and nested sequences cannot use";
        if (clip.Masks is null) return "its mask list is missing";
        if (clip.Masks.Count > ClipMask.MaxPerClip) return $"it has more than {ClipMask.MaxPerClip} masks";
        if (clip.IsAudio && clip.Masks.Count > 0) return "it is an audio clip with masks";
        foreach (var mask in clip.Masks)
            if (!ClipMask.IsValid(mask, clip.Duration) || (mask.DenseMatte is { } matte &&
                !DenseSubjectCodec.SourceCompatible(matte,clip.MediaId,clip.SourceIn,clip.Duration,
                    !string.IsNullOrEmpty(clip.MediaId) && context.Media.TryGetValue(clip.MediaId,out var maskAsset) && GraphicOverlayService.IsImageFile(maskAsset.Path),
                    clip.TimeRemap.Enabled,clip.Stabilization.Enabled))) return $"the mask “{mask?.Name}” is invalid";
        if (clip.Masks.Count(mask=>mask.Application==MaskApplication.CornerPin)>1 ||
            (clip.IsAdjustmentLayer && clip.Masks.Any(mask=>mask.Application==MaskApplication.CornerPin)))
            return "it has an incompatible or duplicate corner pin";
        if (clip.Masks.Select(mask => mask.Id).Distinct(StringComparer.Ordinal).Count() != clip.Masks.Count)
            return "two masks have the same ID";
        if (clip.EffectStack is null) return "its effect list is missing";
        if (clip.EffectStack.Count > StackEffectRules.MaxPerClip)
            return $"it has more than {StackEffectRules.MaxPerClip} effects";
        foreach (var effect in clip.EffectStack)
            if (!StackEffectRules.IsValid(effect, clip.IsAudio))
                return $"the {effect?.Kind.ToString() ?? "empty"} effect is invalid";
        if (clip.EffectStack.Select(effect => effect.Id).Distinct(StringComparer.Ordinal).Count() != clip.EffectStack.Count)
            return "two effects have the same ID";
        if (!Vst3EffectRules.Valid(clip.Vst3Effects))
            return "the clip's VST 3 effect chain has invalid settings";
        if (clip.Grade is not null && !ColorGrade.IsValid(clip.Grade)) return "its colour grade is invalid";
        if (clip.IsAudio && clip.Grade is { IsNeutral: false }) return "it is an audio clip with a colour grade";
        if (!Enum.IsDefined(clip.VideoTransition) || !Enum.IsDefined(clip.VideoTransitionEasing) || clip.VideoTransitionEasing == KeyframeEasing.Bezier ||
            !double.IsFinite(clip.VideoTransitionSoftness) || clip.VideoTransitionSoftness is < 0 or > .25)
            return "its video transition is invalid";
        if (clip.IsAdjustmentLayer &&
            !ProfessionalTransitionLibrary.AllowedOnAdjustmentLayer(clip.VideoTransition))
            return "its video transition cannot be used on an adjustment layer";
        if (clip.IsAudio && ProfessionalTransitionLibrary.IsProfessional(clip.VideoTransition))
            return "it is an audio clip with a video transition";
        if (!Enum.IsDefined(clip.AudioTransition)) return "its audio transition is invalid";
        if (!double.IsFinite(clip.Opacity) || clip.Opacity is < 0 or > 1) return "its opacity is out of range";
        if (!Enum.IsDefined(clip.BlendMode)) return "its blend mode is invalid";
        if (clip.BlendMode != ClipBlendMode.Normal && (clip.IsAudio || clip.IsAdjustmentLayer))
            return "it is an audio clip or adjustment layer with a blend mode";
        if (!ValidNonnegative(clip.VideoFadeIn) || !ValidNonnegative(clip.VideoFadeOut) ||
            !ValidNonnegative(clip.AudioFadeIn) || !ValidNonnegative(clip.AudioFadeOut))
            return "a fade length is invalid";
        if (clip.VideoFadeIn + clip.VideoFadeOut > clip.Duration + 1e-6 ||
            clip.AudioFadeIn + clip.AudioFadeOut > clip.Duration + 1e-6)
            return "its fades are longer than the clip";
        if (!string.IsNullOrEmpty(clip.MediaId) && !context.Media.ContainsKey(clip.MediaId))
            return "it uses a media item that is not in the project";
        if (IsNested(clip) && !context.SequenceIds.Contains(clip.SourceSequenceId!))
            return "the sequence it nests is missing";
        if (IsNested(clip) && (!string.IsNullOrEmpty(clip.MediaId) || clip.Title is not null))
            return "it nests a sequence but also has media or a title";

        if (clip.Title is { } title)
        {
            if (clip.IsAudio || (context.Tracks is null && clip.TrackIndex >= 3) ||
                !string.IsNullOrEmpty(clip.MediaId))
                return "a title must be a video clip without a media file";
            try
            {
                GraphicOverlayService.Validate(title);
                if (title.Composition is { } composition)
                    MotionCompositionService.PlanValidated(title with { Composition = null },
                        composition.Settings, composition.SourceDuration, context.FramesPerSecond, composition.ExitDuration);
            }
            catch (InvalidDataException) { return "its title text, font, layout or composition timing is invalid"; }
        }

        if (!string.IsNullOrEmpty(clip.MediaId))
        {
            var asset = context.Media[clip.MediaId];
            if (clip.IsAudio ? !asset.HasAudio : !asset.HasVideo)
                return clip.IsAudio ? "its media file has no audio" : "its media file has no video";
            if (clip.VideoKey.Mode != VideoKeyMode.Off &&
                (!asset.HasVideo || GraphicOverlayService.IsImageFile(asset.Path)))
                return "it has keying turned on, which needs moving video";
            if (clip.TimeRemap.Enabled && !RemapFitsSource(clip, asset))
                return "its time remapping goes outside its source media";
            if (clip.Stabilization.Enabled &&
                (!asset.HasVideo || GraphicOverlayService.IsImageFile(asset.Path)))
                return "it has stabilisation turned on, which needs moving video";
        }

        if ((clip.Keyframes?.Count ?? 0) > MaxKeyframes) return $"it has more than {MaxKeyframes} keyframes";
        var unique = new HashSet<(ClipKeyframeProperty, long)>();
        foreach (var keyframe in clip.Keyframes ?? new())
        {
            if (KeyframeProblem(clip, keyframe) is { } problem) return problem;
            if (!unique.Add(KeyframeSlot(keyframe)))
                return $"it has two {keyframe.Property} keyframes at {keyframe.Time:0.###}s";
        }
        return null;
    }

    private static bool RemapFitsSource(ClipEntry clip, MediaEntry asset)
    {
        if (GraphicOverlayService.IsImageFile(asset.Path)) return false;
        var range = clip.TimeRemap!.SourceRange(clip.SourceIn, clip.Duration);
        return range.Minimum >= -.02 && range.Maximum <= asset.DurationSeconds + .05;
    }

    // Subframe trim boundaries use the same identity as the live model.
    private static (ClipKeyframeProperty, long) KeyframeSlot(KeyframeEntry keyframe) =>
        (keyframe.Property, ClipKeyframeMath.TimeSlot(keyframe.Time));

    private static string? KeyframeProblem(ClipEntry clip, KeyframeEntry? keyframe)
    {
        if (keyframe is null) return "a keyframe entry is empty";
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
            !ClipKeyframeMath.ValidTimeControls(keyframe.BezierTimeOut, keyframe.BezierTimeIn) ||
            !double.IsFinite(keyframe.BezierOut) || keyframe.BezierOut is < -1 or > 1 ||
            !double.IsFinite(keyframe.BezierIn) || keyframe.BezierIn is < -1 or > 1 ||
            (clip.IsAdjustmentLayer && keyframe.Property != ClipKeyframeProperty.AdjustmentStrength) ||
            !double.IsFinite(keyframe.Time) ||
            keyframe.Time < 0 || keyframe.Time > clip.Duration + 1e-6 ||
            !double.IsFinite(keyframe.Value) || !permitted)
            return $"its {keyframe.Property} keyframe at {keyframe.Time:0.###}s is invalid";
        return null;
    }

    internal static bool ValidAudioStrip(AudioTrackSettings? strip) =>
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
        InRange(strip.DuckReleaseMs, 20, 3000) &&
        Vst3EffectRules.Valid(strip.Vst3Effects) && TrackAudioRouting.Valid(strip.Routing);

    internal static bool ValidMasterBus(MasterAudioSettings? master) =>
        master is not null &&
        InRange(master.GainDb, -24, 12) &&
        InRange(master.LimiterCeilingDb, -12, 0) &&
        InRange(master.TargetLufs, -30, -8) &&
        InRange(master.TruePeakDb, -9, -.1) &&
        Vst3EffectRules.Valid(master.Vst3Effects) && MixerBusBank.Valid(master.Buses);

    private static bool InRange(double value, double min, double max) =>
        double.IsFinite(value) && value >= min && value <= max;
    private static bool ValidNonnegative(double value) => double.IsFinite(value) && value >= 0;
    private static bool ValidPositive(double value) => double.IsFinite(value) && value > 0;
}
