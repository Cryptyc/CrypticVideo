using System.Collections.ObjectModel;
using CrypticVideo.Services;

namespace CrypticVideo.Models;

public sealed class MediaAsset
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string FilePath { get; init; } = "";
    public string Name => Path.GetFileName(FilePath);
    public string Kind => Path.GetExtension(FilePath).ToUpperInvariant().TrimStart('.');
    public bool IsStillImage => GraphicOverlayService.IsImageFile(FilePath);
    public bool IsMissing => !File.Exists(FilePath);
    public double DurationSeconds { get; init; }
    public bool HasVideo { get; init; }
    public bool HasAudio { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public double FramesPerSecond { get; init; }
    public override string ToString() => $"{Name}  •  {DurationSeconds:0.00}s{(IsMissing ? "  •  MISSING" : "")}";
}

/// <summary>
/// Immutable snapshot: a decoder can use the exact values selected when
/// playback or seeking begins, even while the editor changes other clips.
/// X/Y coordinates are preview pixels measured from the centred image.
/// </summary>

public enum ColorLook { Neutral, Cinematic, Warm, Cool, Vintage, Punchy, Custom }

/// <summary>
/// Immutable, non-destructive clip-local colour correction values.
/// Exposure is in stops; contrast, saturation and gamma are multipliers.
/// Temperature, tint and tone controls are normalized -1 to +1.
/// </summary>
public sealed record ColorGrade(
    double Exposure = 0, double Contrast = 1, double Saturation = 1,
    double Gamma = 1, double Temperature = 0, double Tint = 0,
    double Shadows = 0, double Highlights = 0, double Vibrance = 0,
    bool Enabled = true, ColorLook Look = ColorLook.Neutral,
    RgbCurves? Curves = null, ThreeWayWheels? Wheels = null,
    string? CubeLutPath = null)
{
    // Runtime-only flag: avoid duplicating a derived value in project JSON.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsNeutral => !Enabled ||
        (Math.Abs(Exposure) < 1e-6 && Math.Abs(Contrast - 1) < 1e-6 &&
         Math.Abs(Saturation - 1) < 1e-6 && Math.Abs(Gamma - 1) < 1e-6 &&
         Math.Abs(Temperature) < 1e-6 && Math.Abs(Tint) < 1e-6 &&
         Math.Abs(Shadows) < 1e-6 && Math.Abs(Highlights) < 1e-6 &&
         Math.Abs(Vibrance) < 1e-6 &&
         (Curves?.IsNeutral ?? true) && (Wheels?.IsNeutral ?? true) &&
         string.IsNullOrEmpty(CubeLutPath));

    public static ColorGrade FromLook(ColorLook look, bool enabled = true) =>
        look switch
        {
            ColorLook.Cinematic => new(Exposure: -0.1, Contrast: 1.18,
                Saturation: 0.90, Gamma: 0.96, Temperature: -0.16,
                Shadows: -0.09, Highlights: -0.08, Vibrance: 0.14,
                Enabled: enabled, Look: look),
            ColorLook.Warm => new(Temperature: 0.40, Tint: 0.07,
                Saturation: 1.10, Vibrance: 0.12, Enabled: enabled, Look: look),
            ColorLook.Cool => new(Temperature: -0.40, Tint: -0.04,
                Saturation: 0.94, Enabled: enabled, Look: look),
            ColorLook.Vintage => new(Contrast: 0.89, Saturation: 0.74,
                Gamma: 1.10, Temperature: 0.25, Shadows: 0.08,
                Highlights: -0.14, Enabled: enabled, Look: look),
            ColorLook.Punchy => new(Contrast: 1.30, Saturation: 1.18,
                Shadows: -0.06, Vibrance: 0.24,
                Enabled: enabled, Look: look),
            _ => new(Enabled: enabled, Look: look)
        };

    public static bool IsValid(ColorGrade? grade)
    {
        if (grade is null || !Enum.IsDefined(grade.Look)) return false;
        static bool In(double value, double min, double max) =>
            double.IsFinite(value) && value >= min && value <= max;
        return In(grade.Exposure, -2, 2) &&
            In(grade.Contrast, 0.5, 1.5) &&
            In(grade.Saturation, 0, 2) &&
            In(grade.Gamma, 0.5, 2) &&
            In(grade.Temperature, -1, 1) &&
            In(grade.Tint, -1, 1) &&
            In(grade.Shadows, -1, 1) &&
            In(grade.Highlights, -1, 1) &&
            In(grade.Vibrance, -1, 1) &&
            (grade.Curves is null || RgbCurves.IsValid(grade.Curves)) &&
            (grade.Wheels is null || ThreeWayWheels.IsValid(grade.Wheels)) &&
            (grade.CubeLutPath is null ||
             (grade.CubeLutPath.Length is > 0 and <= 1024 &&
              Path.GetExtension(grade.CubeLutPath).Equals(".cube",
                  StringComparison.OrdinalIgnoreCase)));
    }
}

