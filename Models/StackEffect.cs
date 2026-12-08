namespace CrypticVideo.Models;

/// <summary>Supported, whitelisted clip-local filters. Order is significant.</summary>
public enum StackEffectKind
{
    Grayscale, Sepia, Blur, Sharpen,
    Exposure, Contrast, Saturation, Gamma, Vibrance,
    ColourLook,
    AudioGain, AudioBass, AudioTreble, AudioHighPass, AudioLowPass,
    // Append only: existing project enum values are part of the persistence contract.
    DirectionalMotionBlur,
    Glow,
    FilmGrain,
    ChromaticAberration,
    RadialBlur,
    Vignette,
    LensDistortion,
    NoiseReduction,
    Pixelation,
    EdgeDetection,
    Displacement,
    TiltShift,
    Halation,
    AdaptiveSharpen
}

/// <summary>
/// Immutable effect instance; a clip may own several of the same kind.
/// Id is stable across edits, undo, copy/split and project save/load.
/// A colour-look instance carries its own grade, independent of the base grade.
/// </summary>
public sealed record StackAmountKeyframe(
    double Time, double Amount, KeyframeEasing Easing = KeyframeEasing.Linear);

public sealed record StackEffect(
    string Id, StackEffectKind Kind, double Amount, bool Enabled = true,
    ColorGrade? Grade = null,
    IReadOnlyList<StackAmountKeyframe>? AmountKeys = null,
    // Group metadata is persisted with each effect, so snapshot undo/redo,
    // clip duplicate/split and project save/reopen preserve group structure.
    string GroupId = "", string GroupName = "",
    bool? GroupEnabledBeforeBypass = null);

/// <summary>Single source for slider limits, initial settings and validation.</summary>
internal static class StackEffectRules
{
    public const int MaxPerClip = 32;

    public static bool IsAudio(StackEffectKind kind) =>
        kind is StackEffectKind.AudioGain or StackEffectKind.AudioBass or
            StackEffectKind.AudioTreble or StackEffectKind.AudioHighPass or
            StackEffectKind.AudioLowPass;

    public static string Label(StackEffectKind kind) => kind switch
    {
        StackEffectKind.Grayscale => "Black & White",
        StackEffectKind.Sepia => "Sepia",
        StackEffectKind.Blur => "Blur",
        StackEffectKind.Sharpen => "Sharpen",
        StackEffectKind.Exposure => "Exposure",
        StackEffectKind.Contrast => "Contrast",
        StackEffectKind.Saturation => "Saturation",
        StackEffectKind.Gamma => "Gamma",
        StackEffectKind.Vibrance => "Vibrance",
        StackEffectKind.ColourLook => "Colour Look",
        StackEffectKind.AudioGain => "Gain",
        StackEffectKind.AudioBass => "Bass",
        StackEffectKind.AudioTreble => "Treble",
        StackEffectKind.AudioHighPass => "High-pass",
        StackEffectKind.AudioLowPass => "Low-pass",
        StackEffectKind.DirectionalMotionBlur => "Directional Motion Blur",
        StackEffectKind.Glow => "Soft Glow / Bloom",
        StackEffectKind.FilmGrain => "Film Grain (Static)",
        StackEffectKind.ChromaticAberration => "Chromatic Aberration",
        StackEffectKind.RadialBlur => "Radial Zoom Blur",
        StackEffectKind.Vignette => "Vignette",
        StackEffectKind.LensDistortion => "Lens Distortion",
        StackEffectKind.NoiseReduction => "Spatial Noise Reduction",
        StackEffectKind.Pixelation => "Mosaic / Pixelation",
        StackEffectKind.EdgeDetection => "Edge Detection",
        StackEffectKind.Displacement => "Wave Displacement",
        StackEffectKind.TiltShift => "Tilt-Shift",
        StackEffectKind.Halation => "Red Halation",
        StackEffectKind.AdaptiveSharpen => "Contrast-Adaptive Sharpen",
        _ => "Unknown"
    };

