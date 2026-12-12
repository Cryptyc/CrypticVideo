using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Conservative, display-referred SDR colour matching. The reference is
/// sampled after its existing base grade and video filter stack; the target
/// is likewise sampled with its current look. Only primary ColorGrade
/// parameters are adjusted, retaining curves, wheels and LUTs. This is not
/// a calibrated scene-referred or HDR colour transform.
/// </summary>
internal sealed record ColourMatchSettings(
    double Strength = 0.75,
    bool MatchExposure = true,
    bool MatchContrast = true,
    bool MatchSaturation = true,
    bool MatchWhiteBalance = true);

internal sealed record ColourMatchStatistics(
    double MedianLuma, double LumaSpread, double Chroma,
    double RedBlueCast, double GreenCast, int Samples);

internal sealed record ColourMatchProposal(
    ColorGrade Grade, double ExposureShift, double ContrastRatio,
    double SaturationRatio, double TemperatureShift, double TintShift);

internal static class AutomaticColourMatcher
{
    private const int Width = FfmpegMediaService.PreviewWidth;
    private const int Height = FfmpegMediaService.PreviewHeight;

    /// <summary>Sources must be ordinary SDR video or still-image footage,
    /// not titles, adjustment layers, or nested-sequence composites.</summary>
    public static bool CanAnalyze(TimelineClip clip, MediaAsset? asset) =>
        clip is { IsAudio: false, Title: null, IsAdjustmentLayer: false } &&
        string.IsNullOrEmpty(clip.SourceSequenceId) &&
        !string.IsNullOrEmpty(clip.MediaId) &&
        asset is { HasVideo: true } &&
        asset.ColourInfo.Profile == VideoColourSpace.Rec709 &&
        !asset.IsMissing && clip.Duration > 0;

    /// <summary>
    /// Builds an isolated appearance snapshot; timeline positioning, alpha
    /// masks, transforms and transitions are intentionally excluded from
    /// statistics, avoiding contamination by black canvas pixels.
    /// </summary>
    private static ClipEffects Appearance(TimelineClip clip, double localTime) => new(
        EffectPreset: clip.EffectPreset,
        Grade: clip.Grade,
        EffectStack: clip.EffectStack
            // Colour statistics intentionally exclude temporal effects and
            // time-varying noise: isolated source samples have no history.
            .Where(e => !StackEffectRules.IsAudio(e.Kind) &&
                !StackEffectRules.IsTemporal(e.Kind) &&
                e.Kind != StackEffectKind.AnimatedFilmGrain)
            .Select(e => e with
            {
                Amount = StackEffectAutomation.Evaluate(e, localTime),
                AmountKeys = Array.Empty<StackAmountKeyframe>(),
                Parameter1 = e.Parameter1Keys is { Count: > 0 } ? StackEffectAutomation.Evaluate(e,localTime,1) : e.Parameter1,
                Parameter2 = e.Parameter2Keys is { Count: > 0 } ? StackEffectAutomation.Evaluate(e,localTime,2) : e.Parameter2,
                Parameter1Keys=null,Parameter2Keys=null
            }).ToArray());

    public static async Task<ColourMatchStatistics> SampleAsync(
        TimelineClip clip, MediaAsset asset, CancellationToken token)
    {
        if (!CanAnalyze(clip, asset))
            throw new InvalidOperationException("Colour matching needs online Rec.709 video or still-image footage.");
        using var admission = await GlobalResourceManager.Shared.AcquireAsync(
            GlobalResourceManager.Priority.Normal, 1, 1, token, "Colour match analysis");
        token = admission.Token;
        // Three spread-out samples reduce the effect of a single unusually
        // dark or bright frame. Still sources are decoded only once.
        var positions = asset.IsStillImage ? new[] { 0.0 } :
            new[] { 0.20, 0.50, 0.80 };
        var frames = new List<byte[]>(positions.Length);
        var sourceSettings = asset.SourceSettings;
        foreach (var fraction in positions)
        {
            token.ThrowIfCancellationRequested();
            var local = Math.Clamp(clip.Duration * fraction, 0,
                Math.Max(0, clip.Duration - 0.5 / FfmpegMediaService.PreviewFps));
            var seek = asset.IsStillImage ? 0 :
                Math.Max(0, clip.SourceAt(local));
            var effects = Appearance(clip, local);
            using var frameTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            frameTimeout.CancelAfter(TimeSpan.FromSeconds(25));
            byte[]? frame;
            try
            {
                frame = await FfmpegMediaService.DecodeStillAsync(
                    asset.FilePath, seek, frameTimeout.Token, effects,
                    PreviewDecodeMode.Software, sourceSettings: sourceSettings);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException(
                    "A source frame took too long to decode for colour matching.");
            }
            token.ThrowIfCancellationRequested();
            if (frame is null)
                throw new InvalidOperationException("No image frame was available at the chosen source time.");
            frames.Add(frame);
        }
        return await Task.Run(() => Analyze(frames, asset), token);
    }