public sealed record ClipEffects(
    double RotationDegrees = 0,
    double Zoom = 1,
    double PositionX = 0,
    double PositionY = 0,
    double VolumeDb = 0,
    ClipEffectPreset EffectPreset = ClipEffectPreset.None,
    double Opacity = 1, ColorGrade? Grade = null,
    IReadOnlyList<StackEffect>? EffectStack = null,
    IReadOnlyList<ClipMask>? Masks = null)
{
    public bool HasVideoTransform => Math.Abs(RotationDegrees) > 0.0001 ||
                                     Math.Abs(Zoom - 1) > 0.0001 ||
                                     Math.Abs(PositionX) > 0.0001 ||
                                     Math.Abs(PositionY) > 0.0001 ||
                                     EffectPreset != ClipEffectPreset.None ||
                                     Math.Abs(Opacity - 1) > 0.0001 ||
                                     Grade is { IsNeutral: false } ||
                                     EffectStack?.Any(effect => effect.Enabled) == true ||
                                     Masks?.Any(mask => mask.Enabled) == true;
}

public enum ClipEffectPreset
{
    None,
    Grayscale,
    Sepia,
    Blur,
    Sharpen
}

/// <summary>Non-destructive title/lower-third data, embedded directly in a project.</summary>
public enum TitleLayout { Center, LowerThird, Top }

/// <summary>
/// Font size and anchors are expressed in a 1920x1080 title canvas. Clip
/// transform, opacity and fade envelopes are handled by the normal renderer.
/// Immutable so Undo and clipboard snapshots cannot share editable state.
/// </summary>
public sealed record TitleGraphic(
    string Text = "Your title",
    string FontFamily = "Arial",
    double FontSize = 92,
    bool Bold = true,
    string Color = "#FFFFFFFF",
    string OutlineColor = "#D9000000",
    double OutlineWidth = 4,
    string ShadowColor = "#99000000",
    double ShadowX = 5,
    double ShadowY = 6,
    double ShadowBlur = 3,
    TitleLayout Layout = TitleLayout.Center,
    string PanelColor = "#AA101726");

public enum ClipKeyframeProperty
{
    Rotation,
    Zoom,
    PositionX,
    PositionY,
    VolumeDb
}

public enum VideoTransitionKind
{
    None,
    Dissolve,
    FadeThroughBlack
}

/// <summary>
/// Automation points in SEQUENCE time (not clip-local time). A new immutable
/// collection is used for each edit, so timeline undo snapshots remain safe.
/// </summary>
public sealed record AudioAutomationPoint(double Time, double Value);

/// <summary>Immutable, non-destructive channel strip for a timeline track.</summary>
public sealed record AudioTrackSettings(
    bool Mute = false,
    bool Solo = false,
    double GainDb = 0,
    double Pan = 0,
    double EqLowDb = 0,
    double EqMidDb = 0,
    double EqHighDb = 0,
    bool CompressorEnabled = false,
    double CompressorThresholdDb = -18,
    double CompressorRatio = 3,
    bool NoiseReductionEnabled = false,
    double NoiseReductionDb = 12,
    IReadOnlyList<AudioAutomationPoint>? GainAutomation = null,
    IReadOnlyList<AudioAutomationPoint>? PanAutomation = null,
    // Music on A2 (track 3) is reduced when A1 (track 4) has dialogue.
    // The sidechain is routed after each track's EQ/compression.
    bool DuckingEnabled = false,
    double DuckThresholdDb = -32,
    double DuckRatio = 6,
    double DuckAttackMs = 80,
    double DuckReleaseMs = 450);

