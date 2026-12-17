using System.Collections.ObjectModel;
using CrypticVideo.Services;

namespace CrypticVideo.Models;

public sealed class MediaAsset
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string FilePath { get; init; } = "";
    /// <summary>Original camera/source file retained when a conformed
    /// editing copy is activated. Empty for never-conformed assets.</summary>
    public string OriginalFilePath { get; init; } = "";
    /// <summary>Optional completed editing-friendly file. The active
    /// FilePath points at either it or OriginalFilePath.</summary>
    public string ConformedFilePath { get; init; } = "";
    public bool IsConformed => ConformedFilePath.Length > 0 &&
        string.Equals(FilePath, ConformedFilePath,
            StringComparison.OrdinalIgnoreCase);
    public string Name => Path.GetFileName(FilePath);
    public string Kind => Path.GetExtension(FilePath).ToUpperInvariant().TrimStart('.');
    public bool IsStillImage => GraphicOverlayService.IsImageFile(FilePath);
    // Interchange metadata is provisional until the file has been probed
    // and the existing source references have passed relink validation.
    public bool InterchangeOffline { get; init; }
    public bool InterchangeUnresolvedTimecode { get; init; }
    public string InterchangeIdentity { get; init; } = "";
    public bool IsMissing => InterchangeOffline || !File.Exists(FilePath);
    private double _durationSeconds;
    private bool _hasVideo, _hasAudio;
    private int? _audioStreamCount, _audioChannelCount;
    // Physical first-stream channel count; for offline placeholders, a required count.
    public int? AudioChannelCount { get => _audioChannelCount; init => _audioChannelCount = value; }
    // Null is legacy/unverified; offline value 1 is a required stream layout.
    public int? AudioStreamCount { get => _audioStreamCount; init => _audioStreamCount = value; }
    public double DurationSeconds { get => _durationSeconds; init => _durationSeconds = value; }
    public bool HasVideo { get => _hasVideo; init => _hasVideo = value; }
    public bool HasAudio { get => _hasAudio; init => _hasAudio = value; }

    internal MediaAsset WithVerifiedAudioStreamCount(int count, int? channels = null)
    {
        if (InterchangeOffline || count < 0 || HasAudio != (count > 0) ||
            (channels.HasValue && (channels.Value < 0 || HasAudio != (channels.Value > 0))))
            throw new InvalidOperationException("Verified audio metadata conflicts with the media asset.");
        var copy = (MediaAsset)MemberwiseClone();
        copy._audioStreamCount = count;
        copy._audioChannelCount = channels;
        return copy;
    }

    // Preserve the asset's stable identity and all user annotations when an
    // offline interchange reference needs a wider range or another stream.
    internal MediaAsset ExpandOfflineInterchange(double duration, bool video, bool audio, bool singleAudioStream = false, int? requiredAudioChannels = null)
    {
        if (!IsMissing) throw new InvalidOperationException("Cannot expand an online media asset.");
        var copy = (MediaAsset)MemberwiseClone();
        copy._durationSeconds = Math.Max(DurationSeconds, duration);
        copy._hasVideo = HasVideo || video;
        copy._hasAudio = HasAudio || audio;
        if (singleAudioStream) copy._audioStreamCount = 1;
        if (requiredAudioChannels.HasValue)
        {
            if (_audioChannelCount.HasValue && _audioChannelCount != requiredAudioChannels)
                throw new InvalidDataException("Conflicting offline audio channel counts; relink before importing.");
            copy._audioChannelCount = requiredAudioChannels;
        }
        return copy;
    }
    public int Width { get; init; }
    public int Height { get; init; }
    public double FramesPerSecond { get; init; }
    public double NominalFramesPerSecond { get; init; }
    // True: sampled packet timestamps/durations vary. False: sampled
    // windows were uniform. Null: unavailable/legacy, not a CFR certificate.
    public bool? VariableFrameCadence { get; init; }
    public string VideoCodec { get; init; } = "";
    public string AudioCodec { get; init; } = "";
    public string PixelFormat { get; init; } = "";
    public int AudioSampleRate { get; init; }
    public string AudioChannelLayout { get; init; } = "";
    public int RotationDegrees { get; init; }
    public string SourceTimecode { get; init; } = "";
    public SourceMediaSettings SourceSettings { get; set; } = new();
    /// <summary>Changes when the active recording changes, independent of its stable media ID.
    /// Empty identifies a legacy/original generation.</summary>
    public string SourceGeneration { get; init; } = "";
    public CameraMetadata Camera { get; init; } = new();
    public MediaColourInfo ColourInfo { get; set; } = new();
    // Organization is attached to a stable media ID, not a file path.
    // Relinking must preserve these per-asset annotations.
    public string BinId { get; set; } = "";
    public string Tags { get; set; } = "";
    public int Rating { get; set; }
    public string Notes { get; set; } = "";
    // SHA-256 is cached only while size and last-write ticks match.
    // Missing/stale results are never presented as confirmed duplicates.
    public string ContentSha256 { get; set; } = "";
    public long FingerprintSize { get; set; }
    public long FingerprintWriteTicks { get; set; }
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
    string? CubeLutPath = null, SecondaryColourCorrection? Secondary = null,
    AdditionalSecondaryCorrections? AdditionalSecondaries = null)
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
         string.IsNullOrEmpty(CubeLutPath) && (Secondary?.IsNeutral ?? true) &&
         (AdditionalSecondaries?.IsNeutral ?? true));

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
            (grade.Secondary is null || SecondaryColourCorrection.IsValid(grade.Secondary)) &&
            (grade.AdditionalSecondaries is null || grade.AdditionalSecondaries.IsValid) &&
            (grade.CubeLutPath is null ||
             (grade.CubeLutPath.Length is > 0 and <= 1024 &&
              Path.GetExtension(grade.CubeLutPath).Equals(".cube",
                  StringComparison.OrdinalIgnoreCase)));
    }
}

/// <summary>
/// Two-pass vid.stab recipe. Each source is analysed and losslessly prepared
/// at its original dimensions so preview seeks and export use identical,
/// temporally continuous camera motion instead of resetting at window cuts.
/// </summary>
public enum StabilizationCropMode { KeepBorders, AutoStatic, AutoDynamic }