    /// <summary>
    /// Analyze only the fitted picture rectangle. The decoder pads portraits
    /// with black bars, which must not bias brightness or chroma. Ignore a
    /// narrow outer border and highlight/clipped pixels for robust averages.
    /// </summary>
    public static ColourMatchStatistics Analyze(
        IReadOnlyList<byte[]> frames, MediaAsset source)
    {
        if (frames.Count == 0) throw new ArgumentException("No frames for colour analysis.");
        var aspect = source.Width > 0 && source.Height > 0
            ? source.Width / (double)source.Height : Width / (double)Height;
        if (Math.Abs(source.RotationDegrees) % 180 == 90)
            aspect = 1 / aspect;
        var pictureWidth = Math.Min(Width, Math.Round(Height * aspect));
        var pictureHeight = Math.Min(Height, Math.Round(Width / aspect));
        var left = (int)((Width - pictureWidth) / 2 + pictureWidth * 0.04);
        var right = (int)((Width + pictureWidth) / 2 - pictureWidth * 0.04);
        var top = (int)((Height - pictureHeight) / 2 + pictureHeight * 0.04);
        var bottom = (int)((Height + pictureHeight) / 2 - pictureHeight * 0.04);
        left = Math.Clamp(left, 0, Width - 1);
        right = Math.Clamp(right, left + 1, Width);
        top = Math.Clamp(top, 0, Height - 1);
        bottom = Math.Clamp(bottom, top + 1, Height);

        var histogram = new int[256];
        var count = 0;
        var chroma = 0.0;
        var redBlue = 0.0;
        var greenCast = 0.0;
        var neutralCount = 0;
        var fallbackRedBlue = 0.0;
        var fallbackGreen = 0.0;
        foreach (var frame in frames)
        {
            if (frame.Length < FfmpegMediaService.FrameByteCount)
                throw new ArgumentException("Invalid BGRA still-frame dimensions.");
            for (var y = top; y < bottom; y += 3)
            for (var x = left; x < right; x += 3)
            {
                var i = (y * Width + x) * 4;
                var b = frame[i] / 255.0;
                var g = frame[i + 1] / 255.0;
                var r = frame[i + 2] / 255.0;
                var luma = .2126 * r + .7152 * g + .0722 * b;
                // Ignore crushed blacks and clipped whites, but keep the
                // histogram otherwise representative of the footage.
                if (luma <= .025 || luma >= .975) continue;
                histogram[Math.Clamp((int)Math.Round(luma * 255), 0, 255)]++;
                count++;
                var saturation = Math.Sqrt(
                    ((r - luma) * (r - luma) +
                     (g - luma) * (g - luma) +
                     (b - luma) * (b - luma)) / 3);
                chroma += saturation;
                fallbackRedBlue += r - b;
                fallbackGreen += g - (r + b) * .5;
                if (saturation < 0.12 && luma > .10 && luma < .90)
                {
                    redBlue += r - b;
                    greenCast += g - (r + b) * .5;
                    neutralCount++;
                }
            }
        }
        if (count < 450)
            throw new InvalidOperationException(
                "This clip has too little usable image detail for reliable matching.");
        double Percentile(double fraction)
        {
            var threshold = (int)Math.Ceiling(count * fraction);
            var seen = 0;
            for (var value = 0; value < histogram.Length; value++)
            {
                seen += histogram[value];
                if (seen >= threshold) return value / 255.0;
            }
            return 1;
        }

        var low = Percentile(.10);
        var mid = Percentile(.50);
        var high = Percentile(.90);
        if (high - low < .035)
            throw new InvalidOperationException(
                "The picture is nearly uniform; colour matching would be unreliable.");
        // Neutral-looking pixels are less scene-dependent for white balance.
        // Fall back to general averages when there are too few neutral pixels.
        var useNeutral = neutralCount >= Math.Max(80, count / 18);
        return new ColourMatchStatistics(mid, high - low, chroma / count,
            useNeutral ? redBlue / neutralCount : fallbackRedBlue / count,
            useNeutral ? greenCast / neutralCount : fallbackGreen / count,
            count);
    }

    public static ColourMatchProposal Propose(
        ColourMatchStatistics reference, ColourMatchStatistics target,
        ColorGrade current, ColourMatchSettings settings)
    {
        if (!double.IsFinite(settings.Strength) ||
            settings.Strength is < 0 or > 1 || !ColorGrade.IsValid(current))
            throw new ArgumentOutOfRangeException(nameof(settings));
        var strength = settings.Strength;
        var exposure = settings.MatchExposure
            ? Math.Clamp(Math.Log2((reference.MedianLuma + .04) /
                (target.MedianLuma + .04)), -.9, .9) * strength : 0;
        var contrast = settings.MatchContrast
            ? 1 + (Math.Clamp(reference.LumaSpread /
                Math.Max(.045, target.LumaSpread), .75, 1.3) - 1) * strength : 1;
        var saturation = settings.MatchSaturation
            ? 1 + (Math.Clamp(reference.Chroma /
                Math.Max(.02, target.Chroma), .7, 1.4) - 1) * strength : 1;
        var temperature = settings.MatchWhiteBalance
            ? Math.Clamp((reference.RedBlueCast - target.RedBlueCast) * 1.6,
                -.26, .26) * strength : 0;
        var tint = settings.MatchWhiteBalance
            ? Math.Clamp((target.GreenCast - reference.GreenCast) * 1.6,
                -.22, .22) * strength : 0;
        var next = current with
        {
            Enabled = true, Look = ColorLook.Custom,
            Exposure = Math.Clamp(current.Exposure + exposure, -2, 2),
            Contrast = Math.Clamp(current.Contrast * contrast, .5, 1.5),
            Saturation = Math.Clamp(current.Saturation * saturation, 0, 2),
            Temperature = Math.Clamp(current.Temperature + temperature, -1, 1),
            Tint = Math.Clamp(current.Tint + tint, -1, 1)
        };
        // The independent controls (curves, wheels, LUT, gamma, vibrance,
        // shadows/highlights) remain exactly as they were on the target.
        return new ColourMatchProposal(next,
            next.Exposure - current.Exposure,
            current.Contrast == 0 ? 1 : next.Contrast / current.Contrast,
            current.Saturation == 0 ? 1 : next.Saturation / current.Saturation,
            next.Temperature - current.Temperature,
            next.Tint - current.Tint);
    }
}
