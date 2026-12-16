using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Fixes what can be fixed in a project file before it is validated, so one
/// bad value does not stop the whole project from opening. Values out of
/// range are brought back into range, damaged settings are reset, and an
/// item that still fails its check (a clip whose media is gone, a media file
/// with no duration) is left out. Each change is recorded in
/// <see cref="ProjectFile.LoadRepairs"/> for the editor to show; the file on
/// disk is untouched until the project is saved. Damage that leaves nothing
/// sensible to open, such as a sequence without tracks, is still refused by
/// <see cref="Validate"/>, which names the problem.
/// </summary>
internal static partial class ProjectFileService
{
    private static void Repair(ProjectFile data)
    {
        var notes = data.LoadRepairs;
        if (data.Media is null || data.Clips is null) return; // Validate refuses these.

        if (string.IsNullOrWhiteSpace(data.ProjectName))
        {
            data.ProjectName = "Untitled Project";
            notes.Add("The project name was missing; it is now “Untitled Project”.");
        }
        else if (data.ProjectName.Length > 512)
        {
            data.ProjectName = data.ProjectName[..512];
            notes.Add("The project name was too long and was shortened.");
        }
        if (!ColourManagementSettings.IsValid(data.ColourSettings))
        {
            data.ColourSettings = new ColourManagementSettings();
            notes.Add("The HDR and colour management settings were invalid and were reset to the defaults.");
        }
        // Where the view was left is not worth a note.
        var defaults = new ProjectFile();
        data.PlayheadSeconds = RepairPlayhead(data.PlayheadSeconds);
        data.ZoomPixelsPerSecond = RepairZoom(data.ZoomPixelsPerSecond);
        data.LeftDockWidth = RepairDockWidth(data.LeftDockWidth, defaults.LeftDockWidth);
        data.RightDockWidth = RepairDockWidth(data.RightDockWidth, defaults.RightDockWidth);

        // Before format 5 these are the timeline. Later they only mirror the
        // sequences and are not loaded, so they are fixed without a note.
        var legacy = data.Version < 5;
        Action<string>? timelineNote = legacy ? text => notes.Add($"Timeline: {text}.") : null;
        if (!legacy && data.Version >= 10 && TracksProblem(data.Tracks) is not null)
            data.Tracks = TimelineTrack.Defaults();
        (data.LockedTracks, data.AudioTracks, data.MasterAudio) = RepairTrackLayout(data.Version,
            data.Tracks, data.LockedTracks, data.AudioTracks, data.MasterAudio, timelineNote);
        data.Markers = RepairMarkers(data.Markers, timelineNote);

        if (data.Version >= 14 && !MediaOrganization.IsValid(data.MediaBins, data.SmartCollections))
        {
            data.MediaBins = new List<MediaBin>();
            data.SmartCollections = new List<MediaSmartCollection>();
            notes.Add("The media bins and smart collections could not be read; all media is now shown unsorted.");
        }

        var folderIds = FolderIds(data);
        var mediaIds = new HashSet<string>(StringComparer.Ordinal);
        var keptMedia = new List<MediaEntry>(data.Media.Count);
        foreach (var item in data.Media)
        {
            var fixes = item is null ? new List<string>() : RepairMedia(item, folderIds);
            var problem = MediaProblem(item, folderIds) ??
                (mediaIds.Add(item!.Id) ? null : "another media file has the same ID");
            if (problem is not null)
            {
                notes.Add($"{MediaLabel(item)}: {problem}, so it was left out, with any clips that use it.");
                continue;
            }
            if (fixes.Count > 0) notes.Add($"{MediaLabel(item)}: fixed its {JoinWords(fixes)}.");
            keptMedia.Add(item!);
        }
        data.Media = keptMedia;
        var mediaById = keptMedia.ToDictionary(item => item.Id, StringComparer.Ordinal);

        if (!legacy && data.Sequences is not null)
        {
            var kept = new List<SequenceEntry>(data.Sequences.Count);
            var sequenceIds = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < data.Sequences.Count; i++)
            {
                var seq = data.Sequences[i];
                if (seq is null)
                {
                    notes.Add($"Sequence {i + 1} was empty and was left out.");
                    continue;
                }
                RepairSequence(data.Version, seq, i, sequenceIds, mediaById, notes);
                kept.Add(seq);
            }
            data.Sequences = kept;
            if (kept.Count > 0 && !kept.Any(seq => seq.Id == data.ActiveSequenceId))
            {
                data.ActiveSequenceId = kept[0].Id;
                notes.Add($"The sequence that was open could not be found, so “{kept[0].Name}” opens instead.");
            }
        }