public sealed record VideoStabilizationSettings(
    bool Enabled = false,
    int SmoothingFrames = 30,
    int Shakiness = 5,
    StabilizationCropMode Crop = StabilizationCropMode.AutoDynamic,
    double ExtraZoomPercent = 2)
{
    public static bool IsValid(VideoStabilizationSettings? value) =>
        value is not null &&
        value.SmoothingFrames is >= 0 and <= 120 &&
        value.Shakiness is >= 1 and <= 10 &&
        Enum.IsDefined(value.Crop) &&
        double.IsFinite(value.ExtraZoomPercent) &&
        value.ExtraZoomPercent is >= 0 and <= 20;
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
    IReadOnlyList<ClipMask>? Masks = null,
    VideoKeySettings? Key = null,
    DialogueCleanupSettings? DialogueCleanup = null,
    double AdjustmentStrength = 1)
{
    public bool HasVideoTransform => Math.Abs(RotationDegrees) > 0.0001 ||
                                     Math.Abs(Zoom - 1) > 0.0001 ||
                                     Math.Abs(PositionX) > 0.0001 ||
                                     Math.Abs(PositionY) > 0.0001 ||
                                     EffectPreset != ClipEffectPreset.None ||
                                     Math.Abs(Opacity - 1) > 0.0001 ||
                                     Grade is { IsNeutral: false } ||
                                     EffectStack?.Any(effect => effect.Enabled) == true ||
                                     Masks?.Any(mask => mask.Enabled) == true ||
                                      Key is { Mode: not VideoKeyMode.Off };
}

/// <summary>
/// How a video clip combines with the layers below it. Normal lays it over
/// them; the others mix its colours with theirs (Multiply darkens, Screen
/// lightens, Overlay adds contrast, and so on). Opacity, masks, keys and
/// fades still decide where and how strongly it applies.
/// </summary>
public enum ClipBlendMode
{
    Normal,
    Multiply,
    Screen,
    Overlay,
    SoftLight,
    HardLight,
    Add,
    Subtract,
    Difference,
    Lighten,
    Darken,
    ColorDodge,
    ColorBurn
}

/// <summary>How a video clip is sized to the sequence canvas before transforms.</summary>
public enum CanvasFit
{
    /// <summary>Whole picture visible; bars where the shapes differ (historic behaviour).</summary>
    Fit,
    /// <summary>Cover the canvas, cropping the overflow; Position X/Y pans the crop.</summary>
    Fill,
    /// <summary>Distort to exactly the canvas size.</summary>
    Stretch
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
public enum TitleLayout { Center, LowerThird, Top, Caption }

public enum TitleTextAlignment { Center, Left, Right }
public enum MotionShapeKind { Rectangle, Ellipse, Line }
public enum MotionTextUnit { Whole, Word, Grapheme }

/// <summary>Canvas-relative, independently editable graphics behind title
/// typography. Immutable positional records are safe for undo and clipboard.</summary>
public sealed record MotionShape(
    MotionShapeKind Kind = MotionShapeKind.Rectangle,
    double X = 960, double Y = 540,
    double Width = 400, double Height = 140,
    string Fill = "#AA5B52F5",
    string Stroke = "#FFFFFFFF",
    double StrokeWidth = 0,
    double CornerRadius = 20,
    double Rotation = 0, string? LayerId = null);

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
    string PanelColor = "#AA101726",
    bool Italic = false,
    TitleTextAlignment Alignment = TitleTextAlignment.Center,
    double Tracking = 0,
    IReadOnlyList<MotionShape>? Shapes = null,
    int HighlightWordIndex = -1,
    string HighlightColor = "#FFFFD45A",
    MotionTextUnit TextUnit = MotionTextUnit.Whole,
    int TextUnitIndex = -1,
    bool SuppressText = false,
    bool SuppressPanel = false,
    MotionComposition? Composition = null,
    MotionLayerMask? RasterMask = null,
    bool ShapedTypography = false);

public enum ClipKeyframeProperty
{
    Rotation,
    Zoom,
    PositionX,
    PositionY,
    VolumeDb,
    AdjustmentStrength
}

public enum VideoTransitionKind
{
    None,
    Dissolve,
    FadeThroughBlack,
    WipeLeft,
    WipeRight,
    WipeUp,
    WipeDown,
    WipeDiagonal,
    WipeDiagonalReverse,
    IrisOpen,
    IrisClose,
    Clockwise,
    SlideLeft,
    SlideRight,
    SlideUp,
    SlideDown,
    ZoomIn,
    ZoomOut,
    WhipLeft,
    WhipRight
}

/// <summary>
/// Automation points in SEQUENCE time (not clip-local time). A new immutable
/// collection is used for each edit, so timeline undo snapshots remain safe.
/// </summary>
public sealed record AudioAutomationPoint(double Time, double Value);

// Fixed destination slots are stable across track insertion, reorder and rename.
public enum MixerDestination { Master, Dialogue, Music, Effects, Auxiliary }
public enum MixerChannelMapping { Stereo, MonoSum, LeftMono, RightMono, Swap }
public enum MixerSpeakerPosition { FrontStereo, Center, Lfe, SurroundStereo, FrontLeft, FrontRight, SurroundLeft, SurroundRight, Pan51, Source51 }
public enum AudioDeliveryLayout { Stereo, Surround51 }

/// <summary>Continuous mono-object position within the 5.1 speaker bed.
/// X=-1 left, +1 right; Y=-1 front, +1 rear. Center focus applies
/// to the front component. LFE is an explicit send, not bass management.</summary>
public sealed record SurroundPanSettings(double X = 0, double Y = -1,
    double CenterFocus = 0, double LfeSend = 0)
{
    public static bool Valid(SurroundPanSettings? p) => p is null ||
        (double.IsFinite(p.X) && p.X is >= -1 and <= 1 &&
         double.IsFinite(p.Y) && p.Y is >= -1 and <= 1 &&
         double.IsFinite(p.CenterFocus) && p.CenterFocus is >= 0 and <= 1 &&
         double.IsFinite(p.LfeSend) && p.LfeSend is >= 0 and <= 1);
}

public sealed record MixerSend(string DestinationId = "Auxiliary",
    double GainDb = -12, bool PreFader = false, bool Enabled = false)
{
    public static bool Valid(MixerSend? send) => send is not null &&
        send.DestinationId is { Length: > 0 and <= 128 } &&
        send.DestinationId != "Master" &&
        double.IsFinite(send.GainDb) && send.GainDb is >= -60 and <= 12;
}

