namespace CrypticVideo.Models;

/// <summary>Supported, whitelisted clip-local filters. Order is significant.</summary>
public enum StackEffectKind
{
    Grayscale, Sepia, Blur, Sharpen,
    Exposure, Contrast, Saturation, Gamma, Vibrance,
    ColourLook,
    AudioGain, AudioBass, AudioTreble, AudioHighPass, AudioLowPass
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