/// <summary>Master bus: the same loudness target is used for preview/export.</summary>
public sealed record MasterAudioSettings(
    double GainDb = 0,
    bool LimiterEnabled = true,
    double LimiterCeilingDb = -1,
    bool LoudnessNormalizeEnabled = false,
    double TargetLufs = -16,
    double TruePeakDb = -1.5);

public enum AudioTransitionKind
{
    None,
    Fade,
    Crossfade
}

/// <summary>
/// How the segment *leaving* a keyframe interpolates toward the following point.
/// Linear is the default for projects created before visual curve editing.
/// </summary>
public enum KeyframeEasing
{
    Linear,
    EaseIn,
    EaseOut,
    EaseInOut,
    Hold
}

/// <summary>Time in seconds relative to the start of the timeline clip.</summary>
public sealed record ClipKeyframe(
    ClipKeyframeProperty Property, double Time, double Value,
    KeyframeEasing Easing = KeyframeEasing.Linear);

public sealed class TimelineClip
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "";
    public string MediaId { get; init; } = "";
    /// <summary>A sequence reference is independent of MediaId and Title.</summary>
    public string? SourceSequenceId { get; init; }
    public int TrackIndex { get; set; }
    public double Start { get; set; }
    public double Duration { get; set; }
    public double SourceIn { get; set; }
    public bool IsAudio { get; init; }
    public string LinkGroupId { get; set; } = "";
    public TitleGraphic? Title { get; set; }

    // Properties are non-destructive and belong to each timeline instance.
    // Splitting copies them into both resulting clip segments.
    public double RotationDegrees { get; set; }
    public double Zoom { get; set; } = 1;
    public double PositionX { get; set; }
    public double PositionY { get; set; }
    public double VolumeDb { get; set; }
    public ClipEffectPreset EffectPreset { get; set; }
    public double Opacity { get; set; } = 1;
    public ColorGrade Grade { get; set; } = new();
    /// <summary>Non-destructive ordered filters, including multiple instances of a kind.</summary>
    public List<StackEffect> EffectStack { get; } = new();
    public List<ClipMask> Masks { get; } = new();
    public VideoTransitionKind VideoTransition { get; set; }
    public double VideoFadeIn { get; set; }
    public double VideoFadeOut { get; set; }
    public AudioTransitionKind AudioTransition { get; set; }
    public double AudioFadeIn { get; set; }
    public double AudioFadeOut { get; set; }
    public List<ClipKeyframe> Keyframes { get; } = new();

    public double EffectValue(ClipKeyframeProperty property, double clipTime) =>
        ClipKeyframeMath.Evaluate(GetEffects(),
            Keyframes, property, clipTime);

    public ClipEffects GetEffectsAt(double clipTime)
    {
        var opacity = Opacity;
        if (VideoTransition != VideoTransitionKind.None)
        {
            if (VideoFadeIn > 0)
                opacity *= Math.Clamp(clipTime / VideoFadeIn, 0, 1);
            if (VideoFadeOut > 0)
                opacity *= Math.Clamp((Duration - clipTime) / VideoFadeOut, 0, 1);
        }
        return new ClipEffects(
            EffectValue(ClipKeyframeProperty.Rotation, clipTime),
            EffectValue(ClipKeyframeProperty.Zoom, clipTime),
            EffectValue(ClipKeyframeProperty.PositionX, clipTime),
            EffectValue(ClipKeyframeProperty.PositionY, clipTime),
            EffectValue(ClipKeyframeProperty.VolumeDb, clipTime),
            EffectPreset, Math.Clamp(opacity, 0, 1), Grade,
            EffectStack.ToArray(), Masks.Select(m => m with { Track = m.Track?.ToArray() }).ToArray());
    }

    public void SetKeyframe(ClipKeyframeProperty property, double time, double value,
        KeyframeEasing? easing = null)
    {
        time = Math.Clamp(time, 0, Duration);
        var existing = Keyframes.FirstOrDefault(k => k.Property == property &&
            Math.Abs(k.Time - time) < 1.0 / 60);
        if (existing is not null) Keyframes.Remove(existing);
        Keyframes.Add(new ClipKeyframe(property, time,
            ClipKeyframeMath.ClampValue(property, value),
            easing ?? existing?.Easing ?? KeyframeEasing.Linear));
        Keyframes.Sort((a, b) => a.Time.CompareTo(b.Time));
    }

    /// <summary>Moves one point without crossing another keyframe of the
    /// same property; preserves outgoing easing and the other properties.</summary>
    public ClipKeyframe MoveKeyframe(ClipKeyframe point, double newTime, double newValue,
        int framesPerSecond = 30)
    {
        if (!Keyframes.Contains(point)) return point;
        var neighbours = Keyframes.Where(k => k.Property == point.Property &&
            !ReferenceEquals(k, point) && k != point).OrderBy(k => k.Time).ToArray();
        var frame = 1.0 / Math.Max(1, framesPerSecond);
        var previous = neighbours.LastOrDefault(k => k.Time < point.Time);
        var next = neighbours.FirstOrDefault(k => k.Time > point.Time);
        var minimum = previous is null ? 0 : previous.Time + frame;
        var maximum = next is null ? Duration : next.Time - frame;
        var time = Math.Round(Math.Clamp(newTime, minimum, Math.Max(minimum, maximum)) *
            framesPerSecond) / framesPerSecond;
        time = Math.Clamp(time, minimum, Math.Max(minimum, maximum));
        var moved = point with
        {
            Time = time,
            Value = ClipKeyframeMath.ClampValue(point.Property, newValue)
        };
        Keyframes.Remove(point);
        Keyframes.Add(moved);
        Keyframes.Sort((a, b) => a.Time.CompareTo(b.Time));
        return moved;
    }

    public bool RemoveKeyframe(ClipKeyframeProperty property, double time) =>
        Keyframes.RemoveAll(k => k.Property == property && Math.Abs(k.Time - time) < 1.0 / 60) > 0;

    public ClipEffects GetEffects() => new(RotationDegrees, Zoom, PositionX, PositionY,
        VolumeDb, EffectPreset, Opacity, Grade, EffectStack.ToArray(),
        Masks.Select(m => m with { Track = m.Track?.ToArray() }).ToArray());

    public void ResetEffects()
    {
        RotationDegrees = 0;
        Zoom = 1;
        PositionX = 0;
        PositionY = 0;
        VolumeDb = 0;
        EffectPreset = ClipEffectPreset.None;
        Opacity = 1;
        Grade = new();
        EffectStack.Clear();
        Masks.Clear();
        VideoTransition = VideoTransitionKind.None;
        VideoFadeIn = VideoFadeOut = 0;
        AudioTransition = AudioTransitionKind.None;
        AudioFadeIn = AudioFadeOut = 0;
        Keyframes.Clear();
    }

    public TimelineClip Copy(double start, double duration, double sourceIn)
    {
        var copy = new TimelineClip
        {
            Name = Name, MediaId = MediaId, SourceSequenceId = SourceSequenceId,
            TrackIndex = TrackIndex,
            Start = start, Duration = duration, SourceIn = sourceIn, IsAudio = IsAudio,
            LinkGroupId = LinkGroupId, Title = Title,
            RotationDegrees = RotationDegrees, Zoom = Zoom,
            PositionX = PositionX, PositionY = PositionY, VolumeDb = VolumeDb,
            EffectPreset = EffectPreset, Opacity = Opacity, Grade = Grade,
            VideoTransition = VideoTransition, VideoFadeIn = VideoFadeIn, VideoFadeOut = VideoFadeOut,
            AudioTransition = AudioTransition, AudioFadeIn = AudioFadeIn, AudioFadeOut = AudioFadeOut
        };
        copy.Keyframes.AddRange(Keyframes);
        copy.EffectStack.AddRange(EffectStack);
        copy.Masks.AddRange(Masks.Select(m => m with { Track = m.Track?.ToArray() }));
        return copy;
    }

    public void ClampTransitionsToDuration(double duration)
    {
        // Each pair of fades must fit inside a shortened clip. Choosing to
        // preserve the incoming transition first matches the trim workflow.
        VideoFadeIn = Math.Clamp(VideoFadeIn, 0, duration);
        VideoFadeOut = Math.Clamp(VideoFadeOut, 0, duration - VideoFadeIn);
        AudioFadeIn = Math.Clamp(AudioFadeIn, 0, duration);
        AudioFadeOut = Math.Clamp(AudioFadeOut, 0, duration - AudioFadeIn);
    }

    /// <summary>Preserve interpolation at the split boundary while shifting
    /// right-hand keyframes to their new clip-relative time origin.</summary>
    public void KeepKeyframesInRange(double from, double to)
    {
        var original = Keyframes.ToArray();
        var effects = GetEffects();
        var rebased = Enum.GetValues<ClipKeyframeProperty>()
            .SelectMany(property => ClipKeyframeMath.CropAndRebase(
                effects, original, property, from, to))
            .OrderBy(k => k.Time).ToArray();
        Keyframes.Clear();
        Keyframes.AddRange(rebased);
        for (var i = 0; i < Masks.Count; i++)
            Masks[i] = Masks[i].Crop(from, to);
    }
}