        if (!legacy && (data.Sequences is null || data.Sequences.Any(seq => seq.Clips is null)))
            return; // Validate refuses these.
        var clipIds = new HashSet<string>(StringComparer.Ordinal);
        var allSequenceIds = (legacy ? new List<SequenceEntry>() : data.Sequences!)
            .Select(seq => seq.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var (clips, context, sequenceName) in ClipLists(data, mediaById, allSequenceIds))
            RepairClips(clips, context, sequenceName, clipIds, notes);
    }

    private static void RepairSequence(int version, SequenceEntry seq, int index,
        HashSet<string> sequenceIds, IReadOnlyDictionary<string, MediaEntry> media, List<string> notes)
    {
        var label = SequenceLabel(seq, index);
        void Note(string text) => notes.Add($"{label}: {text}.");
        if (string.IsNullOrWhiteSpace(seq.Id) || seq.Id.Length > 128 || !sequenceIds.Add(seq.Id))
        {
            seq.Id = NewId();
            sequenceIds.Add(seq.Id);
            Note("its ID was missing or the same as another sequence's, so it was given a new one");
        }
        if (string.IsNullOrWhiteSpace(seq.Name))
        {
            seq.Name = $"Sequence {index + 1}";
            Note($"its name was missing; it is now “{seq.Name}”");
        }
        else if (seq.Name.Length > 128)
        {
            seq.Name = seq.Name[..128];
            Note("its name was too long and was shortened");
        }
        if (seq.Clips is null)
        {
            seq.Clips = new List<ClipEntry>();
            Note("its clip list was missing, so it opens empty");
        }
        seq.PlayheadSeconds = RepairPlayhead(seq.PlayheadSeconds);
        seq.ZoomPixelsPerSecond = RepairZoom(seq.ZoomPixelsPerSecond);
        if (version >= 21 && !SequenceSettings.IsValid(seq.Settings))
        {
            seq.Settings = RepairSettings(seq.Settings);
            Note($"its canvas size or frame rate was invalid; it is now {seq.Settings.Width}×{seq.Settings.Height} " +
                $"at {seq.Settings.FrameRate.Value.ToString("0.###", CultureInfo.CurrentCulture)} fps");
        }
        (seq.LockedTracks, seq.AudioTracks, seq.MasterAudio) = RepairTrackLayout(version,
            seq.Tracks, seq.LockedTracks, seq.AudioTracks, seq.MasterAudio, Note);
        seq.Markers = RepairMarkers(seq.Markers, Note);
        if (version >= 19) RepairReview(seq, Note);
        if (version >= 12) RepairMulticam(seq, media, Note);
    }

    /// <summary>Make the track locks and mixer strips match the tracks, and bring mixer values into range.</summary>
    private static (bool[] Locked, List<AudioTrackSettings> Strips, MasterAudioSettings Master) RepairTrackLayout(
        int version, List<TimelineTrack>? tracks, bool[]? locked, List<AudioTrackSettings>? strips,
        MasterAudioSettings? master, Action<string>? note)
    {
        // Without valid tracks there is nothing to line up with; Validate refuses.
        if (version >= 10 && TracksProblem(tracks) is not null) return (locked!, strips!, master!);
        var count = version < 10 ? 5 : tracks!.Count;
        if (locked is null || locked.Length != count)
        {
            var aligned = new bool[count];
            if (locked is not null) Array.Copy(locked, aligned, Math.Min(count, locked.Length));
            locked = aligned;
            note?.Invoke("its track locks did not match its tracks, so they were lined up again");
        }
        if (strips is null || strips.Count != count)
        {
            strips = (strips ?? new List<AudioTrackSettings>()).Take(count).ToList();
            while (strips.Count < count) strips.Add(new AudioTrackSettings());
            note?.Invoke("its mixer strips did not match its tracks, so they were lined up again");
        }
        for (var i = 0; i < strips.Count; i++)
        {
            if (ValidAudioStrip(strips[i])) continue;
            strips[i] = RepairStrip(strips[i]);
            note?.Invoke($"the mixer settings for track {i + 1} were out of range and were corrected");
        }
        if (!ValidMasterBus(master))
        {
            master = RepairMaster(master);
            note?.Invoke("its master bus settings were out of range and were corrected");
        }
        for (var i = 0; i < strips.Count; i++)
        {
            var bank = master!.Buses ?? new MixerBusBank();
            if (bank.Accepts(strips[i].Routing)) continue;
            var route = strips[i].Routing ?? new();
            strips[i] = strips[i] with { Routing = route with
            {
                OutputBusId = bank.Contains(route.OutputId) ? route.OutputBusId : "Master",
                SendBusId = bank.Contains(route.SendId) ? route.SendBusId : "Auxiliary",
                SendEnabled = route.SendEnabled && bank.Contains(route.SendId),
                AdditionalSends = route.AdditionalSends?.Select(s => bank.Contains(s.DestinationId)
                    ? s : s with { DestinationId = "Auxiliary", Enabled = false }).ToArray()
            }};
            note?.Invoke("Reset a mixer route pointing to a missing bus.");
        }
        return (locked, strips, master!);
    }

    private static AudioTrackSettings RepairStrip(AudioTrackSettings? strip)
    {
        var d = new AudioTrackSettings();
        if (strip is null) return d;
        var repaired = strip with
        {
            GainDb = Clamp(strip.GainDb, -60, 12, d.GainDb),
            Pan = Clamp(strip.Pan, -1, 1, d.Pan),
            EqLowDb = Clamp(strip.EqLowDb, -15, 15, d.EqLowDb),
            EqMidDb = Clamp(strip.EqMidDb, -15, 15, d.EqMidDb),
            EqHighDb = Clamp(strip.EqHighDb, -15, 15, d.EqHighDb),
            CompressorThresholdDb = Clamp(strip.CompressorThresholdDb, -48, 0, d.CompressorThresholdDb),
            CompressorRatio = Clamp(strip.CompressorRatio, 1, 10, d.CompressorRatio),
            NoiseReductionDb = Clamp(strip.NoiseReductionDb, 0, 30, d.NoiseReductionDb),
            GainAutomation = AudioAutomation.Valid(strip.GainAutomation, -60, 12) ? strip.GainAutomation : null,
            PanAutomation = AudioAutomation.Valid(strip.PanAutomation, -1, 1) ? strip.PanAutomation : null,
            DuckThresholdDb = Clamp(strip.DuckThresholdDb, -60, -6, d.DuckThresholdDb),
            DuckRatio = Clamp(strip.DuckRatio, 1, 20, d.DuckRatio),
            DuckAttackMs = Clamp(strip.DuckAttackMs, 1, 1000, d.DuckAttackMs),
            DuckReleaseMs = Clamp(strip.DuckReleaseMs, 20, 3000, d.DuckReleaseMs),
            Routing = TrackAudioRouting.Valid(strip.Routing) ? strip.Routing : null,
            Vst3Effects = Vst3EffectRules.Repair(strip.Vst3Effects)
        };
        return ValidAudioStrip(repaired) ? repaired : d;
    }

    private static MasterAudioSettings RepairMaster(MasterAudioSettings? master)
    {
        var d = new MasterAudioSettings();
        if (master is null) return d;
        var repaired = master with
        {
            GainDb = Clamp(master.GainDb, -24, 12, d.GainDb),
            LimiterCeilingDb = Clamp(master.LimiterCeilingDb, -12, 0, d.LimiterCeilingDb),
            TargetLufs = Clamp(master.TargetLufs, -30, -8, d.TargetLufs),
            TruePeakDb = Clamp(master.TruePeakDb, -9, -.1, d.TruePeakDb),
            Buses = MixerBusBank.Valid(master.Buses) ? master.Buses : null,
            Vst3Effects = Vst3EffectRules.Repair(master.Vst3Effects)
        };
        return ValidMasterBus(repaired) ? repaired : d;
    }

    private static SequenceSettings RepairSettings(SequenceSettings? settings)
    {
        var d = SequenceSettings.Default;
        if (settings is null) return d;
        static int Dimension(int value, int fallback) =>
            value is >= SequenceSettings.MinDimension and <= SequenceSettings.MaxDimension
                ? value - value % 2 : fallback;
        var repaired = settings with
        {
            Width = Dimension(settings.Width, d.Width),
            Height = Dimension(settings.Height, d.Height),
            FrameRate = settings.FrameRate is { IsValid: true } ? settings.FrameRate : d.FrameRate
        };
        return SequenceSettings.IsValid(repaired) ? repaired : d;
    }

    private static List<TimelineMarker> RepairMarkers(List<TimelineMarker>? markers, Action<string>? note)
    {
        if (markers is null) return new List<TimelineMarker>();
        if (MarkerProblem(markers) is null) return markers;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<TimelineMarker>(markers.Count);
        var dropped = 0;
        var renamed = 0;
        foreach (var original in markers)
        {
            if (original is null || !ValidNonnegative(original.Time) || original.Time > MaxMarkerSeconds)
            {
                dropped++;
                continue;
            }
            var marker = original;
            if (string.IsNullOrWhiteSpace(marker.Id) || marker.Id.Length > 128 || !ids.Add(marker.Id))
            {
                marker = marker with { Id = NewId() };
                ids.Add(marker.Id);
            }
            if (string.IsNullOrWhiteSpace(marker.Name)) marker = marker with { Name = "Marker" };
            else if (marker.Name.Length > 128) marker = marker with { Name = marker.Name[..128] };
            if (marker != original) renamed++;
            kept.Add(marker);
        }
        if (kept.Count > MaxMarkers)
        {
            dropped += kept.Count - MaxMarkers;
            kept = kept.Take(MaxMarkers).ToList();
        }
        if (dropped > 0) note?.Invoke($"{Count(dropped, "marker")} with an invalid time {(dropped == 1 ? "was" : "were")} left out");
        if (renamed > 0) note?.Invoke($"{Count(renamed, "marker")} with a missing, repeated or overlong name or ID {(renamed == 1 ? "was" : "were")} fixed");
        return kept;
    }

    private static void RepairReview(SequenceEntry seq, Action<string> note)
    {
        if (ReviewRules.ValidCollection(seq.ReviewComments, seq.ReviewVersions, seq.ReviewSignoffs)) return;
        var before = (seq.ReviewComments?.Count ?? 0) + (seq.ReviewVersions?.Count ?? 0) +
            (seq.ReviewSignoffs?.Count ?? 0);
        var versionIds = new HashSet<string>(StringComparer.Ordinal);
        var versions = (seq.ReviewVersions ?? new List<ReviewVersion>())
            .Where(v => ReviewRules.ValidVersion(v) && versionIds.Add(v.Id))
            .Take(ReviewRules.MaxVersions).ToList();
        versionIds = versions.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
        var commentIds = new HashSet<string>(StringComparer.Ordinal);
        var comments = (seq.ReviewComments ?? new List<ReviewComment>())
            .Where(c => ReviewRules.ValidComment(c) && commentIds.Add(c.Id))
            .Take(ReviewRules.MaxComments).ToList();
        var signoffIds = new HashSet<string>(StringComparer.Ordinal);
        var signoffs = (seq.ReviewSignoffs ?? new List<ReviewSignoff>())
            .Where(s => ReviewRules.ValidSignoff(s) && signoffIds.Add(s.Id) && versionIds.Contains(s.VersionId))
            .Take(ReviewRules.MaxSignoffs).ToList();
        if (!ReviewRules.ValidCollection(comments, versions, signoffs))
        {
            comments.Clear();
            versions.Clear();
            signoffs.Clear();
        }
        seq.ReviewComments = comments;
        seq.ReviewVersions = versions;
        seq.ReviewSignoffs = signoffs;
        var removed = before - comments.Count - versions.Count - signoffs.Count;
        if (removed > 0)
            note($"{removed} review {(removed == 1 ? "comment, version or sign-off" : "comments, versions or sign-offs")} could not be read and {(removed == 1 ? "was" : "were")} left out");
    }

    private static void RepairMulticam(SequenceEntry seq, IReadOnlyDictionary<string, MediaEntry> media,
        Action<string> note)
    {
        if (seq.MulticamGroups is null)
        {
            seq.MulticamGroups = new List<MulticamGroup>();
            return;
        }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<MulticamGroup>(seq.MulticamGroups.Count);
        foreach (var group in seq.MulticamGroups)
        {
            var problem = MulticamProblem(group, media) ??
                (!ids.Add(group!.Id) ? "another group has the same ID" :
                 kept.Count >= MaxMulticamGroups ? "the sequence already has the most groups it can" : null);
            if (problem is null) kept.Add(group!);
            else note($"the multicam group “{group?.Name}” was left out because {problem}; its clips now play as ordinary clips");
        }
        seq.MulticamGroups = kept;
    }

    private static List<string> RepairMedia(MediaEntry item, IReadOnlySet<string> folderIds)
    {
        var fixes = new List<string>();
        void Fix(string what) { if (!fixes.Contains(what)) fixes.Add(what); }
        if ((item.OriginalPath?.Length ?? 0) > 4096) { item.OriginalPath = ""; Fix("original file path"); }
        if ((item.ConformedPath?.Length ?? 0) > 4096) { item.ConformedPath = ""; Fix("conformed file path"); }
        if (item.Width < 0 || item.Height < 0) { item.Width = 0; item.Height = 0; Fix("picture size"); }
        if (!ValidNonnegative(item.FramesPerSecond)) { item.FramesPerSecond = 0; Fix("frame rate"); }
        if (!ValidNonnegative(item.NominalFramesPerSecond)) { item.NominalFramesPerSecond = 0; Fix("frame rate"); }
        if (item.AudioSampleRate is < 0 or > 768000) { item.AudioSampleRate = 0; Fix("sample rate"); }
        if (Math.Abs(item.RotationDegrees) > 3600) { item.RotationDegrees = 0; Fix("rotation"); }
        string Short(string? text)
        {
            if ((text?.Length ?? 0) <= 128) return text ?? "";
            Fix("codec details");
            return text![..128];
        }
        item.VideoCodec = Short(item.VideoCodec);
        item.AudioCodec = Short(item.AudioCodec);
        item.PixelFormat = Short(item.PixelFormat);
        item.AudioChannelLayout = Short(item.AudioChannelLayout);
        item.SourceTimecode = Short(item.SourceTimecode);
        if (!SourceProcessingService.ValidGeneration(item.SourceGeneration))
        { item.SourceGeneration = Guid.NewGuid().ToString("N"); Fix("source recording generation"); }
        if (!SourceMediaSettings.IsValid(item.SourceSettings, item.DurationSeconds,
                item.HasVideo, item.HasAudio, item.AudioChannelLayout))
            item.SourceSettings = SourceMediaSettings.Repair(item.SourceSettings, item.DurationSeconds,
                item.HasVideo, item.HasAudio, item.AudioChannelLayout, Fix);
        if (item.SourceSettings?.Transcript is { } transcript && transcript.Generation != item.SourceGeneration)
        { item.SourceSettings = item.SourceSettings with { Transcript = null }; Fix("stale source transcript"); }
        if (item.Camera is not { IsValid: true }) { item.Camera = new(); Fix("camera metadata"); }
        if (!MediaColourInfo.IsValid(item.ColourInfo)) { item.ColourInfo = new MediaColourInfo(); Fix("colour information"); }
        if (item.BinId is null || (item.BinId.Length > 0 && !folderIds.Contains(item.BinId))) { item.BinId = ""; Fix("bin"); }
        if (item.Tags is null || item.Tags.Length > 1024) { item.Tags = (item.Tags ?? "")[..Math.Min(1024, item.Tags?.Length ?? 0)]; Fix("tags"); }
        if (item.Notes is null || item.Notes.Length > 4000) { item.Notes = (item.Notes ?? "")[..Math.Min(4000, item.Notes?.Length ?? 0)]; Fix("notes"); }
        if (item.Rating is < 0 or > 5) { item.Rating = 0; Fix("rating"); }
        if (!MediaOrganization.IsValidAsset(item.BinId, item.Tags, item.Rating, item.Notes,
                item.ContentSha256, item.FingerprintSize, item.FingerprintWriteTicks, folderIds))
        {
            item.ContentSha256 = "";
            item.FingerprintSize = 0;
            item.FingerprintWriteTicks = 0;
            Fix("duplicate-detection fingerprint");
        }
        return fixes;
    }

    private static void RepairClips(List<ClipEntry> clips, ClipContext context, string? sequenceName,
        HashSet<string> clipIds, List<string> notes)
    {
        var kept = new List<ClipEntry>(clips.Count);
        foreach (var clip in clips)
        {
            if (clip is null)
            {
                notes.Add($"An empty clip entry{(sequenceName is null ? "" : $" in “{sequenceName}”")} was left out.");
                continue;
            }
            var fixes = new List<string>();
            var removed = new List<string>();
            RepairClip(clip, context, fixes, removed);
            if (string.IsNullOrWhiteSpace(clip.Id) || !clipIds.Add(clip.Id))
            {
                clip.Id = NewId();
                clipIds.Add(clip.Id);
                fixes.Add("ID, which was missing or the same as another clip's");
            }
            var label = ClipLabel(clip, sequenceName);
            if (ClipProblem(clip, context) is { } problem)
            {
                notes.Add($"{label}: {problem}, so it was left out.");
                continue;
            }
            if (fixes.Count > 0 || removed.Count > 0)
                notes.Add($"{label}: " + string.Join("; ", new[]
                {
                    fixes.Count > 0 ? $"fixed its {JoinWords(fixes)}" : null,
                    removed.Count > 0 ? $"removed {JoinWords(removed)}" : null
                }.Where(part => part is not null)) + ".");
            kept.Add(clip);
        }
        if (kept.Count == clips.Count) return;
        clips.Clear();
        clips.AddRange(kept);
    }

    /// <summary>Bring a clip's settings back into range and drop its invalid masks, effects and keyframes.</summary>
    private static void RepairClip(ClipEntry clip, ClipContext context, List<string> fixes, List<string> removed)
    {
        void Fix(string what) { if (!fixes.Contains(what)) fixes.Add(what); }
        double Fixed(double value, double min, double max, double fallback, string what)
        {
            var repaired = Clamp(value, min, max, fallback);
            if (repaired != value) Fix(what);
            return repaired;
        }
        void Removed(int count, string noun) { if (count > 0) removed.Add($"{Count(count, "invalid " + noun)}"); }

        if (string.IsNullOrWhiteSpace(clip.Name)) { clip.Name = clip.Title is not null ? "Title" : "Clip"; Fix("name"); }
        if ((clip.MulticamGroupId?.Length ?? 0) > 128 || (clip.MulticamAngleId?.Length ?? 0) > 128 ||
            !ValidMulticamReference(clip, context))
        {
            // Without its group the clip is an ordinary clip of the same footage.
            clip.MulticamGroupId = "";
            clip.MulticamAngleId = "";
            Fix("multicam link");
        }
        if (clip.IsAdjustmentLayer) clip.AdjustmentStrength = Fixed(clip.AdjustmentStrength, 0, 1, 1, "adjustment strength");
        else if (clip.AdjustmentStrength != 1) { clip.AdjustmentStrength = 1; Fix("adjustment strength"); }
        clip.RotationDegrees = Fixed(clip.RotationDegrees, -180, 180, 0, "rotation");
        clip.Zoom = Fixed(clip.Zoom, .25, 4, 1, "zoom");
        clip.PositionX = Fixed(clip.PositionX, -960, 960, 0, "position");
        clip.PositionY = Fixed(clip.PositionY, -540, 540, 0, "position");
        clip.VolumeDb = Fixed(clip.VolumeDb, -60, 12, 0, "volume");
        clip.Opacity = Fixed(clip.Opacity, 0, 1, 1, "opacity");
        if (!Enum.IsDefined(clip.BlendMode) ||
            (clip.BlendMode != ClipBlendMode.Normal && (clip.IsAudio || clip.IsAdjustmentLayer)))
        {
            clip.BlendMode = ClipBlendMode.Normal;
            Fix("blend mode");
        }
        if (!Enum.IsDefined(clip.Fit) || (clip.IsAudio && clip.Fit != CanvasFit.Fit)) { clip.Fit = CanvasFit.Fit; Fix("canvas fit"); }
        if ((clip.LinkGroupId?.Length ?? 0) > 128) { clip.LinkGroupId = ""; Fix("link to other clips"); }
        if (!Enum.IsDefined(clip.EffectPreset)) { clip.EffectPreset = ClipEffectPreset.None; Fix("effect preset"); }
        if (!DialogueCleanupSettings.IsValid(clip.DialogueCleanup)) { clip.DialogueCleanup = new DialogueCleanupSettings(); Fix("dialogue cleanup"); }

        // Features a clip of this kind or source cannot use are turned off.
        var media = !string.IsNullOrEmpty(clip.MediaId) &&
            context.Media.TryGetValue(clip.MediaId, out var found) ? found : null;
        var stillOrNoVideo = media is not null &&
            (!media.HasVideo || GraphicOverlayService.IsImageFile(media.Path));
        var timed = ValidPositive(clip.Duration) && ValidNonnegative(clip.SourceIn);
        if (!ClipTimeRemap.IsValid(clip.TimeRemap) ||
            (clip.TimeRemap!.Enabled &&
             (clip.Title is not null || IsNested(clip) || clip.IsAdjustmentLayer ||
              !string.IsNullOrEmpty(clip.MulticamGroupId) ||
              (media is not null && timed && !RemapFitsSource(clip, media)))))
        {
            clip.TimeRemap = new ClipTimeRemap();
            Fix("time remapping");
        }
        var plainVideoOnly = clip.IsAudio || clip.Title is not null || IsNested(clip) ||
            clip.IsAdjustmentLayer || stillOrNoVideo;
        if (!VideoKeySettings.IsValid(clip.VideoKey) || (clip.VideoKey!.Mode != VideoKeyMode.Off && plainVideoOnly))
        {
            clip.VideoKey = new VideoKeySettings();
            Fix("keying");
        }
        if (!VideoStabilizationSettings.IsValid(clip.Stabilization) || (clip.Stabilization!.Enabled && plainVideoOnly))
        {
            clip.Stabilization = new VideoStabilizationSettings();
            Fix("stabilisation");
        }
        if (clip.IsAdjustmentLayer)
        {
            if (clip.RotationDegrees != 0 || clip.Zoom != 1 || clip.PositionX != 0 || clip.PositionY != 0)
            {
                (clip.RotationDegrees, clip.Zoom, clip.PositionX, clip.PositionY) = (0, 1, 0, 0);
                Fix("transform, which adjustment layers cannot have");
            }
            if (clip.VolumeDb != 0 || clip.AudioTransition != AudioTransitionKind.None ||
                clip.AudioFadeIn != 0 || clip.AudioFadeOut != 0)
            {
                (clip.VolumeDb, clip.AudioTransition, clip.AudioFadeIn, clip.AudioFadeOut) =
                    (0, AudioTransitionKind.None, 0, 0);
                Fix("audio settings, which adjustment layers cannot have");
            }
        }

        var caption = clip.Title?.Layout == TitleLayout.Caption;
        if (clip.CaptionWords is null) clip.CaptionWords = new List<CaptionWordTiming>();
        else if (clip.CaptionWords.Count > 0 &&
            (!caption || !CaptionWordTiming.Valid(clip.CaptionWords, clip.Duration)))
        {
            clip.CaptionWords = new List<CaptionWordTiming>();
            Fix("caption word timings");
        }
        if ((clip.CaptionSpeaker?.Length ?? 0) > 64) { clip.CaptionSpeaker = clip.CaptionSpeaker![..64]; Fix("caption speaker"); }
        if (clip.CaptionPreset is < 0 or > 5) { clip.CaptionPreset = 0; Fix("caption style"); }
        if ((clip.CaptionGroupId?.Length ?? 0) > 64 || (clip.CaptionGroupId is { Length: > 0 } && !caption))
        {
            clip.CaptionGroupId = "";
            Fix("caption group");
        }

        if (clip.Masks is null) clip.Masks = new List<ClipMask>();
        else if (clip.Masks.Count > 0)
        {
            var before = clip.Masks.Count;
            bool still=context.Media.TryGetValue(clip.MediaId,out var maskAsset) && GraphicOverlayService.IsImageFile(maskAsset.Path);
            for(int i=0;i<clip.Masks.Count;i++)
            {
                var mask=clip.Masks[i];
                if(mask?.DenseMatte is { } legacy && DenseSubjectCodec.IsLegacy(legacy) &&
                    DenseSubjectCodec.BindLegacy(legacy,clip.MediaId,clip.SourceIn,clip.Duration,still,
                        clip.TimeRemap.Enabled,clip.Stabilization.Enabled,context.FramesPerSecond) is { } bound)
                {
                    clip.Masks[i]=mask with { DenseMatte=bound };
                    Fix("legacy AI matte bound to retained source interval; reanalyse if source was previously edited");
                }
            }
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var pinSeen=false;
            clip.Masks = clip.IsAudio ? new List<ClipMask>() : clip.Masks
                .Where(mask => ClipMask.IsValid(mask, clip.Duration) && ids.Add(mask.Id))
                .Where(mask=>mask.DenseMatte is not { } matte || DenseSubjectCodec.SourceCompatible(matte,
                    clip.MediaId,clip.SourceIn,clip.Duration,still,clip.TimeRemap.Enabled,clip.Stabilization.Enabled))
                .Where(mask=>mask.Application!=MaskApplication.CornerPin ||
                    (!clip.IsAdjustmentLayer && !pinSeen && (pinSeen=true)))
                .Take(ClipMask.MaxPerClip).ToList();
            Removed(before - clip.Masks.Count, "mask");
        }
        if (clip.EffectStack is null) clip.EffectStack = new List<StackEffect>();
        else if (clip.EffectStack.Count > 0)
        {
            var before = clip.EffectStack.Count;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            clip.EffectStack = clip.EffectStack
                .Where(effect => StackEffectRules.IsValid(effect, clip.IsAudio) && ids.Add(effect.Id))
                .Take(StackEffectRules.MaxPerClip).ToList();
            Removed(before - clip.EffectStack.Count, "effect");
        }
        if (clip.Vst3Effects is null) clip.Vst3Effects = new List<Vst3EffectInstance>();
        else if (clip.Vst3Effects.Count > 0)
        {
            var before = clip.Vst3Effects.Count;
            clip.Vst3Effects = Vst3EffectRules.Repair(clip.Vst3Effects)!;
            Removed(before - clip.Vst3Effects.Count, "VST3 effect");
        }
        if (clip.Grade is not null && (!ColorGrade.IsValid(clip.Grade) || (clip.IsAudio && !clip.Grade.IsNeutral)))
        {
            clip.Grade = null;
            Fix("colour grade");
        }

        if (!Enum.IsDefined(clip.VideoTransition) ||
            (clip.IsAdjustmentLayer && !ProfessionalTransitionLibrary.AllowedOnAdjustmentLayer(clip.VideoTransition)) ||
            (clip.IsAudio && ProfessionalTransitionLibrary.IsProfessional(clip.VideoTransition)))
        {
            clip.VideoTransition = VideoTransitionKind.None;
            Fix("video transition");
        }
        if (!Enum.IsDefined(clip.VideoTransitionEasing) || clip.VideoTransitionEasing == KeyframeEasing.Bezier) { clip.VideoTransitionEasing = KeyframeEasing.Linear; Fix("video transition"); }
        clip.VideoTransitionSoftness = Fixed(clip.VideoTransitionSoftness, 0, .25, 0, "video transition");
        if (!Enum.IsDefined(clip.AudioTransition)) { clip.AudioTransition = AudioTransitionKind.None; Fix("audio transition"); }
        (clip.VideoFadeIn, clip.VideoFadeOut) = FitFades(clip.VideoFadeIn, clip.VideoFadeOut, clip.Duration, () => Fix("video fades"));
        (clip.AudioFadeIn, clip.AudioFadeOut) = FitFades(clip.AudioFadeIn, clip.AudioFadeOut, clip.Duration, () => Fix("audio fades"));

        if (clip.Keyframes is { Count: > 0 })
        {
            var before = clip.Keyframes.Count;
            var slots = new HashSet<(ClipKeyframeProperty, long)>();
            clip.Keyframes = clip.Keyframes
                .Where(keyframe => KeyframeProblem(clip, keyframe) is null && slots.Add(KeyframeSlot(keyframe)))
                .Take(MaxKeyframes).ToList();
            Removed(before - clip.Keyframes.Count, "keyframe");
        }
    }

    /// <summary>Fade lengths that are not negative and together fit in the clip, keeping their proportions.</summary>
    private static (double In, double Out) FitFades(double fadeIn, double fadeOut, double duration, Action changed)
    {
        var (fixedIn, fixedOut) = (ValidNonnegative(fadeIn) ? fadeIn : 0, ValidNonnegative(fadeOut) ? fadeOut : 0);
        if (ValidPositive(duration) && fixedIn + fixedOut > duration + 1e-6)
        {
            var scale = duration / (fixedIn + fixedOut);
            (fixedIn, fixedOut) = (fixedIn * scale, fixedOut * scale);
        }
        if (fixedIn != fadeIn || fixedOut != fadeOut) changed();
        return (fixedIn, fixedOut);
    }

    private static double RepairPlayhead(double seconds) => ValidNonnegative(seconds) ? seconds : 0;

    private static double RepairZoom(double pixelsPerSecond) =>
        TimelineZoom.IsValid(pixelsPerSecond) ? pixelsPerSecond
            : Clamp(pixelsPerSecond, TimelineZoom.Min, TimelineZoom.Max, new ProjectFile().ZoomPixelsPerSecond);

    private static double RepairDockWidth(double width, double fallback) =>
        ValidDockWidth(width) ? width : Clamp(width, 150, 5000, fallback);

    private static double Clamp(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static string NewId() => Guid.NewGuid().ToString("N");

    private static string Count(int count, string noun) => $"{count} {noun}{(count == 1 ? "" : "s")}";

    private static string JoinWords(IReadOnlyList<string> items) => items.Count switch
    {
        0 => "",
        1 => items[0],
        _ => string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1]
    };
}