public sealed record TrackAudioRouting(
    MixerDestination Output = MixerDestination.Master,
    MixerDestination Send = MixerDestination.Auxiliary,
    bool SendEnabled = false,
    double SendGainDb = -12,
    bool PreFader = false,
    MixerChannelMapping ChannelMapping = MixerChannelMapping.Stereo,
    string DetectorTrackId = "",
    string? OutputBusId = null,
    IReadOnlyList<MixerSend>? AdditionalSends = null,
    string? SendBusId = null,
    MixerSpeakerPosition MasterSpeaker = MixerSpeakerPosition.FrontStereo,
    SurroundPanSettings? SurroundPan = null)
{
    public const int MaxAdditionalSends = 4;
    [System.Text.Json.Serialization.JsonIgnore]
    public string OutputId => OutputBusId ?? Output.ToString();
    [System.Text.Json.Serialization.JsonIgnore]
    public string SendId => SendBusId ?? Send.ToString();

    public IEnumerable<MixerSend> Sends()
    {
        if (SendEnabled) yield return new(SendId, SendGainDb, PreFader, true);
        foreach (var send in AdditionalSends ?? Array.Empty<MixerSend>())
            if (send.Enabled) yield return send;
    }

    public MixerSend Additional(int slot) =>
        AdditionalSends is { } sends && slot < sends.Count ? sends[slot] : new();

    public TrackAudioRouting SetAdditional(int slot, Func<MixerSend, MixerSend> change)
    {
        if (slot < 0 || slot >= MaxAdditionalSends) throw new ArgumentOutOfRangeException(nameof(slot));
        var sends = Enumerable.Range(0, MaxAdditionalSends).Select(Additional).ToArray();
        sends[slot] = change(sends[slot]);
        return this with { AdditionalSends = sends };
    }

    public static bool Valid(TrackAudioRouting? route) => route is null ||
        (Enum.IsDefined(route.Output) && Enum.IsDefined(route.Send) &&
         route.Send != MixerDestination.Master && Enum.IsDefined(route.ChannelMapping) &&
         Enum.IsDefined(route.MasterSpeaker) && SurroundPanSettings.Valid(route.SurroundPan) &&
         double.IsFinite(route.SendGainDb) && route.SendGainDb is >= -60 and <= 12 &&
         route.DetectorTrackId is { Length: <= 128 } &&
         (route.OutputBusId is null || route.OutputBusId.Length is > 0 and <= 128) &&
         (route.SendBusId is null || route.SendBusId is { Length: > 0 and <= 128 } && route.SendBusId != "Master") &&
         (route.AdditionalSends is null || route.AdditionalSends.Count <= MaxAdditionalSends &&
          route.AdditionalSends.All(MixerSend.Valid)));
}

public sealed record MixerBusSettings(
    double GainDb = 0, bool Mute = false,
    double EqLowDb = 0, double EqMidDb = 0, double EqHighDb = 0,
    bool CompressorEnabled = false, double ThresholdDb = -18, double Ratio = 3,
    string OutputBusId = "Master", IReadOnlyList<Vst3EffectInstance>? Vst3Effects = null,
    MixerSpeakerPosition MasterSpeaker = MixerSpeakerPosition.FrontStereo,
    SurroundPanSettings? SurroundPan = null)
{
    public static bool Valid(MixerBusSettings? bus) => bus is null ||
        (double.IsFinite(bus.GainDb) && bus.GainDb is >= -60 and <= 12 &&
         double.IsFinite(bus.EqLowDb) && bus.EqLowDb is >= -15 and <= 15 &&
         double.IsFinite(bus.EqMidDb) && bus.EqMidDb is >= -15 and <= 15 &&
         double.IsFinite(bus.EqHighDb) && bus.EqHighDb is >= -15 and <= 15 &&
         double.IsFinite(bus.ThresholdDb) && bus.ThresholdDb is >= -48 and <= 0 &&
         double.IsFinite(bus.Ratio) && bus.Ratio is >= 1 and <= 10 &&
         bus.OutputBusId is { Length: > 0 and <= 128 } && Enum.IsDefined(bus.MasterSpeaker) && SurroundPanSettings.Valid(bus.SurroundPan) && Vst3EffectRules.Valid(bus.Vst3Effects));
}

public sealed record CustomMixerBus(string Id, string Name, MixerBusSettings Settings);

// Replace collections rather than mutating them; render snapshots detach chains.
public sealed record MixerBusBank(
    MixerBusSettings? Dialogue = null, MixerBusSettings? Music = null,
    MixerBusSettings? Effects = null, MixerBusSettings? Auxiliary = null,
    IReadOnlyList<CustomMixerBus>? Custom = null)
{
    public MixerBusSettings Get(MixerDestination destination) =>
        (destination switch
        {
            MixerDestination.Dialogue => Dialogue,
            MixerDestination.Music => Music,
            MixerDestination.Effects => Effects,
            MixerDestination.Auxiliary => Auxiliary,
            _ => null
        }) ?? new();

    public MixerBusBank Set(MixerDestination destination, MixerBusSettings settings) =>
        destination switch
        {
            MixerDestination.Dialogue => this with { Dialogue = settings },
            MixerDestination.Music => this with { Music = settings },
            MixerDestination.Effects => this with { Effects = settings },
            MixerDestination.Auxiliary => this with { Auxiliary = settings },
            _ => throw new ArgumentOutOfRangeException(nameof(destination))
        };

    public const int MaxCustomBuses = 12;
    public static IReadOnlyList<string> BuiltInIds { get; } = Array.AsReadOnly(new[] { "Dialogue", "Music", "Effects", "Auxiliary" });

    public IEnumerable<string> Ids() => BuiltInIds.Concat(
        (Custom ?? Array.Empty<CustomMixerBus>()).Select(b => b.Id));
    public string Name(string id) => Custom?.FirstOrDefault(b => b.Id == id)?.Name ?? id;
    public MixerBusSettings Get(string id) => BuiltInIds.Contains(id)
        ? Get(Enum.Parse<MixerDestination>(id))
        : Custom?.FirstOrDefault(b => b.Id == id)?.Settings ?? new();

    public MixerBusBank Set(string id, MixerBusSettings settings) => BuiltInIds.Contains(id)
        ? Set(Enum.Parse<MixerDestination>(id), settings)
        : this with { Custom = (Custom ?? Array.Empty<CustomMixerBus>())
            .Select(b => b.Id == id ? b with { Settings = settings } : b).ToArray() };

    public bool Contains(string id) => id == "Master" || Ids().Contains(id);
    public bool Accepts(TrackAudioRouting? route) => TrackAudioRouting.Valid(route) &&
        (route is null || Contains(route.OutputId) && Contains(route.SendId) &&
         (route.AdditionalSends?.All(s => Contains(s.DestinationId)) ?? true));

    // Source before destination, deterministic even for disconnected buses.
    // Null means a missing target, duplicate ID or feedback cycle.
    public string[]? Ordered()
    {
        var ids = Ids().ToArray();
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length ||
            ids.Contains("Master")) return null;
        var known = ids.ToHashSet(StringComparer.Ordinal);
        var remaining = ids.ToList();
        var ordered = new List<string>();
        if (ids.Any(id => Get(id).OutputBusId != "Master" &&
            !known.Contains(Get(id).OutputBusId))) return null;
        while (remaining.Count > 0)
        {
            var next = remaining.FirstOrDefault(id =>
                !remaining.Any(other => Get(other).OutputBusId == id));
            if (next is null) return null;
            ordered.Add(next);
            remaining.Remove(next);
        }
        return ordered.ToArray();
    }

    public static bool Valid(MixerBusBank? bank) => bank is null ||
        (MixerBusSettings.Valid(bank.Dialogue) && MixerBusSettings.Valid(bank.Music) &&
         MixerBusSettings.Valid(bank.Effects) && MixerBusSettings.Valid(bank.Auxiliary) &&
         (bank.Custom is null || bank.Custom.Count <= MaxCustomBuses &&
          bank.Custom.All(b => b is not null && b.Id is { Length: > 0 and <= 128 } &&
              b.Name is { Length: > 0 and <= 80 } && !string.IsNullOrWhiteSpace(b.Name) &&
              b.Settings is not null && MixerBusSettings.Valid(b.Settings))) &&
         bank.Ordered() is not null);

    public MixerBusBank WithoutPlugins() => Transform(s => s with { Vst3Effects = null });

    public MixerBusBank Transform(Func<MixerBusSettings, MixerBusSettings> change)
    {
        var bank = this;
        foreach (var id in Ids()) bank = bank.Set(id, change(Get(id)));
        return bank;
    }
}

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
    double DuckReleaseMs = 450,
    IReadOnlyList<Vst3EffectInstance>? Vst3Effects = null,
    TrackAudioRouting? Routing = null);