    public static (double Min, double Max, double Default, string Unit)
        Range(StackEffectKind kind) => kind switch
    {
        StackEffectKind.Grayscale => (0, 1, 1, "×"),
        StackEffectKind.Sepia => (0, 1, 1, "×"),
        StackEffectKind.Blur => (0, 10, 2, "px"),
        StackEffectKind.Sharpen => (0, 3, 1, "×"),
        StackEffectKind.Exposure => (-2, 2, .4, "stops"),
        StackEffectKind.Contrast => (.5, 1.5, 1.15, "×"),
        StackEffectKind.Saturation => (0, 2, 1.25, "×"),
        StackEffectKind.Gamma => (.5, 2, 1.1, "×"),
        StackEffectKind.Vibrance => (-1, 1, .3, "×"),
        StackEffectKind.ColourLook => (0, 1, 1, "strength"),
        StackEffectKind.AudioGain => (-24, 24, 3, "dB"),
        StackEffectKind.AudioBass => (-12, 12, 3, "dB"),
        StackEffectKind.AudioTreble => (-12, 12, 3, "dB"),
        StackEffectKind.AudioHighPass => (20, 5000, 140, "Hz"),
        StackEffectKind.AudioLowPass => (200, 20000, 9000, "Hz"),
        StackEffectKind.DirectionalMotionBlur => (0, 20, 5, "px"),
        StackEffectKind.Glow => (0, 1, 0.35, "strength"),
        StackEffectKind.FilmGrain => (0, 40, 12, "strength"),
        StackEffectKind.ChromaticAberration => (0, 24, 3, "px"),
        StackEffectKind.RadialBlur => (0, 0.35, 0.12, "×"),
        StackEffectKind.Vignette => (0, 1, 0.5, "strength"),
        StackEffectKind.LensDistortion => (-0.5, 0.5, 0.15, "×"),
        StackEffectKind.NoiseReduction => (0, 4, 1, "px"),
        StackEffectKind.Pixelation => (0, 64, 12, "px"),
        StackEffectKind.EdgeDetection => (0, 2, 1, "strength"),
        StackEffectKind.Displacement => (0, 48, 12, "px"),
        StackEffectKind.TiltShift => (0, 1, 0.65, "strength"),
        StackEffectKind.Halation => (0, 1, 0.25, "strength"),
        StackEffectKind.AdaptiveSharpen => (0, 1, 0.5, "strength"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static StackEffect Create(StackEffectKind kind, ColorGrade? grade = null)
    {
        var range = Range(kind);
        return new StackEffect(Guid.NewGuid().ToString("N"), kind, range.Default,
            Grade: kind == StackEffectKind.ColourLook ?
                grade ?? ColorGrade.FromLook(ColorLook.Cinematic) : null);
    }

    public static bool IsValid(StackEffect? effect, bool isAudio)
    {
        if (effect is null || !Enum.IsDefined(effect.Kind) ||
            string.IsNullOrWhiteSpace(effect.Id) || effect.Id.Length > 64 ||
            IsAudio(effect.Kind) != isAudio ||
            !double.IsFinite(effect.Amount))
            return false;
        if (effect.GroupId is null || effect.GroupName is null ||
            effect.GroupId.Length > 64 || effect.GroupName.Length > 48 ||
            (effect.GroupId.Length == 0 &&
             (effect.GroupName.Length != 0 ||
              effect.GroupEnabledBeforeBypass.HasValue)))
            return false;
        var (min, max, _, _) = Range(effect.Kind);
        if (effect.Amount < min || effect.Amount > max) return false;
        if (effect.AmountKeys is { } keys)
        {
            if (keys.Count > 64 ||
                keys.Any(k => k is null ||
                    !double.IsFinite(k.Time) || k.Time < 0 ||
                    k.Time > 24 * 3600 || !double.IsFinite(k.Amount) ||
                    k.Amount < min || k.Amount > max ||
                    !Enum.IsDefined(k.Easing)) ||
                keys.Zip(keys.Skip(1)).Any(pair =>
                    pair.Second.Time - pair.First.Time < 1e-5))
                return false;
        }
        return effect.Kind == StackEffectKind.ColourLook
            ? ColorGrade.IsValid(effect.Grade)
            : effect.Grade is null;
    }
}