/// <summary>A named, frame-aligned sequence marker.</summary>
public sealed record TimelineMarker(string Id, double Time, string Name);

/// <summary>
/// A named timeline with its own edits, mixer, markers, playhead and zoom.
/// Media stays shared at project scope. Sequence IDs remain stable on rename.
/// </summary>
public sealed class EditorSequence
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Sequence";
    public ObservableCollection<TimelineClip> Clips { get; } = new();
    public double PlayheadSeconds { get; set; }
    public double ZoomPixelsPerSecond { get; set; } = 24;
    public bool[] LockedTracks { get; set; } = new bool[5];
    public List<TimelineMarker> Markers { get; } = new();
    public AudioTrackSettings[] AudioTracks { get; set; } =
        Enumerable.Range(0, 5).Select(_ => new AudioTrackSettings()).ToArray();
    public MasterAudioSettings MasterAudio { get; set; } = new();

    public double DurationSeconds => Clips.Select(clip => clip.Start + clip.Duration)
        .DefaultIfEmpty(0).Max();

    public override string ToString() => Name;
}

public sealed class EditorProject
{
    public ObservableCollection<MediaAsset> Media { get; } = new();
    public ObservableCollection<EditorSequence> Sequences { get; } = new();

    private string _activeSequenceId = "";
    public string ActiveSequenceId => _activeSequenceId;
    public EditorSequence ActiveSequence => Sequences.First(seq => seq.Id == _activeSequenceId);

