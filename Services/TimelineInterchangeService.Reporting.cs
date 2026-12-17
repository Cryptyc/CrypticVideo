using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal static partial class TimelineInterchangeService
{
    /// <summary>
    /// Interchange describes editorial geometry, not a serialized copy of
    /// CrypticVideo's render graph. Report every significant visual/audio
    /// feature the target formats cannot reproduce. These notes are part of
    /// the export result (and persisted alongside exports by the UI).
    /// </summary>
    private static void AddUnsupportedFeatureWarnings(
        EditorSequence sequence, Warnings warnings, string format)
    {
        foreach (var clip in sequence.Clips)
        {
            if (clip.Keyframes.Count > 0)
                warnings.Add("{0} clip(s) use animated parameters/keyframes not " +
                    "translated to native " + format + " animation.");
            if ((format != "FCPXML" && (Math.Abs(clip.RotationDegrees) > 1e-6 ||
                Math.Abs(clip.Zoom - 1) > 1e-6 ||
                Math.Abs(clip.PositionX) > 1e-6 ||
                Math.Abs(clip.PositionY) > 1e-6)) ||
                clip.Fit != CanvasFit.Fit)
                warnings.Add("{0} clip(s) have transforms or framing not " +
                    "translated to native " + format + " controls.");
            if (clip.EffectPreset != ClipEffectPreset.None ||
                !clip.Grade.IsNeutral || clip.EffectStack.Count > 0 ||
                clip.Masks.Count > 0 || clip.VideoKey.Mode != VideoKeyMode.Off ||
                clip.BlendMode != ClipBlendMode.Normal ||
                (format != "FCPXML" && Math.Abs(clip.Opacity - 1) > 1e-6))
                warnings.Add("{0} clip(s) use colour, keying, masks, " +
                    "opacity or other video effects not transferred by " + format + ".");
            if (format != "FCPXML" && Math.Abs(clip.VolumeDb) > 1e-6)
                warnings.Add("{0} clip(s) use clip volume settings that will " +
                    "need to be recreated in the destination editor.");
            if (clip.TimeRemap.IsVariable)
                warnings.Add("{0} clip(s) have variable speed changes that " +
                    "cannot be represented exactly by " + format + ".");
            if (clip.VideoTransition is not (VideoTransitionKind.None or
                                             VideoTransitionKind.Dissolve) ||
                clip.VideoTransitionSoftness > 1e-6 ||
                clip.VideoTransitionEasing != KeyframeEasing.Linear)
                warnings.Add("{0} clip(s) have advanced transitions or " +
                    "nonlinear easing not represented by " + format + ".");
            if (clip.Title is not null)
                warnings.Add("{0} title/motion-graphics clip(s) need recreation " +
                    "or a rendered reference in the destination editor.");
            if (clip.IsAdjustmentLayer)
                warnings.Add("{0} adjustment layer(s) need recreation " +
                    "or baking to a rendered reference.");
        }

        if (sequence.AudioTracks.Any(track =>
                track.CompressorEnabled || track.NoiseReductionEnabled ||
                track.EqLowDb != 0 || track.EqMidDb != 0 ||
                track.EqHighDb != 0 || track.DuckingEnabled ||
                (track.GainAutomation?.Count ?? 0) > 0 ||
                (track.PanAutomation?.Count ?? 0) > 0))
            warnings.Add("{0} sequence(s) include mixer processing or automation " +
                "that must be rebuilt in the destination editor.");
    }
}