/// <summary>Master bus: the same loudness target is used for preview/export.</summary>
public sealed record MasterAudioSettings(
    double GainDb = 0,
    bool LimiterEnabled = true,
    double LimiterCeilingDb = -1,
    bool LoudnessNormalizeEnabled = false,
    double TargetLufs = -16,
    double TruePeakDb = -1.5,
    IReadOnlyList<Vst3EffectInstance>? Vst3Effects = null,
    MixerBusBank? Buses = null);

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
    Hold,
    Bezier
}

/// <summary>Time in seconds relative to the start of the timeline clip.</summary>
public sealed record ClipKeyframe(
    ClipKeyframeProperty Property, double Time, double Value,
    KeyframeEasing Easing = KeyframeEasing.Linear)
{
    // Outgoing segment control values relative to its two endpoints, as
    // fractions of the property's range. Time controls are normalized and
    // ordered along the segment, defaulting to 1/3 and 2/3.
    public double BezierOut { get; init; }
    public double BezierIn { get; init; }
    public double BezierTimeOut { get; init; } = 1.0 / 3;
    public double BezierTimeIn { get; init; } = 2.0 / 3;
}

/// <summary>A media angle aligned to a shared multicam time base.</summary>
public enum MulticamSyncMethod { Manual, EmbeddedTimecode, AudioWaveform }
public sealed record MulticamAngle(string Id, string MediaId, double OffsetSeconds);
public sealed record MulticamGroup(string Id, string Name,
    MulticamSyncMethod SyncMethod, IReadOnlyList<MulticamAngle> Angles,
    string AudioMediaId)
{
    public MulticamAngle? FindAngle(string id) =>
        Angles.FirstOrDefault(angle => angle.Id == id);
}