    public EditorProject()
    {
        var first = new EditorSequence { Name = "Sequence 01" };
        Sequences.Add(first);
        _activeSequenceId = first.Id;
    }

    public EditorSequence CreateSequence(string name)
    {
        if (Sequences.Count >= 128)
            throw new InvalidOperationException("A project supports at most 128 sequences.");
        name = name.Trim();
        if (name.Length is < 1 or > 128)
            throw new ArgumentException("Sequence names must be 1–128 characters.", nameof(name));
        var sequence = new EditorSequence { Name = name };
        Sequences.Add(sequence);
        return sequence;
    }

    public void SelectSequence(string id)
    {
        if (!Sequences.Any(seq => seq.Id == id))
            throw new ArgumentException("Unknown sequence ID.", nameof(id));
        _activeSequenceId = id;
    }

    /// <summary>
    /// A reference from the destination to the source is forbidden if the
    /// source already depends on the destination. This guards direct and
    /// indirect cycles before they reach the recursive FFmpeg graph.
    /// </summary>
    public bool CanNest(string sourceId, string destinationId)
    {
        if (!Sequences.Any(s => s.Id == sourceId) ||
            !Sequences.Any(s => s.Id == destinationId) ||
            sourceId == destinationId)
            return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool ReachesDestination(string id)
        {
            if (id == destinationId) return true;
            if (!seen.Add(id)) return false;
            var sequence = Sequences.FirstOrDefault(s => s.Id == id);
            return sequence is not null && sequence.Clips.Any(c =>
                !string.IsNullOrEmpty(c.SourceSequenceId) &&
                ReachesDestination(c.SourceSequenceId!));
        }
        return !ReachesDestination(sourceId);
    }

