using System.Text.Json;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Tests;

internal static class AdvancedKeyframeChecks
{
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Advanced keyframes: " + message);
    }

    internal static void Contracts()
    {
        var property = ClipKeyframeProperty.PositionX;
        var clip = new TimelineClip { Duration = 4 };
        var a = new ClipKeyframe(property, 0, -200, KeyframeEasing.Bezier)
            { BezierOut = .35, BezierIn = -.2 };
        var d = new ClipKeyframe(property, 4, 300);
        clip.Keyframes.AddRange(new[] { a, d });
        var (b, c) = ClipKeyframeMath.BezierControls(a, d);
        Require(Math.Abs(clip.EffectValue(property, 2) - (a.Value + 3 * b + 3 * c + d.Value) / 8) < 1e-9,
            "incorrect cubic midpoint");
        Require(clip.EffectValue(property, 0) == a.Value && clip.EffectValue(property, 4) == d.Value,
            "endpoints must be exact");
        var cropped = ClipKeyframeMath.CropAndRebase(clip.GetEffects(), clip.Keyframes, property, .25, 3.75, 60);
        Require(cropped.Count == 2 && cropped[0].Easing == KeyframeEasing.Bezier, "crop must retain an editable cubic");
        for (var i = 0; i <= 210; i++)
        {
            var t = i / 60d;
            Require(Math.Abs(ClipKeyframeMath.EvaluateSorted(0, cropped, t) -
                clip.EffectValue(property, .25 + t)) < 1e-7, "cropped curve changed value");
        }
        for (var i = 1; i < 100; i++)
        {
            var t = 4 * i / 100d;
            var derivative = (clip.EffectValue(property, t + 1e-5) -
                clip.EffectValue(property, t - 1e-5)) / 2e-5;
            Require(Math.Abs(derivative - ClipKeyframeMath.VelocitySorted(clip.Keyframes, t)) < 1e-5,
                "velocity derivative differs from value curve");
        }
        var before = TimelineClipState.Capture(clip);
        clip.SetKeyframe(property, 0, -100);
        Require(clip.Keyframes[0].BezierOut == a.BezierOut && clip.Keyframes[0].BezierIn == a.BezierIn,
            "editing key value lost controls");
        Require(before.Restore().Keyframes.SequenceEqual(new[] { a, d }), "undo snapshot lost controls");
        var old = JsonSerializer.Deserialize<ClipKeyframe>("{\"Property\":2,\"Time\":0,\"Value\":0}");
        Require(old is not null && old.Easing == KeyframeEasing.Linear && old.BezierOut == 0 && old.BezierIn == 0,
            "legacy defaults changed");
        var copied = InspectorCurveClipboard.Copy(before.Restore(), property)!;
        var target = new TimelineClip { Duration = 5 };
        Require(copied.Paste(target, ClipKeyframeProperty.PositionY, .5, 60) &&
            target.Keyframes[0].BezierOut == a.BezierOut, "curve paste lost controls");
        var changed = InspectorKeyframeWorkflow.SetEasing(target, target.Keyframes.ToArray(), KeyframeEasing.Hold);
        Require(changed.Count == 2 && target.Keyframes.All(k => k.Easing == KeyframeEasing.Hold),
            "batch interpolation failed");
        var preset = AnimationPresets.Create(target, 4, 60);
        Require(preset.Count == 0, "preset overwrote existing animation");
        Require(AnimationPresets.Create(new TimelineClip { Duration = 4 }, 4, 60).Count == 4,
            "diagonal preset did not build two synchronized lanes");
        var dense = Enumerable.Range(0, 7).Select(i => new ClipKeyframe(property, i / 60d, i,
            KeyframeEasing.Bezier)).ToArray();
        Require(ClipKeyframeMath.CropAndRebase(clip.GetEffects(), dense, property, 0, .1, 60).Count == 7,
            "60fps keys merged during trim");
        var expression = ClipEffectFilterBuilder.Curve(clip.GetEffects(), new[] { a, d }, property);
        var changedExpression = ClipEffectFilterBuilder.Curve(clip.GetEffects(),
            new[] { a with { BezierOut = -.2 }, d }, property);
        Require(expression != changedExpression, "software curve/cache identity ignored handles");
        Require(TimelineClipState.Capture(clip).KeyframesJson != before.KeyframesJson,
            "snapshot cache ignored key changes");
        var model = new EditorProject();
        var layer = new TimelineClip { Duration = 4, IsAdjustmentLayer = true };
        var strength = new ClipKeyframe(ClipKeyframeProperty.AdjustmentStrength, 0, .2, KeyframeEasing.Bezier)
            { BezierOut = .4, BezierIn = -.1 };
        layer.Keyframes.AddRange(new[] { strength, new ClipKeyframe(strength.Property, 4, .9) });
        model.Clips.Add(layer);
        var path = Path.Combine(Path.GetTempPath(), "keyframe-contract.crypticvideo");
        var document = ProjectFileService.Capture(model, path, false, 300, 300);
        var reopened = ProjectFileService.ToModel(document, path);
        Require(reopened.Clips.Single().Keyframes.SequenceEqual(layer.Keyframes), "project model conversion lost handles");
        Console.WriteLine("PASS advanced keyframe animation contracts");
    }
}