public sealed class TimelineClip
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "";
    public string MediaId { get; init; } = "";
    /// <summary>A sequence reference is independent of MediaId and Title.</summary>
    public string? SourceSequenceId { get; init; }
    // Only index-relevant edits notify the active sequence's spatial index.
    // Source/effect changes remain live on the original clip objects.
    internal event Action<TimelineClip, bool>? TimelineIndexChanged;
    private int _trackIndex;
    private double _start, _duration;
    public int TrackIndex
    {
        get => _trackIndex;
        set { if (_trackIndex == value) return; _trackIndex = value; TimelineIndexChanged?.Invoke(this, false); }
    }
    public double Start
    {
        get => _start;
        set { if (_start.Equals(value)) return; _start = value; TimelineIndexChanged?.Invoke(this, false); }
    }
    public double Duration
    {
        get => _duration;
        set { if (_duration.Equals(value)) return; _duration = value; TimelineIndexChanged?.Invoke(this, false); }
    }
    public double SourceIn { get; set; }
    public ClipTimeRemap TimeRemap { get; set; } = new();
    public double SourceAt(double clipSeconds) =>
        TimeRemap.SourceAt(SourceIn, clipSeconds);
    public (double Minimum, double Maximum) SourceRange() =>
        TimeRemap.SourceRange(SourceIn, Duration);

    /// <summary>Crop at a timeline-local offset while preserving the exact
    /// original speed curve and correctly rebasing the source anchor.</summary>
    public TimelineClip CopyTrimmed(double newStart, double newDuration,
        double skippedSeconds)
    {
        var copy = Copy(newStart, newDuration, SourceAt(skippedSeconds));
        copy.TimeRemap = TimeRemap.Slice(skippedSeconds).DeepCopy();
        copy.KeepCaptionWordsInRange(skippedSeconds, skippedSeconds + newDuration);
        return copy;
    }

    /// <summary>Crop caption timing once, using the original clip-local interval.</summary>
    public void KeepCaptionWordsInRange(double from, double to)
    {
        if (CaptionWords.Count == 0) return;
        var duration = Math.Max(0, to - from);
        var words = CaptionWords.Where(w => w.End > from && w.Start < to)
            .Select(w => w with { Start = Math.Max(0, w.Start - from),
                End = Math.Min(duration, w.End - from) })
            .Where(w => w.End > w.Start).ToArray();
        CaptionWords.Clear();
        CaptionWords.AddRange(words);
    }

    public bool IsAudio { get; init; }
    /// <summary>Timeline-local, transparent post-composite effect carrier.
    /// Adjustment layers have no media/title/sequence source and render
    /// over already composited lower tracks, never as an input decoder.</summary>
    public bool IsAdjustmentLayer { get; init; }
    public double AdjustmentStrength { get; set; } = 1;
    /// <summary>When a video's soundtrack has been detached into an
    /// independently movable audio clip, prevent its embedded stream from
    /// playing a second time. This persists even if the audio clip moves
    /// or is deleted.</summary>
    public bool SuppressEmbeddedAudio { get; set; }
    private string _linkGroupId = "";
    public string LinkGroupId
    {
        get => _linkGroupId;
        set { if (_linkGroupId == value) return; _linkGroupId = value; TimelineIndexChanged?.Invoke(this, true); }
    }
    public string MulticamGroupId { get; set; } = "";
    public string MulticamAngleId { get; set; } = "";
    public TitleGraphic? Title { get; set; }
    /// <summary>Subtitle word boundaries in clip-local seconds.</summary>
    public List<CaptionWordTiming> CaptionWords { get; } = new();
    public string CaptionSpeaker { get; set; } = "";
    /// <summary>Adjacent highlighted-word segments are a single logical
    /// subtitle on SRT/WebVTT/ASS delivery, not repeated captions.</summary>
    public string CaptionGroupId { get; set; } = "";
    public int CaptionPreset { get; set; }

    // Properties are non-destructive and belong to each timeline instance.
    // Splitting copies them into both resulting clip segments.
    public double RotationDegrees { get; set; }
    public double Zoom { get; set; } = 1;
    public double PositionX { get; set; }
    public double PositionY { get; set; }
    /// <summary>Canvas framing; Zoom and Position apply on top of it.</summary>
    public CanvasFit Fit { get; set; }
    public double VolumeDb { get; set; }
    public DialogueCleanupSettings DialogueCleanup { get; set; } = new();
    public ClipEffectPreset EffectPreset { get; set; }
    public double Opacity { get; set; } = 1;
    /// <summary>How this clip mixes with the layers below it.</summary>
    public ClipBlendMode BlendMode { get; set; }
    public ColorGrade Grade { get; set; } = new();
    /// <summary>Non-destructive ordered filters, including multiple instances of a kind.</summary>
    public List<StackEffect> EffectStack { get; } = new();
    public VideoStabilizationSettings Stabilization { get; set; } = new();
    public VideoKeySettings VideoKey { get; set; } = new();
    public List<ClipMask> Masks { get; } = new();
    public VideoTransitionKind VideoTransition { get; set; }
    /// <summary>Softness as a fraction of the picture span for wipes.
    /// Existing projects default to a sharp edge and linear timing.</summary>
    public double VideoTransitionSoftness { get; set; }
    public KeyframeEasing VideoTransitionEasing { get; set; } = KeyframeEasing.Linear;
    public double VideoFadeIn { get; set; }
    public double VideoFadeOut { get; set; }
    public AudioTransitionKind AudioTransition { get; set; }
    public double AudioFadeIn { get; set; }
    public double AudioFadeOut { get; set; }
    public List<ClipKeyframe> Keyframes { get; } = new();
    /// <summary>Ordered clip-local VST3 effects applied to audio before track/mix processing.</summary>
    public List<Vst3EffectInstance> Vst3Effects { get; } = new();

    public double EffectValue(ClipKeyframeProperty property, double clipTime) =>
        ClipKeyframeMath.Evaluate(GetEffects(),
            Keyframes, property, clipTime);

    public ClipEffects GetEffectsAt(double clipTime)
    {
        var opacity = Opacity;
        if (VideoTransition is VideoTransitionKind.Dissolve or
            VideoTransitionKind.FadeThroughBlack)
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
            EffectStack.ToArray(), Masks.Select(m => m.DeepCopy()).ToArray(),
            VideoKey, DialogueCleanup.DeepCopy(),
            EffectValue(ClipKeyframeProperty.AdjustmentStrength, clipTime));
    }

    public void SetKeyframe(ClipKeyframeProperty property, double time, double value,
        KeyframeEasing? easing = null)
    {
        var plan=ClipKeyframeMath.PlanKeyEdit(this,property,Math.Clamp(time,0,Duration),value,easing);
        if(plan is null)throw new InvalidOperationException("Invalid keyframe or animation key limit exceeded.");
        ClipKeyframeMath.ApplyKeyPlan(this,plan);
    }

    /// <summary>Moves one point without crossing another keyframe of the
    /// same property; preserves outgoing easing and the other properties.</summary>
    public ClipKeyframe MoveKeyframe(ClipKeyframe point, double newTime, double newValue,
        double framesPerSecond = 30)
    {
        if (!Keyframes.Contains(point)) return point;
        var neighbours = Keyframes.Where(k => k.Property == point.Property &&
            !ReferenceEquals(k, point) && k != point).OrderBy(k => k.Time).ToArray();
        var frame = 1.0 / Math.Max(1, framesPerSecond);
        var previous = neighbours.LastOrDefault(k => k.Time < point.Time);
        var next = neighbours.FirstOrDefault(k => k.Time > point.Time);
        var minimum = previous is null ? 0 : previous.Time + frame;
        var maximum = next is null ? Duration : next.Time - frame;
        // Trimmed subframe neighbours can be closer than one sequence
        // frame. A value-only edit must never push the key past a neighbour.
        var time = point.Time;
        if(minimum<=maximum && double.IsFinite(newTime))
        {
            var snapped=Math.Round(newTime*framesPerSecond)/framesPerSecond;
            time=Math.Clamp(snapped,minimum,maximum);
            if(previous is not null && ClipKeyframeMath.TimeSlot(time)<=ClipKeyframeMath.TimeSlot(previous.Time) ||
                next is not null && ClipKeyframeMath.TimeSlot(time)>=ClipKeyframeMath.TimeSlot(next.Time))
                time=point.Time;
        }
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
        Keyframes.RemoveAll(k => ClipKeyframeMath.SameKey(k,property,time)) > 0;

    public ClipEffects GetEffects() => new(RotationDegrees, Zoom, PositionX, PositionY,
        VolumeDb, EffectPreset, Opacity, Grade, EffectStack.ToArray(),
        Masks.Select(m => m.DeepCopy()).ToArray(), VideoKey,
        DialogueCleanup.DeepCopy(), AdjustmentStrength);

    public void ResetEffects()
    {
        RotationDegrees = 0;
        Zoom = 1;
        PositionX = 0;
        PositionY = 0;
        VolumeDb = 0;
        DialogueCleanup = new();
        AdjustmentStrength = 1;
        EffectPreset = ClipEffectPreset.None;
        Opacity = 1;
        BlendMode = ClipBlendMode.Normal;
        Grade = new();
        EffectStack.Clear();
        Vst3Effects.Clear();
        Stabilization = new VideoStabilizationSettings();
        VideoKey = new VideoKeySettings();
        Masks.Clear();
        VideoTransition = VideoTransitionKind.None;
        VideoTransitionSoftness = 0;
        VideoTransitionEasing = KeyframeEasing.Linear;
        VideoFadeIn = VideoFadeOut = 0;
        AudioTransition = AudioTransitionKind.None;
        AudioFadeIn = AudioFadeOut = 0;
        Keyframes.Clear();
    }

    public TimelineClip Copy(double start, double duration, double sourceIn,
        string? mediaId = null, string? name = null)
    {
        var copy = new TimelineClip
        {
            Name = name ?? Name, MediaId = mediaId ?? MediaId,
            SourceSequenceId = SourceSequenceId,
            TrackIndex = TrackIndex,
            Start = start, Duration = duration, SourceIn = sourceIn,
            TimeRemap = TimeRemap.DeepCopy(), IsAudio = IsAudio,
            IsAdjustmentLayer = IsAdjustmentLayer,
            AdjustmentStrength = AdjustmentStrength,
            SuppressEmbeddedAudio = SuppressEmbeddedAudio,
            LinkGroupId = LinkGroupId,
            MulticamGroupId = MulticamGroupId, MulticamAngleId = MulticamAngleId,
            Title = Title,
            CaptionSpeaker = CaptionSpeaker, CaptionGroupId = CaptionGroupId,
            CaptionPreset = CaptionPreset,
            RotationDegrees = RotationDegrees, Zoom = Zoom,
            PositionX = PositionX, PositionY = PositionY, VolumeDb = VolumeDb,
            Fit = Fit,
            DialogueCleanup = DialogueCleanup.DeepCopy(),
            EffectPreset = EffectPreset, Opacity = Opacity, Grade = Grade,
            BlendMode = BlendMode,
            VideoTransition = VideoTransition,
            VideoTransitionSoftness = VideoTransitionSoftness,
            VideoTransitionEasing = VideoTransitionEasing,
            VideoFadeIn = VideoFadeIn, VideoFadeOut = VideoFadeOut,
            AudioTransition = AudioTransition, AudioFadeIn = AudioFadeIn, AudioFadeOut = AudioFadeOut
        };
        copy.Keyframes.AddRange(Keyframes);
        copy.CaptionWords.AddRange(CaptionWords);
        copy.Stabilization = Stabilization;
        copy.VideoKey = VideoKey;
        copy.EffectStack.AddRange(EffectStack);
        copy.Vst3Effects.AddRange(Vst3Effects);
        copy.Masks.AddRange(Masks.Select(m => m.DeepCopy()));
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
        for (var i = 0; i < EffectStack.Count; i++)
            EffectStack[i] = StackEffectAutomation.Rebase(
                EffectStack[i], from, Math.Max(0, to - from));
        var vstRebased = Vst3EffectRules.Rebase(Vst3Effects, from, to);
        Vst3Effects.Clear();
        Vst3Effects.AddRange(vstRebased);
        for (var i = 0; i < Masks.Count; i++)
            Masks[i] = Masks[i].Crop(from, to);
    }
}