    private bool SequenceHasAudio(EditorSequence sequence)
    {
        // A source can carry audio as an explicit A1/A2 clip, as embedded
        // unlinked audio in a video asset, or through another nested clip.
        return sequence.Clips.Any(clip =>
            clip.IsAudio ||
            (!string.IsNullOrEmpty(clip.MediaId) &&
             Media.Any(asset => asset.Id == clip.MediaId && asset.HasAudio) &&
             (string.IsNullOrEmpty(clip.LinkGroupId) ||
              !sequence.Clips.Any(other => other.IsAudio &&
                  other.LinkGroupId == clip.LinkGroupId))) ||
            (!string.IsNullOrEmpty(clip.SourceSequenceId) &&
             Sequences.FirstOrDefault(child =>
                 child.Id == clip.SourceSequenceId) is { } nested &&
             SequenceHasAudio(nested)));
    }

    public TimelineClip AddSequenceToTimeline(EditorSequence source,
        int track = 2, double? start = null)
    {
        if (track is < 0 or > 4 || LockedTracks[track])
            throw new InvalidOperationException("Choose an unlocked video or audio track.");
        if (!CanNest(source.Id, ActiveSequenceId))
            throw new InvalidOperationException("Nesting this sequence would create a cycle.");
        var duration = source.DurationSeconds;
        if (!double.IsFinite(duration) || duration <= 0)
            throw new InvalidOperationException("Add clips to the source sequence before nesting it.");

        var hasAudio = SequenceHasAudio(source);
        if (track < 3 && !source.Clips.Any(clip => !clip.IsAudio))
            throw new InvalidOperationException("The source sequence has no video.");
        if (track >= 3 && !hasAudio)
            throw new InvalidOperationException("The source sequence contains no audio track clips.");
        if (track < 3 && hasAudio && LockedTracks[track == 2 ? 4 : 3])
            throw new InvalidOperationException("Unlock the paired audio track before nesting.");

        var at = start ?? Clips.Where(c => c.TrackIndex == track)
            .Select(c => c.Start + c.Duration).DefaultIfEmpty(0).Max();
        if (!double.IsFinite(at)) throw new ArgumentOutOfRangeException(nameof(start));
        at = Math.Round(Math.Max(0, at) * FrameRate,
            MidpointRounding.AwayFromZero) / FrameRate;

        var group = track < 3 && hasAudio ? Guid.NewGuid().ToString("N") : "";
        var clip = new TimelineClip
        {
            Name = source.Name,
            SourceSequenceId = source.Id,
            TrackIndex = track, Start = at, Duration = duration,
            IsAudio = track >= 3, LinkGroupId = group
        };
        Clips.Add(clip);
        if (track < 3 && hasAudio)
        {
            Clips.Add(new TimelineClip
            {
                Name = source.Name + " (audio)", SourceSequenceId = source.Id,
                TrackIndex = track == 2 ? 4 : 3, Start = at, Duration = duration,
                IsAudio = true, LinkGroupId = group
            });
        }
        return clip;
    }

    // Compatibility facade: all existing timeline, editing and playback
    // services work against whichever sequence is currently active.
    public ObservableCollection<TimelineClip> Clips => ActiveSequence.Clips;
    public double PlayheadSeconds
    {
        get => ActiveSequence.PlayheadSeconds;
        set => ActiveSequence.PlayheadSeconds = value;
    }
    public double ZoomPixelsPerSecond
    {
        get => ActiveSequence.ZoomPixelsPerSecond;
        set => ActiveSequence.ZoomPixelsPerSecond = value;
    }
    public int FrameRate => 30;
    public string ProjectName { get; set; } = "Untitled Project";
    public bool[] LockedTracks
    {
        get => ActiveSequence.LockedTracks;
        set => ActiveSequence.LockedTracks = value;
    }
    public List<TimelineMarker> Markers => ActiveSequence.Markers;
    public AudioTrackSettings[] AudioTracks
    {
        get => ActiveSequence.AudioTracks;
        set => ActiveSequence.AudioTracks = value;
    }
    public MasterAudioSettings MasterAudio
    {
        get => ActiveSequence.MasterAudio;
        set => ActiveSequence.MasterAudio = value;
    }

    public void AddImportedMedia(MediaAsset asset)
    {
        if (Media.Any(m => string.Equals(m.FilePath, asset.FilePath, StringComparison.OrdinalIgnoreCase))) return;
        Media.Add(asset);
    }

