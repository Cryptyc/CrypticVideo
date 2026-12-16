using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal sealed record RenderClip(
    string Name, string SourcePath, int TrackIndex, double Start,
    double Duration, double SourceIn, ClipEffects Effects, bool IsAudio,
    bool HasAudio, string LinkGroupId, IReadOnlyList<ClipKeyframe> Keyframes,
    VideoTransitionKind VideoTransition, double VideoFadeIn, double VideoFadeOut,
    AudioTransitionKind AudioTransition, double AudioFadeIn, double AudioFadeOut,
    double VideoFadeLead = 0, double? VideoFadeOutAt = null,
    double AudioFadeLead = 0, double? AudioFadeOutAt = null,
    string? PreviewVideoPath = null, bool IsStillImage = false,
    RenderSequence? NestedSequence = null,
    double MaskLocalStart = 0, ClipTimeRemap? Remap = null,
    MediaColourInfo? ColourInfo = null,
    string? CaptionText = null, string CaptionGroupId = "",
    bool IsAdjustmentLayer = false,
    double VideoTransitionSoftness = 0,
    KeyframeEasing VideoTransitionEasing = KeyframeEasing.Linear,
    double TransitionFullDuration = 0,
    CanvasFit Fit = CanvasFit.Fit,
    ClipBlendMode BlendMode = ClipBlendMode.Normal,
    IReadOnlyList<Vst3EffectInstance>? Vst3Effects = null,
    IReadOnlyList<StackEffect>? SoftwareEffectStack = null,
    double SoftwareEffectTimeOffset = 0,
    SourceCorrection? SourceCorrection = null,
    SourceAudioMapping SourceAudioMapping = SourceAudioMapping.Original,
    IReadOnlyList<StackEffect>? SourceEffects = null,
    string ClipId = "", string SourceGeneration = "", bool StableVideoClock = false,
    double MaskTimelineDuration = 0, double MaskSourceAspect = 0,
    [property: System.Text.Json.Serialization.JsonIgnore] ClipIntermediateReference? PreviewIntermediate = null,
    bool PreparedOpticalReverse = false, string SourceAudioLayout = "")
{
    public ClipTimeRemap TimeRemap => Remap ?? new();
    public double FullMaskDuration => MaskTimelineDuration>0 ? MaskTimelineDuration : MaskLocalStart+Duration;
}

/// <summary>
/// Immutable edit snapshot. Rendering must not chase live timeline objects
/// while a user trims or moves clips during the export process.
/// </summary>
internal sealed record RenderSequence(IReadOnlyList<RenderClip> Clips,
    double DurationSeconds, SequenceSettings Settings,
    IReadOnlyList<AudioTrackSettings>? AudioTracks = null,
    MasterAudioSettings? MasterAudio = null,
    // Preview windows shift t=0; automation stays in absolute sequence time.
    double AudioAutomationStart = 0,
    IReadOnlyList<TimelineTrack>? Tracks = null,
    ColourManagementSettings? ColourSettings = null,
    // Preview-only metadata. Never serialized into projects or native export jobs.
    [property: System.Text.Json.Serialization.JsonIgnore] RenderSequence? VideoHistoryOrigin = null,
    [property: System.Text.Json.Serialization.JsonIgnore] double VideoHistoryOffset = 0,
    [property: System.Text.Json.Serialization.JsonIgnore] int VideoPrerollFrames = 0,
    [property: System.Text.Json.Serialization.JsonIgnore] string? RoutingTap = null,
    int? OriginalAudioStripCount = null,
    [property: System.Text.Json.Serialization.JsonIgnore] bool RoutingTapPostFader = false,
    [property: System.Text.Json.Serialization.JsonIgnore] int? RoutingTrackTap = null,
    IReadOnlyDictionary<string, int>? PreparedBusTracks = null,
    bool TransparentComposition = false)
{
    public SequenceFrameRate FrameRate => Settings.FrameRate;
    /// <summary>Decimal rate for arithmetic; pass <see cref="FrameRate"/> to FFmpeg.</summary>
    public double FramesPerSecond => Settings.FrameRate.Value;
}

internal sealed record ExportEncoder(string Name, string Label)
{
    public override string ToString() => Label;
}

internal enum ProfessionalExportFormat
{
    Mp4, MovProRes, MovDnxHr, PngSequence
}

internal enum ProfessionalMasterProfile
{
    Standard, HighQuality, TenBit
}

internal sealed record ExportSettings(
    string Destination, string Encoder, int Width, int Height, int VideoBitrateKbps,
    int AudioBitrateKbps = 192,
    ExportVideoCodec Codec = ExportVideoCodec.H264,
    ExportEncoderMode Mode = ExportEncoderMode.Manual,
    VideoColourSpace OutputColour = VideoColourSpace.Rec709,
    bool SdrPreview = false,
    ProfessionalExportFormat Format = ProfessionalExportFormat.Mp4,
    ProfessionalMasterProfile MasterProfile = ProfessionalMasterProfile.HighQuality,
    bool TwoPass = false,
    string? SubtitleFile = null,
    string? SubtitleSrtText = null,
    SubtitleDeliveryMode CaptionDelivery = SubtitleDeliveryMode.BurnIn,
    string? CaptionSidecarText = null,
    AudioDeliveryLayout AudioLayout = AudioDeliveryLayout.Stereo)
{
    public int AudioChannels => AudioLayout == AudioDeliveryLayout.Surround51 ? 6 : 2;
}

internal sealed record ExportResult(string Encoder, bool UsedGpu, bool FellBack,
    bool CompatibilityCodec, bool UsedGpuCompositing = false)
{
    public bool UsedNativeGpuCompositing { get; init; }
}

internal sealed record RenderProgress(double Fraction, string Detail);

/// <summary>
/// Turns the complete timeline into an FFmpeg filter graph with top-to-bottom
/// video overlays and independently positioned/mixed audio clips.
/// The output is staged beside the destination and moved into place only after
/// FFmpeg has exited successfully.
/// </summary>
internal static class TimelineRenderService
{
    private const int MaxInputs = 256;
    private static readonly (string Name, string Label)[] SupportedVideoEncoders =
    {
        ("libx264", "H.264 — x264 (software)"),
        ("libopenh264", "H.264 — OpenH264 (software)"),
        ("libx265", "H.265 / HEVC — x265 (software)"),
        ("libsvtav1", "AV1 — SVT-AV1 (software)"),
        ("libaom-av1", "AV1 — libaom (software)"),
        ("av1_nvenc", "AV1 — NVIDIA NVENC"),
        ("av1_qsv", "AV1 — Intel Quick Sync"),
        ("av1_amf", "AV1 — AMD AMF"),
        ("mpeg4", "MPEG-4 Part 2 — software compatibility"),
        ("h264_nvenc", "H.264 — NVIDIA NVENC"),
        ("hevc_nvenc", "H.265 / HEVC — NVIDIA NVENC"),
        ("h264_qsv", "H.264 — Intel Quick Sync"),
        ("hevc_qsv", "H.265 / HEVC — Intel Quick Sync"),
        ("h264_amf", "H.264 — AMD AMF"),
        ("hevc_amf", "H.265 / HEVC — AMD AMF"),
        ("h264_mf", "H.264 — Windows Media Foundation"),
        ("hevc_mf", "H.265 / HEVC — Windows Media Foundation")
    };

    public static RenderSequence Capture(EditorProject project,
        bool requirePreparedStabilization = false)
    {
        using var profiling = RendererProfiler.Measure("Render snapshot capture");
        return TemporalVideoHistory.PrepareClock(CaptureSequence(project, project.ActiveSequence,
            new HashSet<string>(StringComparer.Ordinal), requirePreparedStabilization));
    }

    // Preserve the source sampling phase when the source and sequence
    // clocks differ. A one-frame input seek otherwise resets fps conversion
    // at the first decoded source frame, unlike the full export graph.
    // Reuse the bounded lead/tail clock already used by temporal effects.
    internal static bool RequiresStableSourceClock(MediaAsset? asset, SequenceFrameRate rate,
        bool audio, bool still, bool adjustment, bool remapped, RenderSequence? nested = null)
    {
        if (audio || still || adjustment || remapped) return false;
        if (nested is not null) return nested.FrameRate != rate;
        if (asset is not { HasVideo: true }) return false;
        var average = asset.FramesPerSecond;
        var nominal = asset.NominalFramesPerSecond;
        // Unknown or contradictory probe rates must not take the simple
        // seek path. A nominal/average disagreement is a VFR warning, not
        // proof that equal metadata implies constant frame duration.
        return asset.VariableFrameCadence == true || !double.IsFinite(average) || average <= 0 ||
            Math.Abs(average - rate.Value) > .001 ||
            (double.IsFinite(nominal) && nominal > 0 &&
                (Math.Abs(nominal - average) > .001 || Math.Abs(nominal - rate.Value) > .001));
    }