/// <summary>A named, frame-aligned sequence marker.</summary>
public sealed record TimelineMarker(string Id, double Time, string Name);

/// <summary>
/// Stable track identity and presentation. Video rows always precede audio
/// rows; index is the current drawing order, never the persistent identity.
/// GroupId is an optional user-defined organizational group (not a submix).
/// </summary>
public enum TimelineTrackKind { Video, Audio }

public sealed record TimelineTrack(
    string Id, string Name, TimelineTrackKind Kind,
    bool Visible = true, double Opacity = 1, string GroupId = "",
    bool Targeted = true, bool SyncLocked = true)
{
    public static List<TimelineTrack> Defaults() => new()
    {
        new(Guid.NewGuid().ToString("N"), "V3 • Overlay", TimelineTrackKind.Video),
        new(Guid.NewGuid().ToString("N"), "V2 • B-roll", TimelineTrackKind.Video),
        new(Guid.NewGuid().ToString("N"), "V1 • Primary", TimelineTrackKind.Video),
        new(Guid.NewGuid().ToString("N"), "A2 • Music", TimelineTrackKind.Audio),
        new(Guid.NewGuid().ToString("N"), "A1 • Dialogue", TimelineTrackKind.Audio)
    };

    public static bool IsValid(TimelineTrack? track) =>
        track is not null && !string.IsNullOrWhiteSpace(track.Id) &&
        track.Id.Length <= 128 && !string.IsNullOrWhiteSpace(track.Name) &&
        track.Name.Length <= 80 && Enum.IsDefined(track.Kind) &&
        double.IsFinite(track.Opacity) && track.Opacity is >= 0 and <= 1 &&
        track.GroupId is { Length: <= 80 };
}