    /// <summary>
    /// Insert a media asset into a specific video (0-2) or audio (3-4) track.
    /// A null start appends to that track; explicit starts preserve gaps and
    /// intentionally permit overlaps, which are edited in a later milestone.
    /// </summary>
    public TimelineClip AddToTimeline(MediaAsset asset, int track = 2, double? start = null)
    {
        if (track is < 0 or > 4)
            throw new ArgumentOutOfRangeException(nameof(track));
        if (LockedTracks[track])
            throw new InvalidOperationException("Unlock the destination track before inserting media.");
        var audioTrack = track >= 3;
        if (audioTrack ? !asset.HasAudio : !asset.HasVideo)
            throw new ArgumentException("The selected media has no compatible stream for this track.", nameof(asset));
        if (!double.IsFinite(asset.DurationSeconds) || asset.DurationSeconds <= 0)
            throw new ArgumentException("The selected media has no valid duration.", nameof(asset));

        var appendTime = Clips.Where(c => c.TrackIndex == track)
            .Select(c => c.Start + c.Duration).DefaultIfEmpty(0).Max();
        var placement = start ?? appendTime;
        if (!double.IsFinite(placement))
            throw new ArgumentOutOfRangeException(nameof(start));
        placement = Math.Round(Math.Max(0, placement) * FrameRate,
            MidpointRounding.AwayFromZero) / FrameRate;
        var clip = new TimelineClip
        {
            Name = asset.Name,
            MediaId = asset.Id,
            TrackIndex = track,
            Start = placement,
            Duration = asset.IsStillImage ? 5 : asset.DurationSeconds,
            IsAudio = audioTrack
        };
        Clips.Add(clip);
        return clip;
    }

    /// <summary>
    /// Video with embedded audio creates a linked video/audio pair, aligned to
    /// the same sequence time. The audio clip is an editable timeline
    /// representation; the preview currently plays audio from its video source.
    /// Dropping onto an audio track instead creates audio only.
    /// </summary>
    public TimelineClip AddLinkedToTimeline(MediaAsset asset, int track = 2, double? start = null)
    {
        if (track < 3 && asset.HasAudio && LockedTracks[track == 2 ? 4 : 3])
            throw new InvalidOperationException("Unlock the linked audio track before inserting media.");
        var primary = AddToTimeline(asset, track, start);
        if (track < 3 && asset.HasAudio)
        {
            var group = Guid.NewGuid().ToString("N");
            primary.LinkGroupId = group;
            var audioTrack = track == 2 ? 4 : 3;
            var audio = AddToTimeline(asset, audioTrack, primary.Start);
            audio.Duration = primary.Duration;
            audio.LinkGroupId = group;
        }
        return primary;
    }

    public TimelineClip AddTitle(TitleGraphic graphic, int track = 0,
        double? start = null)
    {
        if (track is < 0 or > 2)
            throw new ArgumentOutOfRangeException(nameof(track));
        if (LockedTracks[track])
            throw new InvalidOperationException("Unlock the destination track before inserting a title.");
        var last = Clips.Where(c => c.TrackIndex == track)
            .Select(c => c.Start + c.Duration).DefaultIfEmpty(0).Max();
        var clip = new TimelineClip
        {
            Name = graphic.Layout == TitleLayout.LowerThird ? "Lower third" : "Title",
            TrackIndex = track, Start = Math.Max(0, start ?? last),
            Duration = 5, Title = graphic
        };
        Clips.Add(clip);
        return clip;
    }

    public bool SplitAt(string? selectedClipId, double time)
    {
        var clip = Clips.FirstOrDefault(c => c.Id == selectedClipId);
        if (clip is null || time <= clip.Start + 0.05 || time >= clip.Start + clip.Duration - 0.05) return false;
        if (LockedTracks[clip.TrackIndex]) return false;
        var offset = time - clip.Start;
        var right = clip.Copy(time, clip.Duration - offset, clip.SourceIn + offset);
        right.KeepKeyframesInRange(offset, clip.Duration);
        clip.KeepKeyframesInRange(0, offset);
        clip.Duration = offset;
        Clips.Add(right);
        return true;
    }
}