    private static RenderSequence CaptureSequence(EditorProject project,
        EditorSequence sequence, HashSet<string> visiting,
        bool requirePreparedStabilization)
    {
        if (!visiting.Add(sequence.Id))
            throw new InvalidOperationException("A nested sequence reference cycle was found.");
        try
        {
            if (sequence.Clips.Count == 0)
                throw new InvalidOperationException(
                    $"Add media to sequence '{sequence.Name}' before rendering.");

            var assets = project.Media.ToDictionary(m => m.Id, StringComparer.Ordinal);
            var clips = new List<RenderClip>();
            var validatedSources = new HashSet<string>(StringComparer.Ordinal);
            foreach (var clip in sequence.Clips)
            {
                if (!double.IsFinite(clip.Start) || clip.Start < 0 ||
                    !double.IsFinite(clip.Duration) || clip.Duration <= 0 ||
                    !double.IsFinite(clip.SourceIn) || clip.SourceIn < 0 ||
                    !ClipTimeRemap.IsValid(clip.TimeRemap))
                    throw new InvalidOperationException($"Clip '{clip.Name}' has invalid timing.");

                MediaAsset? asset = null;
                RenderSequence? nested = null;
                string source;
                bool still;
                bool hasAudio;
                if (clip.IsAdjustmentLayer)
                {
                    if (clip.IsAudio || clip.MediaId.Length != 0 ||
                        clip.Title is not null ||
                        !string.IsNullOrEmpty(clip.SourceSequenceId) ||
                        clip.TimeRemap.Enabled)
                        throw new InvalidOperationException(
                            "Adjustment layers must be video-track, source-free effect carriers.");
                    source = "";
                    still = false;
                    hasAudio = false;
                }
                else if (!string.IsNullOrEmpty(clip.SourceSequenceId))
                {
                    var child = project.Sequences.FirstOrDefault(seq =>
                        seq.Id == clip.SourceSequenceId) ??
                        throw new InvalidOperationException(
                            $"Clip '{clip.Name}' references a deleted sequence.");
                    nested = CaptureSequence(project, child, visiting,
                        requirePreparedStabilization);
                    if (clip.TimeRemap.Enabled)
                        throw new InvalidOperationException(
                            "Remap media inside the nested sequence rather than its reference.");
                    if (clip.SourceIn + clip.Duration > nested.DurationSeconds + .05)
                        throw new InvalidOperationException(
                            $"Nested clip '{clip.Name}' exceeds sequence '{child.Name}'. " +
                            "Trim the reference clip or restore the source sequence duration.");
                    source = "";
                    still = false;
                    hasAudio = HasAudio(nested);
                    if (clip.IsAudio && !hasAudio)
                        throw new InvalidOperationException(
                            $"Sequence '{child.Name}' contains no audio for '{clip.Name}'.");
                }
                else if (clip.Title is { } title)
                {
                    if (clip.IsAudio || clip.MediaId.Length != 0)
                        throw new InvalidOperationException(
                            "Titles must be on a video track without a media ID.");
                    if (clip.TimeRemap.Enabled)
                        throw new InvalidOperationException(
                            "Time remapping requires moving footage, not a title.");
                    if (title.Composition is not null)
                    {
                        nested = MotionCompositionService.Capture(title, sequence.Settings,
                            clip.SourceIn + clip.Duration, clip.Id);
                        source = "";
                        still = false;
                    }
                    else
                    {
                        source = GraphicOverlayService.GetOrCreateTitle(title, sequence.Settings);
                        still = true;
                    }
                    hasAudio = false;
                }
                else
                {
                    if (!assets.TryGetValue(clip.MediaId, out asset))
                        throw new InvalidOperationException(
                            $"'{clip.Name}' has no imported media source. Remove demo clips before exporting.");
                    if (!File.Exists(asset.FilePath))
                        throw new FileNotFoundException(
                            $"Source media '{asset.Name}' is offline. Relink it before exporting.",
                            asset.FilePath);
                    if (validatedSources.Add(asset.Id) && !SourceMediaSettings.IsValid(asset.SourceSettings, asset.DurationSeconds,
                        asset.HasVideo, asset.HasAudio, asset.AudioChannelLayout, validateTranscript: false))
                        throw new InvalidOperationException($"Invalid source settings for '{asset.Name}'.");
                    still = asset.IsStillImage;
                    if (clip.TimeRemap.Enabled &&
                        (still || clip.MulticamGroupId.Length > 0))
                        throw new InvalidOperationException(
                            "Time remap requires an ordinary video/audio source clip.");
                    var (earliest, latest) = clip.SourceRange();
                    if (!still && (earliest < -.02 ||
                        latest > asset.DurationSeconds + .05))
                        throw new InvalidOperationException(
                            $"Clip '{clip.Name}' extends outside its source media. Trim or relink it.");
                    if (clip.IsAudio && !asset.HasAudio || !clip.IsAudio && !asset.HasVideo)
                        throw new InvalidOperationException(
                            $"Clip '{clip.Name}' has an incompatible media stream.");
                    source = Path.GetFullPath(asset.FilePath);
                    // A continuous audio-master clip carries sound for a
                    // multicam take; switching video angles must not layer
                    // their embedded audio on top.
                    hasAudio = (clip.IsAudio || !clip.SuppressEmbeddedAudio) &&
                        (clip.IsAudio || string.IsNullOrEmpty(clip.MulticamGroupId))
                        && asset.HasAudio;
                    if (!clip.IsAudio && !still && clip.Stabilization.Enabled)
                    {
                        var prepared = VideoStabilizationService.ReadyPath(
                            source, clip.Stabilization);
                        if (prepared is null && requirePreparedStabilization)
                            throw new InvalidOperationException(
                                $"'{clip.Name}' needs stabilisation preparation. " +
                                "Select it, open Video Stabilisation in Clip Properties " +
                                "and press Analyse & prepare before exporting.");
                        // Before analysis finishes, show the original source
                        // rather than a broken FFmpeg filter. Full export
                        // requires the processed source and never silently
                        // exports unstabilised footage.
                        if (prepared is not null) source = prepared;
                    }
                }

                foreach(var mask in clip.Masks.Where(m=>m.Enabled && m.DenseMatte is not null))
                    if(!DenseSubjectCodec.SourceCompatible(mask.DenseMatte!,clip.MediaId,clip.SourceIn,clip.Duration,
                        still,clip.TimeRemap.Enabled,clip.Stabilization.Enabled))
                        throw new InvalidOperationException($"'{clip.Name}' has an AI matte with incompatible source mapping. Reanalyse or remove it.");
                var effects = clip.GetEffects();
                effects = effects with { EffectStack = RenderSnapshotReuse.DetachStack(effects.EffectStack) };
                clips.Add(new RenderClip(clip.Name, source,
                    clip.TrackIndex, clip.Start, clip.Duration,
                    still ? 0 : clip.SourceIn,
                    asset is not null && hasAudio
                        ? effects with { DialogueCleanup = SourceProcessingService.EffectiveCleanup(clip.DialogueCleanup, asset).DeepCopy() }
                        : effects, clip.IsAudio, hasAudio,
                    clip.LinkGroupId, clip.Keyframes.ToArray(),
                    clip.VideoTransition, clip.VideoFadeIn, clip.VideoFadeOut,
                    clip.AudioTransition, clip.AudioFadeIn, clip.AudioFadeOut,
                    IsStillImage: still, NestedSequence: nested,
                    Remap: clip.TimeRemap.DeepCopy(),
                    CaptionText: clip.Title?.Layout == TitleLayout.Caption
                        ? clip.Title.Text : null,
                    CaptionGroupId: clip.CaptionGroupId,
                    IsAdjustmentLayer: clip.IsAdjustmentLayer,
                    VideoTransitionSoftness: clip.VideoTransitionSoftness,
                    VideoTransitionEasing: clip.VideoTransitionEasing,
                    TransitionFullDuration: clip.Duration,
                    Fit: clip.Fit,
                    BlendMode: clip.IsAudio || clip.IsAdjustmentLayer
                        ? ClipBlendMode.Normal : clip.BlendMode,
                    Vst3Effects: RenderSnapshotReuse.DetachVst(clip.Vst3Effects),
                    SourceCorrection: !clip.IsAudio && asset?.SourceSettings.Correction is { IsNeutral: false } correction ? correction : null,
                    SourceAudioMapping: asset?.SourceSettings.AudioMapping ?? SourceAudioMapping.Original,
                    SourceAudioLayout: asset?.AudioChannelLayout ?? "",
                    SourceEffects: RenderSnapshotReuse.DetachStack(asset?.SourceSettings.Effects),
                    ClipId: clip.Id, SourceGeneration: asset?.SourceGeneration ?? "",
                    StableVideoClock: RequiresStableSourceClock(asset, sequence.Settings.FrameRate,
                        clip.IsAudio, still, clip.IsAdjustmentLayer, clip.TimeRemap.Enabled, nested),
                     MaskSourceAspect: nested?.Settings.AspectRatio??MaskGeometry.SourceAspect(asset,sequence.Settings.AspectRatio),
                    ColourInfo: nested?.TransparentComposition == true
                        ? new MediaColourInfo(Detected: SourceColourOverride.Rec709, FullRange: true, Rgb: true)
                        : asset?.ColourInfo ??
                        (nested is not null ? new MediaColourInfo(
                            Detected: project.ColourSettings.WorkingSpace switch
                            {
                                VideoColourSpace.Rec2020Pq =>
                                    SourceColourOverride.Rec2020Pq,
                                VideoColourSpace.Rec2020Hlg =>
                                    SourceColourOverride.Rec2020Hlg,
                                _ => SourceColourOverride.Rec709
                            }) : new MediaColourInfo())));
            }

            var duration = clips.Max(c => c.Start + c.Duration);
            if (!double.IsFinite(duration) || duration <= 0 || duration > 24 * 3600)
                throw new InvalidOperationException(
                    "Timeline duration must be between 0 and 24 hours.");
            var render = new RenderSequence(clips.ToArray(), duration, sequence.Settings,
                sequence.AudioTracks.Select(RenderSnapshotReuse.DetachTrack).ToArray(), RenderSnapshotReuse.DetachMaster(sequence.MasterAudio),
                Tracks: sequence.Tracks.ToArray(),
                ColourSettings: project.ColourSettings);
            var sources = TimelineNestedGraph.LeafInputs(render);
            if (sources.Count > MaxInputs)
                throw new InvalidOperationException(
                    $"Rendering {sequence.Name} needs {sources.Count} media inputs; " +
                    $"the renderer supports at most {MaxInputs}.");
            return render;
        }
        finally
        {
            visiting.Remove(sequence.Id);
        }
    }

