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
        Console.WriteLine("PASS advanced motion composition contracts");
    }
}
