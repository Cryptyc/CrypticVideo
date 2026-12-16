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
    AdaptiveSharpen,
    LensFlare,
    DropShadow,
    AnimatedFilmGrain,
    MotionTrails,
    TemporalShutterBlur,
    OpticalFlowMotionBlur
}

/// <summary>
/// Immutable effect instance; a clip may own several of the same kind.
/// Id is stable across edits, undo, copy/split and project save/load.
/// A colour-look instance carries its own grade, independent of the base grade.
/// </summary>
public sealed record StackAmountKeyframe(
    double Time, double Amount, KeyframeEasing Easing = KeyframeEasing.Linear)
{
    // Monotonic normalized value handles preserve the two endpoint
    // appearances and allow fast polynomial evaluation per blend pixel.
    public double CurveOut { get; init; }
    public double CurveIn { get; init; } = 1;
    internal bool ValidCurve => double.IsFinite(CurveOut) && double.IsFinite(CurveIn) &&
        CurveOut >= 0 && CurveIn <= 1 && CurveOut <= CurveIn;
}

// A crop retains the appearance basis of its original animation. A newly
// authored envelope resets the basis; old projects derive it from their keys.
public sealed record StackEndpointRange(double Low,double High);

public sealed record StackEffect(
    string Id, StackEffectKind Kind, double Amount, bool Enabled = true,
    ColorGrade? Grade = null,
    IReadOnlyList<StackAmountKeyframe>? AmountKeys = null,
    // Group metadata is persisted with each effect, so snapshot undo/redo,
    // clip duplicate/split and project save/reopen preserve group structure.
    string GroupId = "", string GroupName = "",
    bool? GroupEnabledBeforeBypass = null,
    // Optional immutable per-kind controls; null preserves older project defaults.
    double? Parameter1 = null, double? Parameter2 = null,
    IReadOnlyList<StackAmountKeyframe>? Parameter1Keys = null,
    IReadOnlyList<StackAmountKeyframe>? Parameter2Keys = null,
    StackEndpointRange? AmountEndpoints = null,
    StackEndpointRange? Parameter1Endpoints = null,
    StackEndpointRange? Parameter2Endpoints = null,
    int GrainHashVersion = 0);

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
        StackEffectKind.LensFlare => "Lens Flare",
        StackEffectKind.DropShadow => "Drop Shadow",
        StackEffectKind.AnimatedFilmGrain => "Film Grain (Animated)",
        StackEffectKind.MotionTrails => "Motion Trails",
        StackEffectKind.TemporalShutterBlur => "Temporal Shutter Blur",
        StackEffectKind.OpticalFlowMotionBlur => "Optical Flow Motion Blur",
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
        StackEffectKind.LensFlare => (0, 1, 0.45, "strength"),
        StackEffectKind.DropShadow => (0, 1, 0.65, "opacity"),
        StackEffectKind.AnimatedFilmGrain => (0, 40, 12, "strength"),
        StackEffectKind.MotionTrails => (0, 1, 0.55, "strength"),
        StackEffectKind.TemporalShutterBlur => (0, 1, 0.7, "strength"),
        StackEffectKind.OpticalFlowMotionBlur => (0, 1, 0.5, "shutter"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    // Only whitelisted parameters may appear in a persisted effect. Static
    // detail controls complement the existing keyframeable primary amount.
    public static (string Label, double Min, double Max, double Default, string Unit)?
        Parameter(StackEffectKind kind, int slot) => (kind, slot) switch
    {
        (StackEffectKind.DirectionalMotionBlur or StackEffectKind.ChromaticAberration, 1) =>
            ("Angle", -180, 180, 0, "°"),
        (StackEffectKind.Glow or StackEffectKind.Halation, 1) =>
            ("Diffusion radius", 1, 32, 8, "px"),
        (StackEffectKind.RadialBlur or StackEffectKind.Vignette or StackEffectKind.LensFlare, 1) =>
            ("Centre X", 0, 1, .5, "×"),
        (StackEffectKind.RadialBlur or StackEffectKind.Vignette, 2) =>
            ("Centre Y", 0, 1, .5, "×"),
        (StackEffectKind.LensFlare, 2) => ("Centre Y", 0, 1, .35, "×"),
        (StackEffectKind.FilmGrain or StackEffectKind.AnimatedFilmGrain, 1) =>
            ("Grain size", 1, 6, 1, "px"),
        (StackEffectKind.AnimatedFilmGrain, 2) => ("Grain rate", 1, 60, 24, "Hz"),
        (StackEffectKind.LensDistortion, 1) => ("Secondary curvature", -.25, .25, 0, "×"),
        (StackEffectKind.Displacement, 1) => ("Wave cycles", .5, 8, 1, "×"),
        (StackEffectKind.Displacement, 2) => ("Wave phase", -180, 180, 0, "°"),
        (StackEffectKind.TiltShift, 1) => ("Focus centre", 0, 1, .5, "×"),
        (StackEffectKind.TiltShift, 2) => ("Focus width", .05, .8, .2, "×"),
        (StackEffectKind.DropShadow, 1) => ("Distance", 0, 48, 12, "px"),
        (StackEffectKind.DropShadow, 2) => ("Angle", -180, 180, 45, "°"),
        _ => null
    };

    public static double ParameterValue(StackEffect effect, int slot) =>
        (slot == 1 ? effect.Parameter1 : effect.Parameter2) ??
        Parameter(effect.Kind, slot)?.Default ??
        throw new ArgumentOutOfRangeException(nameof(slot));

    private static bool ValidParameter(StackEffectKind kind, int slot, double? value) =>
        !value.HasValue || (Parameter(kind, slot) is { } range &&
            double.IsFinite(value.Value) && value.Value >= range.Min && value.Value <= range.Max);

    public static bool HasParameterKeys(StackEffect effect) =>
        effect.Parameter1Keys is { Count: > 0 } || effect.Parameter2Keys is { Count: > 0 };
    public static bool HasKeys(StackEffect effect) => effect.AmountKeys is { Count: > 0 } || HasParameterKeys(effect);
    public static StackEndpointRange? Endpoints(StackEffect effect,int slot)
    {
        var (keys,basis)=slot switch {
            0=>(effect.AmountKeys,effect.AmountEndpoints),
            1=>(effect.Parameter1Keys,effect.Parameter1Endpoints),
            2=>(effect.Parameter2Keys,effect.Parameter2Endpoints),
            _=>throw new ArgumentOutOfRangeException(nameof(slot))
        };
        if(keys is not { Count: > 0 })return null;
        var low=keys.Min(k=>k.Amount);var high=keys.Max(k=>k.Amount);
        return basis is null?new(low,high):new(Math.Min(low,basis.Low),Math.Max(high,basis.High));
    }

    public static int EndpointBranches(StackEffect effect)
    {
        int branches=1;
        for(int slot=0;slot<=2;slot++)
            if(Endpoints(effect,slot) is { } basis && basis.High-basis.Low>=1e-6)branches*=2;
        return branches;
    }

    public static bool IsTemporal(StackEffectKind kind) =>
        kind is StackEffectKind.MotionTrails or StackEffectKind.TemporalShutterBlur or StackEffectKind.OpticalFlowMotionBlur;

    // Source effects are explicitly static; history belongs to timeline clips.
    public static bool CanApplyToSource(StackEffectKind kind) =>
        kind != StackEffectKind.ColourLook && kind != StackEffectKind.AnimatedFilmGrain &&
        !IsTemporal(kind);

    public static StackEffect Create(StackEffectKind kind, ColorGrade? grade = null)
    {
        var range = Range(kind);
        return new StackEffect(Guid.NewGuid().ToString("N"), kind, range.Default,
            Grade: kind == StackEffectKind.ColourLook ?
                grade ?? ColorGrade.FromLook(ColorLook.Cinematic) : null,
            GrainHashVersion: kind is StackEffectKind.FilmGrain or StackEffectKind.AnimatedFilmGrain ? 1 : 0);
    }

    private static bool ValidBasis(StackEndpointRange? basis,double min,double max) =>
        basis is null || (double.IsFinite(basis.Low) && double.IsFinite(basis.High) &&
            basis.Low>=min && basis.High<=max && basis.Low<=basis.High);

    public static bool IsValid(StackEffect? effect, bool isAudio)
    {
        if (effect is null || !Enum.IsDefined(effect.Kind) ||
            string.IsNullOrWhiteSpace(effect.Id) || effect.Id.Length > 64 ||
            IsAudio(effect.Kind) != isAudio ||
            (effect.GrainHashVersion != 0 && (effect.GrainHashVersion != 1 ||
                effect.Kind is not (StackEffectKind.FilmGrain or StackEffectKind.AnimatedFilmGrain))) ||
            !double.IsFinite(effect.Amount) ||
            !ValidParameter(effect.Kind, 1, effect.Parameter1) ||
            !ValidParameter(effect.Kind, 2, effect.Parameter2))
            return false;
        if (effect.GroupId is null || effect.GroupName is null ||
            effect.GroupId.Length > 64 || effect.GroupName.Length > 48 ||
            (effect.GroupId.Length == 0 &&
             (effect.GroupName.Length != 0 ||
              effect.GroupEnabledBeforeBypass.HasValue)))
            return false;
        var (min, max, _, _) = Range(effect.Kind);
        if (effect.Amount < min || effect.Amount > max || !ValidBasis(effect.AmountEndpoints,min,max)) return false;
        if (effect.AmountKeys is { } keys)
        {
            if (keys.Count > 64 ||
                keys.Any(k => k is null ||
                    !double.IsFinite(k.Time) || k.Time < 0 ||
                    k.Time > 24 * 3600 || !double.IsFinite(k.Amount) ||
                    k.Amount < min || k.Amount > max ||
                    (!Enum.IsDefined(k.Easing) || !k.ValidCurve)) ||
                keys.Zip(keys.Skip(1)).Any(pair =>
                    pair.Second.Time - pair.First.Time < 1e-5))
                return false;
        }
        for(int slot=1;slot<=2;slot++)
        {
            var parameterKeys=slot==1?effect.Parameter1Keys:effect.Parameter2Keys;
            var basis=slot==1?effect.Parameter1Endpoints:effect.Parameter2Endpoints;
            if(basis is not null && (isAudio || Parameter(effect.Kind,slot) is not { } bounds ||
                !ValidBasis(basis,bounds.Min,bounds.Max)))return false;
            if(parameterKeys is not { Count: > 0 })continue;
            if(isAudio || Parameter(effect.Kind,slot) is not { } range || parameterKeys.Count>64 ||
                parameterKeys.Any(k=>k is null || !double.IsFinite(k.Time) || k.Time<0 || k.Time>24*3600 ||
                    !double.IsFinite(k.Amount) || k.Amount<range.Min || k.Amount>range.Max || (!Enum.IsDefined(k.Easing) || !k.ValidCurve)) ||
                parameterKeys.Zip(parameterKeys.Skip(1)).Any(pair=>pair.Second.Time-pair.First.Time<1e-5))return false;
        }
        return effect.Kind == StackEffectKind.ColourLook
            ? ColorGrade.IsValid(effect.Grade)
            : effect.Grade is null;
    }
}