    public static async Task<IReadOnlyList<ExportEncoder>> DetectEncodersAsync(
        CancellationToken cancellationToken = default)
    {
        var info = new ProcessStartInfo
        {
            FileName = FfmpegMediaService.FindTool("ffmpeg"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.ArgumentList.Add("-hide_banner");
        info.ArgumentList.Add("-encoders");

        await using var child = await ChildProcess.StartScheduledAsync(info, "FFmpeg encoder discovery", cancellationToken,
            GlobalResourceManager.Priority.Visible, executionLimit: TimeSpan.FromSeconds(30));
        cancellationToken = child.ExecutionToken;
        var process = child.Process;
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = child.Errors;
        await process.WaitForExitAsync(cancellationToken);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in (await stdout).Split('\n'))
        {
            // Examples: " V....D libx264 ..." and " V.S... mpeg4 ...".
            var match = Regex.Match(line, @"^\s*V[.A-Z]{5}\s+(?<encoder>[a-zA-Z0-9_]+)\b");
            if (match.Success) names.Add(match.Groups["encoder"].Value);
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"FFmpeg encoder discovery failed: {(await stderr).Trim()}");

        return SupportedVideoEncoders.Where(p => names.Contains(p.Name))
            .Select(p => new ExportEncoder(p.Name, p.Label)).ToArray();
    }

    public static int RecommendedBitrateKbps(int width, int height, int quality)
    {
        // These are practical H.264-oriented targets, not a claim that each
        // encoder will deliver identical subjective or objective quality.
        int[] standard1080 = { 4000, 8000, 14000, 24000 };
        var preset = Math.Clamp(quality, 0, standard1080.Length - 1);
        var pixelsRatio = width * (double)height / (1920 * 1080);
        return (int)Math.Round(standard1080[preset] * Math.Pow(pixelsRatio, 0.8) / 100) * 100;
    }

    public static void ValidateSettings(RenderSequence sequence, ExportSettings settings)
    {
        if (!ExportProfiles.Resolutions.Any(r =>
                r.Width == settings.Width && r.Height == settings.Height) &&
            !(settings.Width == sequence.Settings.Width &&
              settings.Height == sequence.Settings.Height))
            throw new ArgumentException("Choose a supported export resolution.");
        if (settings.VideoBitrateKbps is < 500 or > 120000 ||
            settings.AudioBitrateKbps is < 64 or > 320)
            throw new ArgumentException("Video bitrate must be 0.5–120 Mbps and audio 64–320 kbps.");
        if (!Enum.IsDefined(settings.AudioLayout)) throw new ArgumentException("Invalid audio channel layout.");
        if (settings.AudioLayout == AudioDeliveryLayout.Surround51) NativeSurroundRouting.Validate(sequence);
        if (settings.AudioLayout == AudioDeliveryLayout.Surround51 &&
            Vst3EffectRules.Active(sequence.MasterAudio?.Vst3Effects).Count != 0)
            throw new ArgumentException("5.1 output requires stereo-only master VST3 inserts to be bypassed. Submix inserts remain supported.");
        if (!Enum.IsDefined(settings.OutputColour) ||
            !ColourManagementSettings.IsValid(sequence.ColourSettings))
            throw new ArgumentException("Invalid HDR output or working colour settings.");
        if (settings.OutputColour != VideoColourSpace.Rec709 &&
            settings.Codec != ExportVideoCodec.Hevc)
            throw new ArgumentException("10-bit HDR output requires H.265/HEVC.");
        if (!Enum.IsDefined(settings.Mode) || !Enum.IsDefined(settings.Codec))
            throw new ArgumentException("Unsupported export codec or encoder selection mode.");
        if (settings.Mode == ExportEncoderMode.Manual &&
            settings.OutputColour != VideoColourSpace.Rec709 &&
            settings.Encoder != "libx265" &&
            !settings.Encoder.StartsWith("hevc_", StringComparison.Ordinal))
            throw new ArgumentException("HDR requires a 10-bit HEVC encoder.");
        if (settings.Mode == ExportEncoderMode.Manual &&
            !SupportedVideoEncoders.Any(e => e.Name == settings.Encoder))
            throw new ArgumentException("Unsupported manual video encoder.");
        if (!Enum.IsDefined(settings.Format) || !Enum.IsDefined(settings.MasterProfile))
            throw new ArgumentException("Unsupported delivery format or master profile.");
        var expectedExtension = settings.Format switch
        {
            ProfessionalExportFormat.Mp4 => ".mp4",
            ProfessionalExportFormat.MovProRes or ProfessionalExportFormat.MovDnxHr => ".mov",
            ProfessionalExportFormat.PngSequence => ".png",
            _ => throw new ArgumentException("Unsupported delivery format.")
        };
        if (!Path.GetExtension(settings.Destination).Equals(expectedExtension,
                StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"The selected delivery requires {expectedExtension}.");
        if (settings.Format != ProfessionalExportFormat.Mp4 &&
            settings.OutputColour != VideoColourSpace.Rec709)
            throw new ArgumentException(
                "Professional MOV and PNG presets currently support Rec.709 SDR only.");
        if (settings.Format == ProfessionalExportFormat.PngSequence &&
            (settings.TwoPass || settings.SubtitleFile is not null ||
             settings.SubtitleSrtText is not null))
            throw new ArgumentException(
                "PNG sequences cannot use two-pass video encoding or embedded subtitles.");
        if (settings.TwoPass && (settings.Format != ProfessionalExportFormat.Mp4 ||
            settings.Mode == ExportEncoderMode.HardwareOnly ||
            settings.Codec != ExportVideoCodec.H264))
            throw new ArgumentException(
                "Two-pass encoding requires MP4 H.264 with software x264.");
        if (settings.SubtitleFile is not null &&
            (!Path.GetExtension(settings.SubtitleFile).Equals(".srt",
                StringComparison.OrdinalIgnoreCase) ||
             (settings.SubtitleSrtText is null &&
                !File.Exists(settings.SubtitleFile)) ||
             (settings.SubtitleSrtText is null &&
                File.Exists(settings.SubtitleFile) &&
                new FileInfo(settings.SubtitleFile).Length > 10 * 1024 * 1024)))
            throw new ArgumentException("Select an existing .srt caption file under 10 MiB.");
        if (settings.Format != ProfessionalExportFormat.Mp4 &&
            settings.Mode == ExportEncoderMode.HardwareOnly)
            throw new ArgumentException(
                "ProRes, DNxHR and PNG require software encoders. Select Software only.");
        if (!Enum.IsDefined(settings.CaptionDelivery))
            throw new ArgumentException("Unsupported subtitle delivery mode.");
        if (settings.CaptionDelivery == SubtitleDeliveryMode.EmbedMovText &&
            (settings.Format != ProfessionalExportFormat.Mp4 ||
             (string.IsNullOrEmpty(settings.SubtitleSrtText) &&
              string.IsNullOrEmpty(settings.SubtitleFile))))
            throw new ArgumentException("Selectable captions require an MP4 and valid SRT cues.");
        if (settings.CaptionDelivery == SubtitleDeliveryMode.SidecarSrt &&
            (settings.Format == ProfessionalExportFormat.PngSequence ||
             string.IsNullOrWhiteSpace(settings.CaptionSidecarText) ||
             settings.CaptionSidecarText.Length > 10 * 1024 * 1024))
            throw new ArgumentException("SRT sidecar delivery requires subtitle cues and a video output.");
        if (settings.SubtitleSrtText is not null &&
            (settings.SubtitleSrtText.Length > 10 * 1024 * 1024 ||
             settings.SubtitleSrtText.Length == 0))
            throw new ArgumentException("Embedded subtitle snapshot is empty or too large.");
        if ((settings.SubtitleFile is not null || settings.SubtitleSrtText is not null) &&
            settings.Mode == ExportEncoderMode.HardwareOnly)
            throw new ArgumentException(
                "Embedded subtitle delivery currently uses software encoding. " +
                "Select Automatic or Software only.");
        if (settings.Format == ProfessionalExportFormat.MovDnxHr &&
            (settings.Width % 16 != 0 || settings.Height % 2 != 0))
            throw new ArgumentException(
                "DNxHR requires frame widths divisible by 16. " +
                "Choose a standard landscape resolution.");
        var output = Path.GetFullPath(settings.Destination);
        if (settings.SubtitleFile is not null &&
            string.Equals(Path.GetFullPath(settings.SubtitleFile), output,
                StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                "The delivery destination must not overwrite its subtitle input.");
        // Nested sequences have no direct SourcePath. Inspect ALL real leaf
        // inputs so exporting a parent cannot overwrite media used inside
        // one of its descendants.
        if (TimelineNestedGraph.LeafInputs(sequence).Any(c => string.Equals(
                c.SourcePath, output, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Cannot export over a source video or audio file.");
    }

    /// <summary>Uses a filter-script file to avoid Windows' command-line limit.</summary>
    public static string BuildFilterGraph(RenderSequence sequence, ExportSettings settings,
        bool includeVideo = true, bool includeAudio = true,
        bool padAudio = false, bool hardwareVideo = false,
        bool cudaCompositing = false)
    {
        // One backend-independent planning/validation stage for the preview,
        // background-cache, benchmark, MP4 and professional export paths.
        // FFmpeg remains the production backend for Phase 2: it serialises
        // the same established filters, preserving existing image/audio
        // output, while the typed DAG is available to future native engines.
        if (includeVideo) sequence = TemporalVideoHistory.PrepareClock(sequence);
        var request = RenderGraphRequest.From(settings,
            includeVideo, includeAudio, padAudio);
        var plan = RenderExecutionGraphBuilder.Build(sequence, request);
        return FfmpegRenderGraphBackend.Instance.Compile(
            plan, settings, hardwareVideo, cudaCompositing);
    }

    /// <summary>
    /// Retained reference serializer for parity diagnostics. It is not used
    /// for normal graph execution. Keep in sync with existing builders until
    /// a second native backend can execute typed nodes directly.
    /// </summary>
    internal static string BuildLegacyFilterGraph(RenderSequence sequence,
        ExportSettings settings, bool includeVideo = true,
        bool includeAudio = true, bool padAudio = false,
        bool hardwareVideo = false, bool cudaCompositing = false)
    {
        if (includeVideo) sequence = TemporalVideoHistory.PrepareClock(sequence);
        if (sequence.Clips.Any(c => c.NestedSequence is not null))
            return TimelineNestedGraph.Build(sequence, settings, includeVideo,
                includeAudio, padAudio, hardwareVideo, cudaCompositing);
        return BuildPlainFilterGraph(sequence, settings, includeVideo,
            includeAudio, padAudio, hardwareVideo, cudaCompositing);
    }

    internal static bool ConsumesVideo(RenderSequence sequence, RenderClip clip) =>
        !clip.IsAudio && (sequence.Tracks is null || clip.TrackIndex < 0 ||
            clip.TrackIndex >= sequence.Tracks.Count || sequence.Tracks[clip.TrackIndex].Visible);

    internal static string BuildPlainFilterGraph(RenderSequence sequence, ExportSettings settings,
        bool includeVideo = true, bool includeAudio = true,
        bool padAudio = false, bool hardwareVideo = false,
        bool cudaCompositing = false, bool letterbox = true, bool transparent = false)
    {
        if (transparent && (!includeVideo || includeAudio || cudaCompositing || hardwareVideo ||
            (sequence.TransparentComposition
                ? VideoColourManagement.Hdr(sequence.ColourSettings?.WorkingSpace ?? VideoColourSpace.Rec709) ||
                    sequence.Clips.Any(c => c.IsAudio || c.IsAdjustmentLayer || c.NestedSequence is not null)
                : sequence.Clips.Count != 1 || sequence.Clips[0].IsAdjustmentLayer ||
                    sequence.Clips[0].NestedSequence is not null || sequence.Clips[0].BlendMode != ClipBlendMode.Normal) ||
            settings.OutputColour != (sequence.ColourSettings?.WorkingSpace ?? VideoColourSpace.Rec709) ||
            (settings.SdrPreview && VideoColourManagement.Hdr(settings.OutputColour))))
            throw new NotSupportedException("Transparent intermediate requires one independent clip in the original working transfer.");
        if (hardwareVideo && cudaCompositing)
            throw new ArgumentException("D3D11 hardware frames cannot be passed to CUDA compositing.");
        var output = new StringBuilder();
        if (includeAudio && sequence.VideoPrerollFrames > 0)
            throw new InvalidOperationException("Video history windows must be rendered separately from audio.");
        // Video-only graphs have an integer frame contract. Round the
        // canvas duration UP to that exact rational frame boundary so FFmpeg's
        // duration-to-frame conversion cannot omit the last partial frame.
        // Mixed audio/video delivery retains its original sample duration.
        var seconds = Number(includeVideo && !includeAudio
            ? SequenceTimecode.VideoDuration(sequence.DurationSeconds, sequence.FrameRate, sequence.VideoPrerollFrames)
            : sequence.DurationSeconds + sequence.VideoPrerollFrames / sequence.FramesPerSecond);
        var colour = sequence.ColourSettings ?? new ColourManagementSettings();
        var working = colour.WorkingSpace;
        bool hdrAlpha=transparent && VideoColourManagement.Hdr(working);
        var hdrTags="setparams=range=limited:color_primaries=bt2020:color_trc=" +
            VideoColourManagement.TransferTag(working)+":colorspace=bt2020nc";
        if (cudaCompositing && VideoColourManagement.Hdr(working))
            throw new InvalidOperationException(
                "10-bit HDR compositing uses the high precision software pipeline.");
        if (cudaCompositing && sequence.Clips.Any(c =>
            ProfessionalTransitionLibrary.IsProfessional(c.VideoTransition)))
            throw new InvalidOperationException(
                "Advanced spatial and motion transitions use the existing " +
                "software compositor; the encoder may still use GPU acceleration.");
        if (cudaCompositing && sequence.Clips.Any(c => c.BlendMode != ClipBlendMode.Normal))
            throw new InvalidOperationException(
                "Blend modes use the software compositor; the encoder may still use GPU acceleration.");
        // Source-free adjustment clips never consume an FFmpeg input, but
        // all media/video/audio tags must use the same compact numbering.
        var sourceIndices = new int[sequence.Clips.Count];
        var sourceCount = 0;
        for (var i = 0; i < sequence.Clips.Count; i++)
        {
            sourceIndices[i] = sourceCount;
            if (!sequence.Clips[i].IsAdjustmentLayer) sourceCount++;
        }
        // Composite on the sequence canvas: its aspect ratio, fitted inside
        // the requested output box. The root graph letterboxes/pillarboxes
        // the canvas to the output size; nested sequences hand their bare
        // canvas to the parent, which fits it like any other source.
        var (canvasWidth, canvasHeight) = sequence.Settings.FitWithin(
            settings.Width, settings.Height);
        // Position X/Y are stored in preview-canvas pixels (960 wide for 16:9).
        var positionSpace = sequence.Settings.FitWithin(
            FfmpegMediaService.PreviewWidth, FfmpegMediaService.PreviewHeight);
        var pixelScale = canvasWidth / (double)positionSpace.Width;
        if (includeVideo)
        {
        if(hdrAlpha)
        {
            // Separate opaque colour and coverage placement avoids the
            // 10-bit overlay's partially transparent destination arithmetic.
            var black=$"color=c=black:s={canvasWidth}x{canvasHeight}:r={sequence.FrameRate.Ffmpeg}:d={seconds},format=yuv444p10le,";
            output.Append(black+hdrTags+"[base0];");
            output.Append(black+"lutyuv=y=0,setparams=range=limited[alphaBase];");
        }
        else output.Append($"color=c={(transparent ? "black@0" : "black")}:s={canvasWidth}x{canvasHeight}:r={sequence.FrameRate.Ffmpeg}:d={seconds}," +
            (cudaCompositing ? "format=yuv420p,hwupload[base0];" :
                VideoColourManagement.CompositorBase(working)));

        // Lower video tracks behind upper tracks; adjustment clips process
        // the already composited layers *at their point in this ordering*.
        var sorted = sequence.Clips.Select((clip, index) =>
            (clip, index: sourceIndices[index], originalIndex: index))
            .Where(item => ConsumesVideo(sequence, item.clip))
            .OrderByDescending(item => item.clip.TrackIndex)
            .ThenBy(item => item.clip.IsAdjustmentLayer ? 1 : 0)
            .ThenBy(item => item.clip.Start)
            .ThenBy(item => item.originalIndex)
            .ToArray();

        for (var layer = 0; layer < sorted.Length; layer++)
        {
            var (clip, index, _) = sorted[layer];
            if (clip.IsAdjustmentLayer)
            {
                if (cudaCompositing)
                    throw new InvalidOperationException(
                        "Adjustment layer compositing uses the established software FFmpeg path.");
                var trackOpacityForLayer = sequence.Tracks is { } definitions &&
                    clip.TrackIndex >= 0 && clip.TrackIndex < definitions.Count
                        ? definitions[clip.TrackIndex].Opacity : 1;
                output.Append(AdjustmentLayerFilterBuilder.Build(
                    clip, layer, trackOpacityForLayer,
                    VideoColourManagement.Hdr(working) ? 10 : 8, pixelScale,
                    Math.Max(sequence.Settings.Width,sequence.Settings.Height),
                    new MaskRasterTiming(canvasWidth,canvasHeight,sequence.FrameRate,
                        sequence.DurationSeconds+sequence.VideoPrerollFrames/sequence.FramesPerSecond,-clip.Start),sequence.FrameRate));
                continue;
            }
            var frames = clip.Keyframes;
            var angle = ClipEffectFilterBuilder.Curve(clip.Effects, frames,
                ClipKeyframeProperty.Rotation);
            var zoom = ClipEffectFilterBuilder.Curve(clip.Effects, frames,
                ClipKeyframeProperty.Zoom);
            var scale = canvasWidth / (double)positionSpace.Width;
            // Overlay evaluates x/y against the sequence clock, unlike
            // rotate/scale which run before the clip's PTS shift.
            var clipClock = $"(t-{Number(clip.Start)})";
            var x = ClipEffectFilterBuilder.Curve(clip.Effects, frames,
                ClipKeyframeProperty.PositionX, clipClock);
            var y = ClipEffectFilterBuilder.Curve(clip.Effects, frames,
                ClipKeyframeProperty.PositionY, clipClock);

            output.Append($"[{index}:v:0]");
            if (hardwareVideo) output.Append("hwdownload,format=nv12|p010le,");
            output.Append(TimeRemapFilterBuilder.Video(clip,
                sequence.FrameRate));
            output.Append(VideoColourManagement.Input(clip, colour));
            output.Append(CanvasScale(clip.Fit, canvasWidth, canvasHeight) + ",setsar=1,format=" +
                VideoColourManagement.ClipFormat(working));
            // Source correction is inherited before any clip-local effect or effects mask.
            output.Append(SourceProcessingService.Video(clip.SourceCorrection, clip.SourceEffects, layer,
                VideoColourManagement.Hdr(working) ? 10 : 8, pixelScale));
            var rasterTiming=new MaskRasterTiming(canvasWidth,canvasHeight,sequence.FrameRate,clip.Duration)
                .Fit(clip.Fit,clip.MaskSourceAspect>0?clip.MaskSourceAspect:(double)canvasWidth/canvasHeight);
            var effectsMasks = clip.Effects.Masks?.Where(mask => mask.Enabled &&
                mask.Application == MaskApplication.Effects).ToArray() ?? Array.Empty<ClipMask>();
            if (effectsMasks.Length > 0)
                output.Append($",split=3[maskoriginal{layer}][maskcoverage{layer}][maskinput{layer}];[maskinput{layer}]null");
            output.Append(ClipEffectFilterBuilder.Preset(clip.Effects.EffectPreset));
            // Per-clip correction before compositing; preview and export share this path.
            output.Append(ClipEffectFilterBuilder.ColourGrade(clip.Effects.Grade,
                VideoColourManagement.Hdr(working) ? 10 : 8));
            // The new ordered stack runs after legacy style/base grade and
            // before transforms/compositing, preserving effect order.
            output.Append(StackEffectFilterBuilder.Video(clip.SoftwareEffectStack ?? clip.Effects.EffectStack,
                layer, clip.SoftwareEffectTimeOffset,
                bitDepth: VideoColourManagement.Hdr(working) ? 10 : 8,
                pixelScale: pixelScale, motionFlowRate: sequence.FrameRate));
            if (effectsMasks.Length > 0)
            {
                var hdrMask = VideoColourManagement.Hdr(working);
                var maskFormat = hdrMask ? "yuva444p10le" : "gbrap";
                output.Append($",format={maskFormat}[maskfiltered{layer}];[maskcoverage{layer}]null");
                output.Append(ClipMaskFilterBuilder.CoverageRaster(effectsMasks, clip.MaskLocalStart, hdrMask ? 10 : 8,
                    $"maskrasterfx{layer}_",Math.Max(sequence.Settings.Width,sequence.Settings.Height),rasterTiming));
                output.Append($"[maskweight{layer}];[maskoriginal{layer}]format={maskFormat}[maskbase{layer}];" +
                    $"[maskbase{layer}][maskfiltered{layer}][maskweight{layer}]maskedmerge=planes=7[maskresult{layer}];[maskresult{layer}]null");
            }
            // Keying is independent of any mask limiting colour/effect
            // processing, but precedes the visibility/rotoscope masks.
            output.Append(VideoKeyFilterBuilder.Video(clip.Effects.Key));
            output.Append(ClipMaskFilterBuilder.VideoRaster(clip.Effects.Masks?.Where(mask =>
                mask.Application == MaskApplication.Clip), clip.MaskLocalStart,
                VideoColourManagement.Hdr(working) ? 10 : 8,$"maskrasterclip{layer}_",
                referencePixels:Math.Max(sequence.Settings.Width,sequence.Settings.Height),timing:rasterTiming));
            output.Append(CornerPinFilter.Video(clip.Effects.Masks,clip.MaskLocalStart,
                VideoColourManagement.Hdr(working) ? 10 : 8));

            if (Math.Abs(clip.Effects.RotationDegrees) > .0001 ||
                ClipEffectFilterBuilder.Animated(frames, ClipKeyframeProperty.Rotation))
            {
                output.Append($",rotate=a=({angle})*PI/180:");
                // Constant enclosing diagonal prevents animated rotation
                // from clipping corners when its angle changes.
                output.Append("ow=ceil(hypot(iw\\,ih)/2)*2:oh=ow:c=none");
            }
            if (Math.Abs(clip.Effects.Zoom - 1) > .0001 ||
                ClipEffectFilterBuilder.Animated(frames, ClipKeyframeProperty.Zoom))
                output.Append($",scale=w=trunc(iw*({zoom})):h=trunc(ih*({zoom})):eval=frame");

            output.Append(ProfessionalTransitionFilterBuilder.Zoom(clip));
            var trackOpacity = sequence.Tracks is { } tracks &&
                clip.TrackIndex >= 0 && clip.TrackIndex < tracks.Count
                    ? tracks[clip.TrackIndex].Opacity : 1;
            var effectiveOpacity = clip.Effects.Opacity * trackOpacity;
            if (effectiveOpacity < 0.99999)
                // Keep the HDR alpha operation in 10-bit YUV. An RGB
                // colorchannelmixer round trip can clip wide-gamut samples
                // even though only alpha was requested.
                output.Append(VideoColourManagement.Hdr(working)
                    ? $",lut=a=val*{Number(effectiveOpacity)}"
                    : $",colorchannelmixer=aa={Number(effectiveOpacity)}");

            var fadeIn = Math.Max(0, clip.VideoFadeIn);
            var fadeOut = Math.Max(0, clip.VideoFadeOut);
            if (ProfessionalTransitionLibrary.IsProfessional(clip.VideoTransition))
                output.Append(ProfessionalTransitionFilterBuilder.VideoAlpha(
                    clip, VideoColourManagement.Hdr(working),
                    canvasWidth, canvasHeight, scale));
            else if (clip.VideoTransition != VideoTransitionKind.None)
            {
                // Preview windows cut into transition intervals. At most 3s
                // of cloned pre-roll retains the correct fade phase on seek.
                if (clip.VideoFadeLead > 0)
                    output.Append($",tpad=start_duration={Number(clip.VideoFadeLead)}:start_mode=clone");
                var alpha = clip.VideoTransition == VideoTransitionKind.Dissolve ? ":alpha=1" : "";
                if (fadeIn > 0)
                    output.Append($",fade=t=in:st=0:d={Number(fadeIn)}{alpha}");
                if (fadeOut > 0)
                    output.Append($",fade=t=out:st={Number(clip.VideoFadeOutAt ?? (clip.Duration - fadeOut))}:d={Number(fadeOut)}{alpha}");
                if (clip.VideoFadeLead > 0)
                    output.Append($",trim=start={Number(clip.VideoFadeLead)}:duration={Number(clip.Duration)},setpts=PTS-STARTPTS");
            }

            if (cudaCompositing)
                output.Append(",format=yuva420p,hwupload");
            output.Append($",setpts=PTS+{Number(clip.Start)}/TB[video{layer}];");
            var motion = ProfessionalTransitionFilterBuilder.MotionOffset(clip);
            var placeX = $"x=(W-w)/2+(({x})*{Number(scale)})+({motion.X}):";
            var placeY = $"y=(H-h)/2+(({y})*{Number(scale)})+({motion.Y}):";
            if(hdrAlpha)
            {
                var place=placeX+placeY+"eval=frame:format=yuv444p10:repeatlast=0:eof_action=pass";
                output.Append($"[video{layer}]format=yuva444p10le,{hdrTags},split=2[hdrColour][hdrCoverage];");
                output.Append($"[hdrColour]format=yuv444p10le,{hdrTags}[hdrOpaque];");
                output.Append("[hdrCoverage]alphaextract,scale=in_range=full:out_range=full,format=yuv444p10le,setparams=range=limited[hdrAlphaPlane];");
                output.Append($"[base{layer}][hdrOpaque]overlay={place}[hdrPlacedColour];");
                output.Append($"[alphaBase][hdrAlphaPlane]overlay={place}[hdrPlacedAlpha];");
                output.Append($"[hdrPlacedColour][hdrPlacedAlpha]mergeplanes=0x00010210:format=yuva444p10le,{hdrTags}[base{layer+1}];");
                continue;
            }
            if (BlendFilterBuilder.Applies(clip.BlendMode, working, cudaCompositing))
            {
                output.Append(BlendFilterBuilder.Composite(clip.BlendMode, layer,
                    placeX + placeY, canvasWidth, canvasHeight,
                    sequence.FrameRate.Ffmpeg, seconds,
                    VideoColourManagement.OverlayOptions(working, cudaCompositing),
                    transparentBase: sequence.TransparentComposition));
                continue;
            }
            output.Append($"[base{layer}][video{layer}]" +
                (cudaCompositing ? "overlay_cuda=" : "overlay="));
            output.Append(placeX);
            output.Append(placeY);
            output.Append(VideoColourManagement.OverlayOptions(working, cudaCompositing) +
                $"[base{layer + 1}];");
        }
        var outputProfile = settings.SdrPreview ?
            VideoColourSpace.Rec709 : settings.OutputColour;
        output.Append($"[base{sorted.Length}]");
        if (cudaCompositing) output.Append("hwdownload,format=yuv420p,");
        if (letterbox && (canvasWidth != settings.Width || canvasHeight != settings.Height))
            output.Append($"pad={settings.Width}:{settings.Height}:(ow-iw)/2:(oh-ih)/2:color={(transparent ? "black@0" : "black")},");
        if (sequence.VideoPrerollFrames > 0)
            output.Append($"trim=start_frame={sequence.VideoPrerollFrames},setpts=PTS-STARTPTS,");
        output.Append(hdrAlpha ? $"format=yuva444p10le,{hdrTags}[vout];" :
            transparent ? "format=bgra[vout];" : VideoColourManagement.Final(working, outputProfile, colour));
        }

        if (includeAudio)
        {
            // Linked video/audio clips contribute only the linked audio clip.
            // Every other audio-bearing source feeds its assigned track bus.
            var audio = sequence.Clips.Select((clip, i) =>
                (clip, index: sourceIndices[i]))
                .Where(item => item.clip.HasAudio && (
                    item.clip.IsAudio ||
                    string.IsNullOrEmpty(item.clip.LinkGroupId) ||
                    !sequence.Clips.Any(other => other.IsAudio &&
                        other.LinkGroupId == item.clip.LinkGroupId)))
                .ToArray();
            var settingsByTrack = sequence.AudioTracks;
            AudioTrackSettings Strip(int track) => settingsByTrack is not null &&
                track < settingsByTrack.Count ? settingsByTrack[track] : new AudioTrackSettings();
            var anySolo = Enumerable.Range(0, settingsByTrack?.Count ?? 5)
                .Any(i => Strip(i).Solo);
            // Never construct disconnected filter outputs for muted/non-solo
            // tracks. This also avoids decoding audio that cannot be heard.
            audio = audio.Where(item =>
                !Strip(item.clip.TrackIndex).Mute &&
                (!anySolo || Strip(item.clip.TrackIndex).Solo)).ToArray();
            var surround = settings.AudioLayout == AudioDeliveryLayout.Surround51 &&
                sequence.RoutingTap is null && !sequence.RoutingTrackTap.HasValue;
            if (surround) NativeSurroundRouting.Validate(sequence);
            for (var n = 0; n < audio.Length; n++)
            {
                var (clip, index) = audio[n];
                var delaySamples = Math.Max(0L, (long)Math.Round(clip.Start * 48000));
                output.Append($"[{index}:a:0]");
                output.Append(SourceProcessingService.AudioMapping(clip.SourceAudioMapping));
                output.Append(TimeRemapFilterBuilder.Audio(clip,
                    sequence.FramesPerSecond));
                output.Append(surround && NativeSurroundRouting.IsTrack(sequence, clip.TrackIndex)
                    ? SourceProcessingService.AudioAfterTiming(clip.SourceEffects, NativeSurroundRouting.Normalize(clip.SourceAudioLayout))
                    : SourceProcessingService.AudioAfterTiming(clip.SourceEffects));
                var gain = ClipEffectFilterBuilder.VolumeExpression(clip.Effects, clip.Keyframes);
                output.Append($"volume={gain}:eval=frame");
                output.Append(StackEffectFilterBuilder.Audio(clip.Effects.EffectStack));
                output.Append(DialogueCleanupFilterBuilder.Audio(clip.Effects.DialogueCleanup));
                // Sample delays are expressed in the common 48 kHz rate.
                // Keep exact clip scheduling even at fractional frame rates.
                output.Append(",aresample=48000,");
                if (clip.AudioTransition != AudioTransitionKind.None)
                {
                    var inSeconds = Math.Max(0, clip.AudioFadeIn);
                    var outSeconds = Math.Max(0, clip.AudioFadeOut);
                    if (clip.AudioFadeLead > 0)
                        output.Append($"adelay={Math.Max(0L, (long)Math.Round(clip.AudioFadeLead * 48000))}S:all=1,");
                    if (inSeconds > 0)
                        output.Append($"afade=t=in:st=0:d={Number(inSeconds)},");
                    if (outSeconds > 0)
                        output.Append($"afade=t=out:st={Number(clip.AudioFadeOutAt ?? (clip.Duration - outSeconds))}:d={Number(outSeconds)},");
                    if (clip.AudioFadeLead > 0)
                        output.Append($"atrim=start={Number(clip.AudioFadeLead)}:duration={Number(clip.Duration)},asetpts=PTS-STARTPTS,");
                }
                output.Append($"adelay={delaySamples}S:all=1[audio{n}];");
            }

            var buses = new List<string>();
            var tapping = sequence.RoutingTap is not null || sequence.RoutingTrackTap.HasValue;
            var routed = AudioRoutingGraph.ActiveHere(sequence) || surround || tapping;
            var rawTracks = new Dictionary<int, string>();
            foreach (var group in audio.Select((item, n) => (item.clip.TrackIndex, n))
                         .GroupBy(item => item.TrackIndex).OrderBy(group => group.Key))
            {
                var strip = Strip(group.Key);
                if (strip.Mute || (anySolo && !strip.Solo)) continue;
                var members = group.ToArray();
                foreach (var member in members)
                    output.Append($"[audio{member.n}]");
                if (members.Length > 1)
                    output.Append($"amix=inputs={members.Length}:duration=longest:normalize=0,");
                if (routed)
                {
                    var raw = $"[routeRaw{group.Key}]";
                    output.Append("anull" + raw + ";");
                    rawTracks.Add(group.Key, raw);
                }
                else
                {
                    output.Append(AudioMixerFilterBuilder.TrackFilters(strip,
                        sequence.AudioAutomationStart));
                    output.Append($"[track{group.Key}];");
                    buses.Add($"[track{group.Key}]");
                }
            }

            if (routed)
                buses = AudioRoutingGraph.Append(output, sequence, rawTracks, seconds, surround);
            else
            {
            // Duck the first enabled music strip against a different
            // audible audio lane. Track IDs travel with mixer settings
            // during reorders, preserving ducking even when indices change.
            var audioStart = sequence.Tracks?.Count(t =>
                t.Kind == TimelineTrackKind.Video) ?? 3;
            var duckIndex = Enumerable.Range(audioStart,
                    Math.Max(0, (settingsByTrack?.Count ?? 5) - audioStart))
                .FirstOrDefault(i => Strip(i).DuckingEnabled &&
                    buses.Contains($"[track{i}]"), -1);
            if (duckIndex >= 0)
            {
                var detector = Enumerable.Range(audioStart,
                        Math.Max(0, (settingsByTrack?.Count ?? 5) - audioStart))
                    .Where(i => i != duckIndex && buses.Contains($"[track{i}]"))
                    .LastOrDefault(-1);
                if (detector >= 0)
                {
                    output.Append($"[track{detector}]asplit=2" +
                        $"[track{detector}programme][track{detector}send];");
                    output.Append($"[track{detector}send]apad=pad_dur=" + seconds +
                        ",atrim=duration=" + seconds +
                        $",asetpts=PTS-STARTPTS[track{detector}detector];");
                    output.Append($"[track{duckIndex}][track{detector}detector]" +
                        AudioMixerFilterBuilder.DuckingFilter(Strip(duckIndex)) +
                        $"[track{duckIndex}ducked];");
                    buses[buses.IndexOf($"[track{duckIndex}]")] =
                        $"[track{duckIndex}ducked]";
                    buses[buses.IndexOf($"[track{detector}]")] =
                        $"[track{detector}programme]";
                }
            }

            }

            if (buses.Count == 0)
            {
                // Muting all tracks must produce silence, not an invalid
                // unmapped [aout] when there are still audio-bearing inputs.
                if (padAudio || HasAudio(sequence))
                    output.Append($"anullsrc=r=48000:cl={(surround ? "5.1" : "stereo")},atrim=duration={seconds},asetpts=PTS-STARTPTS[aout];");
            }
            else
            {
                foreach (var bus in buses) output.Append(bus);
                if (buses.Count > 1)
                    output.Append($"amix=inputs={buses.Count}:duration=longest:normalize=0,");
                output.Append(tapping ? "anull," : AudioMixerFilterBuilder.MasterFilters(
                    sequence.MasterAudio ?? new MasterAudioSettings()));
                if (padAudio) output.Append($"apad=pad_dur={seconds},");
                output.Append($"atrim=duration={seconds},asetpts=PTS-STARTPTS[aout];");
            }
        }
        return output.ToString().TrimEnd(';');
    }

    /// <summary>
    /// Size a clip to the canvas. Fill keeps the oversized picture (no crop)
    /// so Position X/Y can pan it; the canvas-sized base clips the overflow.
    /// </summary>
    internal static string CanvasScale(CanvasFit fit, int canvasWidth, int canvasHeight) => fit switch
    {
        CanvasFit.Fill => $"scale={canvasWidth}:{canvasHeight}:force_original_aspect_ratio=increase:force_divisible_by=2",
        CanvasFit.Stretch => $"scale={canvasWidth}:{canvasHeight}",
        _ => $"scale={canvasWidth}:{canvasHeight}:force_original_aspect_ratio=decrease"
    };

    public static bool HasAudio(RenderSequence sequence) => sequence.Clips.Any(clip =>
        clip.HasAudio && (clip.IsAudio ||
            string.IsNullOrEmpty(clip.LinkGroupId) ||
            !sequence.Clips.Any(other => other.IsAudio && other.LinkGroupId == clip.LinkGroupId)));

    public static async Task<ExportResult> RenderAsync(RenderSequence sequence,
        ExportSettings settings, IProgress<RenderProgress>? progress,
        CancellationToken token, bool background = false)
    {
        ValidateSettings(sequence, settings);
        using var admission = background
            ? await GpuWorkloadAdmission.Shared.AcquireAsync(
                GpuWorkloadAdmission.Work.ExplicitRender, token)
            : GpuWorkloadAdmission.Shared.BeginExport();
        // The foreground export lease prevents new lookahead, but a previous
        // reservation may still own its native device. Wait for the logical
        // withdrawal (successful close or fault quarantine) before choosing
        // GPU/software; this does not wait indefinitely for a hung driver.
        if (!background)
            await GpuWorkloadAdmission.Shared.WaitForPreviewWithdrawalAsync(token);
        // Prepare plug-in clips/track buses/master exactly once for *every*
        // export format and every FFmpeg encoder retry. The isolated worker
        // may fail, in which case export stops instead of silently losing
        // the user's effects or replacing an existing output file.
        await using var vst3 = await Vst3AudioPreparation.PrepareAsync(
            sequence, token, progress, surround: settings.AudioLayout == AudioDeliveryLayout.Surround51);
        sequence = vst3.Sequence;
        if (settings.CaptionDelivery != SubtitleDeliveryMode.BurnIn)
            sequence = CaptionDeliveryService.WithoutBurnedCaptions(sequence);
        var professional = settings.Format != ProfessionalExportFormat.Mp4 ||
            settings.TwoPass || settings.SubtitleFile is not null ||
            settings.SubtitleSrtText is not null;
        // Try the optional native video backend independently of the CLI
        // encoder list. A rejected/failed native session cannot overwrite
        // the existing delivery and retries the unchanged encoder pipeline.
        var nativeFellBack = false;
        if (!professional && NativeGpuExportService.ShouldTry(sequence, settings, background))
        {
            try
            {
                return await NativeGpuExportService.RenderAsync(
                    sequence, settings, progress, token);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                nativeFellBack = true;
                progress?.Report(new RenderProgress(0,
                    "Native GPU export unavailable (" + ex.Message +
                    "). Retrying the established FFmpeg exporter…"));
            }
        }
        token.ThrowIfCancellationRequested();
        await using var motion = await NativeMotionCompositionPreparation.PrepareAsync(sequence, settings, progress, token);
        sequence = motion.Sequence;
        if (professional)
            return await ProfessionalRenderService.RenderAsync(sequence, settings, progress, token, background);
        await using var reverse=await OpticalReversePreparation.PrepareAsync(sequence,token);
        sequence=reverse.Sequence;
        var available = await DetectEncodersAsync(token);
        var candidates = ExportProfiles.Candidates(settings, available);
        if (!GpuWorkloadAdmission.Shared.NativeGpuAllowed)
        {
            candidates = candidates.Where(e => !ExportProfiles.NeedsProbe(e.Name)).ToArray();
            if (candidates.Count == 0) GpuWorkloadAdmission.Shared.RequireNativeGpu();
        }
        if (candidates.Count == 0)
            throw new InvalidOperationException(settings.Mode switch
            {
                ExportEncoderMode.HardwareOnly =>
                    "No compatible GPU encoder is compiled into this FFmpeg build. Select Automatic or Software.",
                ExportEncoderMode.SoftwareOnly =>
                    "No compatible software encoder was found for the requested codec. Select H.264 or Automatic.",
                ExportEncoderMode.Manual =>
                    $"The bundled FFmpeg build does not include '{settings.Encoder}'.",
                _ => "No usable encoder is compiled for this codec. Choose another codec or install a compatible FFmpeg build."
            });

        string? lastFailure = null;
        for (var index = 0; index < candidates.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var candidate = candidates[index];
            // Quarantine may occur while a preceding attempt is draining.
            if (ExportProfiles.NeedsProbe(candidate.Name) &&
                !GpuWorkloadAdmission.Shared.NativeGpuAllowed)
            {
                lastFailure = GpuWorkloadAdmission.Shared.NativeQuarantineReason;
                continue;
            }
            if (ExportProfiles.NeedsProbe(candidate.Name))
            {
                progress?.Report(new RenderProgress(0,
                    $"Checking {candidate.Label} on this machine…"));
                var probe = await ExportProfiles.ProbeAsync(candidate.Name,
                    settings.Width, settings.Height, settings.VideoBitrateKbps, token,
                    tenBit: settings.OutputColour != VideoColourSpace.Rec709);
                if (!probe.Success)
                {
                    lastFailure = $"{candidate.Name}: {probe.Reason}";
                    progress?.Report(new RenderProgress(0,
                        $"Encoder unavailable ({candidate.Name}). Trying another…"));
                    continue;
                }
            }

            try
            {
                if (ExportProfiles.NeedsProbe(candidate.Name))
                    GpuWorkloadAdmission.Shared.RequireNativeGpu();
                progress?.Report(new RenderProgress(0,
                    $"Encoding with {candidate.Label}" +
                    (index == 0 ? "…" : " (fallback)…")));
                // Keep the encoding choice independent of the compositor. A
                // CUDA filter error must not force a different codec or
                // erase an existing export: retry this encoder on the proven
                // CPU graph before moving to the next encoder candidate.
                var useCuda = settings.OutputColour == VideoColourSpace.Rec709 &&
                    ExportProfiles.IsGpu(candidate.Name) &&
                    GpuCompositingSupport.CanTry(sequence);
                var compositedOnCuda = false;
                var compositorFellBack = false;
                if (useCuda)
                {
                    try
                    {
                        progress?.Report(new RenderProgress(0,
                            "Compositing video layers on the CUDA GPU…"));
                        await RenderAttemptAsync(sequence,
                            settings with { Encoder = candidate.Name }, progress, token,
                            cudaCompositing: true, background: background);
                        compositedOnCuda = true;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        GpuCompositingSupport.MarkUnavailable();
                        compositorFellBack = true;
                        progress?.Report(new RenderProgress(0,
                            "CUDA compositing unavailable (" + ex.Message +
                            "). Retrying CPU compositing with the same encoder…"));
                        await RenderAttemptAsync(sequence,
                            settings with { Encoder = candidate.Name }, progress, token,
                            background: background);
                    }
                }
                else
                    await RenderAttemptAsync(sequence,
                        settings with { Encoder = candidate.Name }, progress, token,
                        background: background);
                return new ExportResult(candidate.Name,
                    ExportProfiles.IsGpu(candidate.Name),
                    nativeFellBack || index != 0 || compositorFellBack,
                    ExportProfiles.IsCompatibilityFallback(candidate.Name),
                    compositedOnCuda);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (settings.Mode != ExportEncoderMode.Manual &&
                                       !token.IsCancellationRequested)
            {
                lastFailure = $"{candidate.Name}: {ex.Message}";
                progress?.Report(new RenderProgress(0,
                    $"Render failed with {candidate.Name}. Trying an alternative…"));
            }
        }

        throw new InvalidOperationException(
            "No compatible video encoder could complete the export. " +
            (lastFailure ?? "Check FFmpeg installation and graphics drivers."));
    }

    /// <summary>
    /// One transactional output attempt, always writing a fresh temporary MP4.
    /// A failed GPU render can be retried with software without replacing a
    /// previous export or leaking an incomplete .mp4 into the destination.
    /// </summary>
    private static async Task RenderAttemptAsync(RenderSequence sequence,
        ExportSettings settings, IProgress<RenderProgress>? progress,
        CancellationToken token, bool cudaCompositing = false,
        bool background = false)
    {
        using var profiling = RendererProfiler.Measure(
            cudaCompositing ? "CUDA-assisted export wall" : "FFmpeg export wall");
        var destination = Path.GetFullPath(settings.Destination);
        var outputDirectory = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(outputDirectory);
        var temporaryFile = Path.Combine(outputDirectory,
            $".crypticvideo-{Guid.NewGuid():N}.mp4");
        var filterScript = Path.Combine(Path.GetTempPath(),
            $"crypticvideo-render-{Guid.NewGuid():N}.txt");

        try
        {
            await File.WriteAllTextAsync(filterScript,
                BuildFilterGraph(sequence, settings, cudaCompositing: cudaCompositing), token);
            if (cudaCompositing || ExportProfiles.NeedsProbe(settings.Encoder))
                GpuWorkloadAdmission.Shared.RequireNativeGpu();

            var info = new ProcessStartInfo
            {
                FileName = FfmpegMediaService.FindTool("ffmpeg"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in new[] { "-hide_banner", "-loglevel", "error",
                "-nostdin", "-stats_period", "0.3", "-progress", "pipe:1" })
                info.ArgumentList.Add(arg);

            if (cudaCompositing)
            {
                // One shared CUDA context is essential: every hwupload
                // must feed overlay_cuda on the same GPU device.
                foreach (var arg in new[] { "-init_hw_device",
                    "cuda=cryptic_gpu:0", "-filter_hw_device", "cryptic_gpu" })
                    info.ArgumentList.Add(arg);
            }

            AppendExportInputs(info, sequence);

            foreach (var arg in new[] {
                "-/filter_complex", filterScript,
                "-map", "[vout]" })
                info.ArgumentList.Add(arg);
            if (HasAudio(sequence))
            {
                info.ArgumentList.Add("-map");
                info.ArgumentList.Add("[aout]");
            }
            else info.ArgumentList.Add("-an");

            foreach (var arg in new[] { "-c:v", settings.Encoder,
                "-b:v", settings.VideoBitrateKbps.ToString(CultureInfo.InvariantCulture) + "k",
                "-pix_fmt", settings.OutputColour == VideoColourSpace.Rec709
                    ? "yuv420p" : "yuv420p10le",
                "-r", sequence.FrameRate.Ffmpeg,
                // A two-second GOP permits reasonable seeking and upload playback.
                "-g", (sequence.FramesPerSecond * 2).ToString(CultureInfo.InvariantCulture),
                "-t", Number(sequence.DurationSeconds) })
                info.ArgumentList.Add(arg);
            // Explicit encoded signalling. These tags describe the output
            // created by the graph, not the input clips. Hardware encoders
            // also receive colour tags and 10-bit pixel format.
            var profile = settings.OutputColour;
            foreach (var arg in new[] { "-color_primaries",
                VideoColourManagement.PrimariesTag(profile),
                "-color_trc", VideoColourManagement.TransferTag(profile),
                "-colorspace", VideoColourManagement.MatrixTag(profile),
                "-color_range", "tv" })
                info.ArgumentList.Add(arg);
            if (profile == VideoColourSpace.Rec2020Pq &&
                settings.Encoder == "libx265")
            {
                var hdr = sequence.ColourSettings ?? new ColourManagementSettings();
                // These are user-declared MaxCLL/MaxFALL values, not an
                // automatically measured peak or a fabricated master display.
                info.ArgumentList.Add("-x265-params");
                info.ArgumentList.Add("hdr10=1:max-cll=" +
                    hdr.ExportMaxCll + "," + hdr.ExportMaxFall);
            }
            if (settings.Encoder == "libx265" ||
                settings.Encoder.StartsWith("hevc_", StringComparison.Ordinal))
            {
                // HEVC in MP4 uses hvc1 for broader Apple/QuickTime support.
                info.ArgumentList.Add("-tag:v");
                info.ArgumentList.Add("hvc1");
            }

            if (HasAudio(sequence))
            {
                foreach (var arg in new[] { "-c:a", "aac", "-b:a",
                    settings.AudioBitrateKbps.ToString(CultureInfo.InvariantCulture) + "k",
                    "-ar", "48000", "-ac", settings.AudioChannels.ToString(CultureInfo.InvariantCulture) })
                    info.ArgumentList.Add(arg);
            }

            foreach (var arg in new[] { "-movflags", "+faststart", "-y", temporaryFile })
                info.ArgumentList.Add(arg);

            progress?.Report(new RenderProgress(0, "Starting FFmpeg renderer…"));
            await using var child = await ChildProcess.StartScheduledAsync(info, "the FFmpeg renderer", token,
                GlobalResourceManager.Priority.Normal, cpu: 2, disk: 2);
            token = child.ExecutionToken;
            var process = child.Process;
            // Reduce resource contention with the interactive editor. This
            // affects only jobs explicitly queued as background deliveries.
            if (background)
            {
                try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
                catch (Exception ex) when (ex is InvalidOperationException
                    or System.ComponentModel.Win32Exception
                    or System.PlatformNotSupportedException) { }
            }
            var errors = child.Errors;
            var reporting = ReadProgressAsync(process.StandardOutput,
                sequence.DurationSeconds, progress, token);

            try
            {
                await process.WaitForExitAsync(token);
                await Task.WhenAll(errors, reporting).WaitAsync(token);
                token.ThrowIfCancellationRequested();
                if (process.ExitCode != 0)
                    throw new InvalidOperationException(
                        $"FFmpeg export failed (exit {process.ExitCode}): {(await errors).Trim()}");

                var file = new FileInfo(temporaryFile);
                if (!file.Exists || file.Length == 0)
                    throw new InvalidOperationException("FFmpeg reported success but produced an empty output.");
                File.Move(temporaryFile, destination, overwrite: true);
                progress?.Report(new RenderProgress(1, "Render complete."));
            }
            finally
            {
                await ChildProcess.StopAndWaitAsync(process);
                try { await Task.WhenAll(errors, reporting).WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException)
                { DiagnosticsLog.LogIgnored("Export pipe cleanup", ex); }
            }
        }
        finally
        {
            // A canceled or failed render never overwrites a previously
            // completed video, and does not leave half-written MP4 files.
            TryDelete(temporaryFile);
            TryDelete(filterScript);
        }
    }


    internal static int AppendExportInputs(ProcessStartInfo info, RenderSequence sequence, bool prepareVideoClock = true)
    {
        // Each clip is its own input. Pre-input seek/limit prevents reading
        // the full source for a trim late in a long recording.
        if (prepareVideoClock) sequence = TemporalVideoHistory.PrepareClock(sequence);
        var inputs = TimelineNestedGraph.LeafInputs(sequence);
        foreach (var clip in inputs)
        {
            if (clip.IsStillImage)
            {
                foreach (var arg in new[] { "-loop", "1", "-framerate",
                    sequence.FrameRate.Ffmpeg,
                    "-t", Number(clip.Duration), "-i", clip.SourcePath })
                    info.ArgumentList.Add(arg);
            }
            else
            {
                var (seek, span) = TimeRemapFilterBuilder.InputSpan(
                    clip, sequence.FramesPerSecond);
                foreach (var arg in new[] { "-ss", Number(seek),
                    "-t", Number(span), "-i", clip.SourcePath })
                    info.ArgumentList.Add(arg);
            }
        }

        return inputs.Count;
    }

    private static async Task ReadProgressAsync(StreamReader stdout,
        double duration, IProgress<RenderProgress>? progress, CancellationToken token)
    {
        string? line;
        while ((line = await stdout.ReadLineAsync(token)) is not null)
        {
            if (!line.StartsWith("out_time=", StringComparison.Ordinal)) continue;
            if (!TimeSpan.TryParse(line[9..], CultureInfo.InvariantCulture, out var outTime))
                continue;
            var seconds = Math.Max(0, outTime.TotalSeconds);
            var fraction = Math.Clamp(seconds / duration, 0, 0.999);
            var current = TimeSpan.FromSeconds(seconds)
                .ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
            var total = TimeSpan.FromSeconds(duration)
                .ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
            progress?.Report(new RenderProgress(fraction,
                $"Encoding {current} / {total}"));
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string Number(double value) =>
        value.ToString("0.######", CultureInfo.InvariantCulture);
}