/// <summary>
/// A named timeline with its own edits, mixer, markers, playhead and zoom.
/// Media stays shared at project scope. Sequence IDs remain stable on rename.
/// </summary>
public sealed class EditorSequence
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Sequence";
    public ObservableCollection<TimelineClip> Clips { get; } = new();
    public List<MulticamGroup> MulticamGroups { get; } = new();
    public double PlayheadSeconds { get; set; }
    public double ZoomPixelsPerSecond { get; set; } = 24;
    /// <summary>Canvas resolution and timebase (project format v21).</summary>
    public SequenceSettings Settings { get; set; } = SequenceSettings.Default;
    public List<TimelineTrack> Tracks { get; set; } = TimelineTrack.Defaults();
    public int VideoTrackCount => Tracks.Count(t => t.Kind == TimelineTrackKind.Video);
    public bool[] LockedTracks { get; set; } = new bool[5];
    public List<TimelineMarker> Markers { get; } = new();
    public List<ReviewComment> ReviewComments { get; } = new();
    public List<ReviewVersion> ReviewVersions { get; } = new();
    public List<ReviewSignoff> ReviewSignoffs { get; } = new();
    // Requests, not rendered media or cache paths; rebuilt after validation.
    public List<ManualPrerenderRange> PrerenderRegions { get; } = new();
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
    public List<MediaBin> MediaBins { get; } = new();
    public List<MediaSmartCollection> SmartCollections { get; } = new();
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

    public EditorSequence CreateSequence(string name, SequenceSettings? settings = null)
    {
        if (Sequences.Count >= 128)
            throw new InvalidOperationException("A project supports at most 128 sequences.");
        name = name.Trim();
        if (name.Length is < 1 or > 128)
            throw new ArgumentException("Sequence names must be 1–128 characters.", nameof(name));
        settings ??= ActiveSequence.Settings;
        if (!SequenceSettings.IsValid(settings))
            throw new ArgumentException("Invalid sequence resolution or frame rate.", nameof(settings));
        var sequence = new EditorSequence { Name = name, Settings = settings };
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

    internal bool SequenceHasAudio(EditorSequence sequence)
    {
        var assets = Media.Where(a => a.HasAudio).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        var sequences = Sequences.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var memo = new Dictionary<string, bool>(StringComparer.Ordinal);
        var active = new HashSet<string>(StringComparer.Ordinal);
        bool Visit(EditorSequence current)
        {
            if (memo.TryGetValue(current.Id, out var result)) return result;
            if (!active.Add(current.Id)) return false;
            var linked = current.Clips.Where(c => c.IsAudio && !string.IsNullOrEmpty(c.LinkGroupId))
                .Select(c => c.LinkGroupId).ToHashSet(StringComparer.Ordinal);
            result = current.Clips.Any(c =>
            {
                if (!c.IsAudio && (c.SuppressEmbeddedAudio ||
                    (!string.IsNullOrEmpty(c.LinkGroupId) && linked.Contains(c.LinkGroupId))))
                    return false;
                return !string.IsNullOrEmpty(c.SourceSequenceId)
                    ? sequences.TryGetValue(c.SourceSequenceId, out var child) && Visit(child)
                    : assets.Contains(c.MediaId);
            });
            active.Remove(current.Id);
            memo[current.Id] = result;
            return result;
        }
        return Visit(sequence);
    }

    public TimelineClip AddSequenceToTimeline(EditorSequence source,
        int track = 2, double? start = null)
    {
        if (!TrackExists(track) || LockedTracks[track])
            throw new InvalidOperationException("Choose an unlocked video or audio track.");
        if (!CanNest(source.Id, ActiveSequenceId))
            throw new InvalidOperationException("Nesting this sequence would create a cycle.");
        var duration = source.DurationSeconds;
        if (!double.IsFinite(duration) || duration <= 0)
            throw new InvalidOperationException("Add clips to the source sequence before nesting it.");

        var hasAudio = SequenceHasAudio(source);
        if (IsVideoTrack(track) && !source.Clips.Any(clip => !clip.IsAudio))
            throw new InvalidOperationException("The source sequence has no video.");
        if (!IsVideoTrack(track) && !hasAudio)
            throw new InvalidOperationException("The source sequence contains no audio track clips.");
        if (IsVideoTrack(track) && hasAudio &&
            LockedTracks[LinkedAudioTrackForVideo(track)])
            throw new InvalidOperationException("Unlock the paired audio track before nesting.");

        var at = start ?? Clips.Where(c => c.TrackIndex == track)
            .Select(c => c.Start + c.Duration).DefaultIfEmpty(0).Max();
        if (!double.IsFinite(at)) throw new ArgumentOutOfRangeException(nameof(start));
        at = Math.Round(Math.Max(0, at) * FrameRate,
            MidpointRounding.AwayFromZero) / FrameRate;

        var group = IsVideoTrack(track) && hasAudio ? Guid.NewGuid().ToString("N") : "";
        var clip = new TimelineClip
        {
            Name = source.Name,
            SourceSequenceId = source.Id,
            TrackIndex = track, Start = at, Duration = duration,
            IsAudio = !IsVideoTrack(track), LinkGroupId = group
        };
        Clips.Add(clip);
        if (IsVideoTrack(track) && hasAudio)
        {
            Clips.Add(new TimelineClip
            {
                Name = source.Name + " (audio)", SourceSequenceId = source.Id,
                TrackIndex = LinkedAudioTrackForVideo(track), Start = at, Duration = duration,
                IsAudio = true, LinkGroupId = group
            });
        }
        return clip;
    }

    // Compatibility facade: all existing timeline, editing and playback
    // services work against whichever sequence is currently active.
    public ObservableCollection<TimelineClip> Clips => ActiveSequence.Clips;
    public List<MulticamGroup> MulticamGroups => ActiveSequence.MulticamGroups;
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
    /// <summary>Active sequence frame rate in frames per second (may be fractional).</summary>
    public double FrameRate => ActiveSequence.Settings.FrameRate.Value;
    public SequenceSettings SequenceSettings
    {
        get => ActiveSequence.Settings;
        set => ActiveSequence.Settings = value;
    }
    public string ProjectName { get; set; } = "Untitled Project";
    public ColourManagementSettings ColourSettings { get; set; } = new();
    public bool[] LockedTracks
    {
        get => ActiveSequence.LockedTracks;
        set => ActiveSequence.LockedTracks = value;
    }
    public List<TimelineTrack> Tracks => ActiveSequence.Tracks;
    public int VideoTrackCount => ActiveSequence.VideoTrackCount;
    public int FirstAudioTrack => VideoTrackCount;
    public bool TrackExists(int track) => track >= 0 && track < Tracks.Count;
    public bool IsVideoTrack(int track) => TrackExists(track) &&
        Tracks[track].Kind == TimelineTrackKind.Video;
    public int LinkedAudioTrackForVideo(int track)
    {
        if (!IsVideoTrack(track) || Tracks.Count == VideoTrackCount)
            throw new InvalidOperationException("No compatible audio track.");
        // Retain the historic V1→A1 and V2/V3→A2 pairing. New overlay
        // tracks default to the upper audio lane until explicitly moved.
        return track == VideoTrackCount - 1 ? Tracks.Count - 1 : VideoTrackCount;
    }
    public int LinkedVideoTrackForAudio(int track) =>
        track == Tracks.Count - 1 ? VideoTrackCount - 1 :
            Math.Max(0, VideoTrackCount - 2);

    public const int MaxTracks = 24;

    public int InsertTrack(TimelineTrackKind kind, string? name = null)
    {
        if (Tracks.Count >= MaxTracks)
            throw new InvalidOperationException($"Maximum of {MaxTracks} tracks reached.");
        var index = kind == TimelineTrackKind.Video ? 0 : VideoTrackCount;
        var ordinal = kind == TimelineTrackKind.Video ? VideoTrackCount + 1 :
            Tracks.Count - VideoTrackCount + 1;
        var track = new TimelineTrack(Guid.NewGuid().ToString("N"),
            string.IsNullOrWhiteSpace(name) ? (kind == TimelineTrackKind.Video
                ? $"Video {ordinal}" : $"Audio {ordinal}") : name.Trim(), kind);
        Tracks.Insert(index, track);
        LockedTracks = LockedTracks.Take(index).Append(false)
            .Concat(LockedTracks.Skip(index)).ToArray();
        AudioTracks = AudioTracks.Take(index).Append(new AudioTrackSettings())
            .Concat(AudioTracks.Skip(index)).ToArray();
        foreach (var clip in Clips)
            if (clip.TrackIndex >= index) clip.TrackIndex++;
        return index;
    }

    public void MoveTrack(int source, int destination)
    {
        if (!TrackExists(source) || !TrackExists(destination) ||
            Tracks[source].Kind != Tracks[destination].Kind)
            throw new ArgumentException("Tracks can only move within their video or audio section.");
        if (source == destination) return;
        var order = Enumerable.Range(0, Tracks.Count).ToList();
        order.Remove(source);
        order.Insert(destination, source);
        ReorderTracks(order);
    }

    private void ReorderTracks(IReadOnlyList<int> order)
    {
        var oldTracks = Tracks.ToArray();
        var oldLocks = LockedTracks.ToArray();
        var oldAudio = AudioTracks.ToArray();
        var map = new int[oldTracks.Length];
        for (var i = 0; i < order.Count; i++) map[order[i]] = i;
        ActiveSequence.Tracks = order.Select(i => oldTracks[i]).ToList();
        LockedTracks = order.Select(i => oldLocks[i]).ToArray();
        AudioTracks = order.Select(i => oldAudio[i]).ToArray();
        foreach (var clip in Clips) clip.TrackIndex = map[clip.TrackIndex];
    }

    public void DeleteTrack(int index)
    {
        if (!TrackExists(index)) throw new ArgumentOutOfRangeException(nameof(index));
        if (Tracks.Count(t => t.Kind == Tracks[index].Kind) <= 1)
            throw new InvalidOperationException("Keep at least one video and one audio track.");
        if (LockedTracks[index])
            throw new InvalidOperationException("Unlock the track before deleting it.");
        foreach (var clip in Clips.Where(c => c.TrackIndex == index).ToArray())
            Clips.Remove(clip);
        Tracks.RemoveAt(index);
        LockedTracks = LockedTracks.Where((_, i) => i != index).ToArray();
        AudioTracks = AudioTracks.Where((_, i) => i != index).ToArray();
        foreach (var clip in Clips)
            if (clip.TrackIndex > index) clip.TrackIndex--;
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
    /// Insert a media asset into a specific video or audio track.
    /// A null start appends to that track; explicit starts preserve gaps and
    /// intentionally permit overlaps, which are edited in a later milestone.
    /// </summary>
    public TimelineClip AddToTimeline(MediaAsset asset, int track = 2, double? start = null)
    {
        if (!TrackExists(track))
            throw new ArgumentOutOfRangeException(nameof(track));
        if (LockedTracks[track])
            throw new InvalidOperationException("Unlock the destination track before inserting media.");
        var audioTrack = !IsVideoTrack(track);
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
            IsAudio = audioTrack,
            Fit = audioTrack ? CanvasFit.Fit : DefaultCanvasFit(asset, SequenceSettings)
        };
        Clips.Add(clip);
        return clip;
    }

    /// <summary>
    /// Vertical and square deliverables usually want landscape footage to
    /// fill the frame; every other combination keeps the whole picture.
    /// Stills (logos, graphics) always fit so they are never cropped.
    /// </summary>
    public static CanvasFit DefaultCanvasFit(MediaAsset asset, SequenceSettings canvas)
    {
        if (!asset.HasVideo || asset.IsStillImage || asset.Width <= 0 || asset.Height <= 0)
            return CanvasFit.Fit;
        var rotated = Math.Abs(asset.RotationDegrees) % 180 == 90;
        var aspect = rotated ? asset.Height / (double)asset.Width : asset.Width / (double)asset.Height;
        return canvas.AspectRatio <= 1.001 && aspect > canvas.AspectRatio * 1.01
            ? CanvasFit.Fill : CanvasFit.Fit;
    }

    /// <summary>
    /// Video with embedded audio creates a linked video/audio pair, aligned to
    /// the same sequence time. The audio clip is an editable timeline
    /// representation; the preview currently plays audio from its video source.
    /// Dropping onto an audio track instead creates audio only.
    /// </summary>
    public TimelineClip AddLinkedToTimeline(MediaAsset asset, int track = 2, double? start = null)
    {
        if (IsVideoTrack(track) && asset.HasAudio &&
            LockedTracks[LinkedAudioTrackForVideo(track)])
            throw new InvalidOperationException("Unlock the linked audio track before inserting media.");
        var primary = AddToTimeline(asset, track, start);
        if (IsVideoTrack(track) && asset.HasAudio)
        {
            var group = Guid.NewGuid().ToString("N");
            primary.LinkGroupId = group;
            var audioTrack = LinkedAudioTrackForVideo(track);
            var audio = AddToTimeline(asset, audioTrack, primary.Start);
            audio.Duration = primary.Duration;
            audio.LinkGroupId = group;
        }
        return primary;
    }

    public TimelineClip AddTitle(TitleGraphic graphic, int track = 0,
        double? start = null)
    {
        if (!IsVideoTrack(track))
            throw new ArgumentOutOfRangeException(nameof(track));
        if (LockedTracks[track])
            throw new InvalidOperationException("Unlock the destination track before inserting a title.");
        var last = Clips.Where(c => c.TrackIndex == track)
            .Select(c => c.Start + c.Duration).DefaultIfEmpty(0).Max();
        var clip = new TimelineClip
        {
            Name = graphic.Layout switch
            {
                TitleLayout.LowerThird => "Lower third",
                TitleLayout.Caption => "Caption",
                _ => "Title"
            },
            TrackIndex = track, Start = Math.Max(0, start ?? last),
            Duration = 5, Title = graphic
        };
        Clips.Add(clip);
        return clip;
    }

    /// <summary>Add an ordinary draggable/trimmed/splittable video-track
    /// adjustment clip above underlying footage. Its source is transparent;
    /// only its grade, stack, masks, fades and strength affect the composite.</summary>
    public TimelineClip AddAdjustmentLayer(int track = 0, double? start = null,
        double duration = 10)
    {
        if (!IsVideoTrack(track) || LockedTracks[track])
            throw new InvalidOperationException(
                "Choose an unlocked video track for the adjustment layer.");
        if (!double.IsFinite(duration) || duration <= 0 || duration > 24 * 3600)
            throw new ArgumentOutOfRangeException(nameof(duration));
        var at = Math.Round(Math.Max(0, start ?? PlayheadSeconds) * FrameRate) /
            (double)FrameRate;
        var clip = new TimelineClip
        {
            Name = "Adjustment Layer", TrackIndex = track, Start = at,
            Duration = Math.Round(Math.Max(duration, 1d / FrameRate) * FrameRate) /
                FrameRate, IsAdjustmentLayer = true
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
        var right = clip.CopyTrimmed(time, clip.Duration - offset, offset);
        right.KeepKeyframesInRange(offset, clip.Duration);
        clip.KeepKeyframesInRange(0, offset);
        clip.KeepCaptionWordsInRange(0, offset);
        ProfessionalTransitionLibrary.PreserveOuterEdgesAfterSplit(clip, right);
        right.ClampTransitionsToDuration(right.Duration);
        clip.Duration = offset;
        clip.ClampTransitionsToDuration(clip.Duration);
        Clips.Add(right);
        return true;
    }
}
