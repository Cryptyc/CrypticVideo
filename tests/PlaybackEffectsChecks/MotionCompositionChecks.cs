using System.Text.Json;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Tests;

internal static class MotionCompositionChecks
{
    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException("Motion composition: " + reason);
    }

    public static void Contracts()
    {
        var title = new TitleGraphic(Text: "A\u0301 👩‍🚀 B");
        Require(MotionCompositionService.UnitCount(title.Text, MotionTextUnit.Grapheme) == 3,
            "grapheme cluster split");
        Require(MotionCompositionService.UnitCount(title.Text, MotionTextUnit.Word) == 3, "word count");
        var recipe = new LayeredMotionSettings(MotionTextUnit.Grapheme, .15, .4, 80);
        var layers = MotionCompositionService.Plan(title, recipe, 4, 30, .2);
        Require(layers.Length == 3 && layers[0].Start == 0 &&
            layers.All(l => Math.Abs(l.Start + l.Duration - 4) < 1e-9), "common end/frame alignment");
        Require(layers.Select(l => l.Graphic.TextUnitIndex).SequenceEqual(new[] { 0, 1, 2 }),
            "logical indices");
        foreach (var layer in layers)
        {
            var reopened = JsonSerializer.Deserialize<TitleGraphic>(JsonSerializer.Serialize(layer.Graphic))!;
            Require(reopened == layer.Graphic, "layer metadata lost in JSON");
            GraphicOverlayService.Validate(reopened);
        }
        var project = new EditorProject();
        while (project.VideoTrackCount < layers.Length) project.InsertTrack(TimelineTrackKind.Video);
        project.LockedTracks[1] = true;
        try
        {
            MotionCompositionService.Insert(project, 0, 1, layers);
            throw new Exception("locked destination accepted");
        }
        catch (InvalidOperationException) { Require(project.Clips.Count == 0, "partial insertion"); }
        project.LockedTracks[1] = false;
        var clips = MotionCompositionService.Insert(project, 0, 1, layers);
        Require(clips.Length == layers.Length && clips[0].TrackIndex == 2 && clips[^1].TrackIndex == 0,
            "layer order");
        Require(clips.All(c => c.Keyframes.Count == 2 && c.VideoFadeIn > 0), "editable motion keys");
        try
        {
            MotionCompositionService.Insert(project, 0, 1, layers);
            throw new Exception("overlap accepted");
        }
        catch (InvalidOperationException) { Require(project.Clips.Count == layers.Length, "partial overlap insertion"); }
        Require(MotionGraphicsTemplateLibrary.BuiltIns().Where(t => t.Composition is not null)
            .All(MotionGraphicsTemplateLibrary.Valid), "built-in layered template rejected");
        var grouped = new EditorProject();
        var artwork = new TitleGraphic(Text: "ONE TWO", Composition:
            new MotionComposition(new LayeredMotionSettings(MotionTextUnit.Word,
                Overrides: new[] { new MotionLayerOverride(1, X: 30, Opacity: .5) }), 4, .2));
        GraphicOverlayService.Validate(artwork);
        var parent = grouped.AddTitle(artwork, 0, 0);
        parent.Duration = 4;
        parent.Opacity = .8;
        var reopenedTitle = JsonSerializer.Deserialize<TitleGraphic>(JsonSerializer.Serialize(artwork))!;
        Require(reopenedTitle.Composition?.Settings.Overrides?.Single().X == 30, "layer overrides lost");
        var snapshot = TimelineRenderService.Capture(grouped);
        var child = snapshot.Clips.Single().NestedSequence!;
        Require(child.TransparentComposition && child.Clips.Count == 2 &&
            child.Clips[1].Effects.PositionX == 30 && child.Clips[1].Effects.Opacity == .5,
            "single clip composition did not expand to independent render layers");
        Require(snapshot.Clips.Single().Effects.Opacity == .8, "group opacity lost");
        var window = TimelinePreviewGraph.Slice(snapshot, 1, .5);
        Require(window.Clips.Single().NestedSequence!.TransparentComposition, "preview lost alpha contract");
        var output = new ExportSettings("composition-test.mp4", "mpeg4", 960, 540, 1000);
        var filter = TimelineRenderService.BuildFilterGraph(snapshot, output, includeAudio: false);
        Require(filter.Contains("black@0") && filter.Contains("format=bgra[n0_vout]"),
            "grouped composition output is not transparent");
        var mutable = new[] { new MotionLayerOverride(0, X: 10) };
        parent.Title = artwork with { Composition = new MotionComposition(
            new LayeredMotionSettings(MotionTextUnit.Word, Overrides: mutable), 4, .2) };
        var saved = TimelineClipState.Capture(parent);
        mutable[0] = mutable[0] with { X = 50 };
        Require(saved.Restore().Title!.Composition!.Settings.Overrides!.Single().X == 10,
            "undo snapshot shares mutable composition data");
        Require(TimelineClipState.Capture(parent).Title!.Composition!.Settings.Overrides!.Single().X == 50,
            "changed composition was not detected");
        var nativeRejected = false;
        try { NativeHdrNestedPlan.Flatten(snapshot); }
        catch (NotSupportedException) { nativeRejected = true; }
        Require(nativeRejected, "native HDR flattened transparent composition");
        var animated = MotionCompositionService.Plan(new TitleGraphic(Text: "TEST"),
            new LayeredMotionSettings(Preset: MotionEntrancePreset.Pop, Exit: MotionExitPreset.Shrink), 4, 30, .3);
        Require(MotionCompositionService.Keys(animated.Single()).Count(k => k.Property == ClipKeyframeProperty.Zoom) == 4,
            "entrance/exit key generation");
        var keyed = new LayeredMotionSettings(MotionTextUnit.Whole, Overrides: new[]
        {
            new MotionLayerOverride(0, Blend: ClipBlendMode.Screen,
                Mask: new MotionLayerMask(MotionLayerMaskKind.Ellipse),
                Keys: new[] { new ClipKeyframe(ClipKeyframeProperty.PositionY, 0, 20),
                    new ClipKeyframe(ClipKeyframeProperty.PositionY, 1, -20, KeyframeEasing.Bezier) })
        });
        var authored = MotionCompositionService.Plan(new TitleGraphic(Text: "TEST"), keyed, 4, 30, .2).Single();
        Require(authored.Graphic.RasterMask?.Kind == MotionLayerMaskKind.Ellipse &&
            authored.Placement.Blend == ClipBlendMode.Screen &&
            MotionCompositionService.Keys(authored).Last().Time == 4, "layer mask/blend/curve lost");
        Require(Math.Abs(ClipKeyframeMath.EvaluateSorted(0, MotionCompositionService.Keys(authored), 2)) < 1e-8,
            "normalized custom curve did not replace preset");
        var blend = BlendFilterBuilder.Composite(ClipBlendMode.Screen, 1, "x=0:y=0:", 960, 540,
            "30", "4", "eval=frame:format=auto:repeatlast=0:eof_action=pass", transparentBase: true);
        Require(blend.Contains("maskedmerge") && blend.Contains("[blendbackmask1]"), "transparent backdrop blend correction");
        var flatProject = new EditorProject();
        var neutral = flatProject.AddTitle(new TitleGraphic(Text: "AV office", Composition:
            new MotionComposition(new LayeredMotionSettings(MotionTextUnit.Word), 4, .2)), 0, 0);
        neutral.Duration = 4;
        var flatSnapshot = TimelineRenderService.Capture(flatProject);
        var native = NativeMotionCompositionPlan.Flatten(flatSnapshot, requireOptIn: false);
        Require(native.Clips.Count == 2 && native.Clips.All(c => c.IsStillImage && c.NestedSequence is null),
            "native neutral group expansion");
        var rejected = false;
        try { NativeMotionCompositionPlan.Flatten(flatSnapshot with { Clips = new[] {
            flatSnapshot.Clips[0] with { Effects = new ClipEffects(Opacity: .5) } } }, requireOptIn: false); }
        catch (NotSupportedException) { rejected = true; }
        Require(rejected, "non-neutral group admitted to flattened native path");
        Console.WriteLine("PASS advanced motion composition contracts");
    }
}
