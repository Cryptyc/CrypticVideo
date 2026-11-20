using CrypticVideo.Models;
using CrypticVideo.Services;

// This headless console harness is intentionally opt-in. It exercises the
// same production frame-identity, keyframe and undo paths used by the GUI,
// without Avalonia windows, FFmpeg launches or an automated CI workflow.
var passed = 0;
void Check(string name, Action test)
{
    try
    {
        test();
        Console.WriteLine("PASS " + name);
        passed++;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine("FAIL " + name + ": " + error);
        Environment.ExitCode = 1;
    }
}

void Expect(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

void Near(double actual, double expected, string message) =>
    Expect(Math.Abs(actual - expected) < 1e-6,
        $"{message}: expected {expected}, observed {actual}");

Check("reject old playback generations and old graph revisions", () =>
{
    Expect(PreviewFrameConsistency.AcceptPlayback(5, true, 5, 42, 42),
        "current frame was rejected");
    Expect(!PreviewFrameConsistency.AcceptPlayback(4, true, 5, 42, 42),
        "previous decoder generation was accepted");
    Expect(!PreviewFrameConsistency.AcceptPlayback(5, true, 5, 41, 42),
        "previous effect graph was accepted");
    Expect(!PreviewFrameConsistency.AcceptPlayback(5, false, 5, 42, 42),
        "paused player delivered video");
    Expect(!PreviewFrameConsistency.AcceptPlayback(-1, true, 5, 42, 42),
        "still preview was accepted as playback");
});

Check("reject cancelled and stale still renders", () =>
{
    Expect(PreviewFrameConsistency.AcceptStill(false, 7, 7, 3, 3),
        "current still was rejected");
    Expect(!PreviewFrameConsistency.AcceptStill(true, 7, 7, 3, 3),
        "cancelled burst was accepted");
    Expect(!PreviewFrameConsistency.AcceptStill(false, 6, 7, 3, 3),
        "pre-edit burst was accepted");
    Expect(!PreviewFrameConsistency.AcceptStill(false, 7, 7, 2, 3),
        "pre-proxy burst was accepted");
});

Check("seek and step exactly on rational frames without drifting", () =>
{
    foreach (var rate in SequenceFrameRate.Standard)
    {
        var start = SequenceTimecode.SecondsAt(120000, rate);
        Near(PreviewFrameConsistency.Snap(start + .00001, 6000, rate), start,
            "snap at " + rate.Label);
        var current = start;
        for (var i = 0; i < 500; i++)
            current = PreviewFrameConsistency.Step(current, +1, 6000, rate);
        Expect(PreviewFrameConsistency.FrameAt(current, rate) == 120500,
            "forward frame stepping drifted at " + rate.Label);
        for (var i = 0; i < 500; i++)
            current = PreviewFrameConsistency.Step(current, -1, 6000, rate);
        Expect(PreviewFrameConsistency.FrameAt(current, rate) == 120000,
            "backward frame stepping drifted at " + rate.Label);
        Near(PreviewFrameConsistency.Step(0, -1, 6000, rate), 0,
            "negative cursor at " + rate.Label);
    }
});

Check("seek clamps to the end cursor", () =>
{
    var rate = SequenceFrameRate.Fps29_97;
    var end = PreviewFrameConsistency.Snap(1000, 3.25, rate);
    Expect(PreviewFrameConsistency.FrameAt(end, rate) ==
        (int)Math.Ceiling(3.25 * rate.Value - 1e-8),
        "cursor escaped the end of the sequence");
    Near(PreviewFrameConsistency.Snap(-50, 3.25, rate), 0,
        "negative seek");
});

Check("static rotation and zoom can return to their neutral values", () =>
{
    var clip = new TimelineClip { Start = 0, Duration = 5 };
    ClipTransformEditing.Set(clip, ClipKeyframeProperty.Rotation, 0, 180);
    ClipTransformEditing.Set(clip, ClipKeyframeProperty.Zoom, 0, 2);
    Near(clip.GetEffectsAt(0).RotationDegrees, 180, "initial rotation");
    ClipTransformEditing.Set(clip, ClipKeyframeProperty.Rotation, 0, 0);
    ClipTransformEditing.Set(clip, ClipKeyframeProperty.Zoom, 0, 1);
    Near(clip.GetEffectsAt(0).RotationDegrees, 0, "reset rotation");
    Near(clip.GetEffectsAt(0).Zoom, 1, "reset zoom");
});

Check("adjacent 59.94/60fps animation points remain independent", () =>
{
    foreach (var rate in new[] { SequenceFrameRate.Fps59_94,
                                 SequenceFrameRate.Fps60 })
    {
        var clip = new TimelineClip { Start = 0, Duration = 5 };
        var first = SequenceTimecode.SecondsAt(60, rate);
        var second = SequenceTimecode.SecondsAt(61, rate);
        clip.SetKeyframe(ClipKeyframeProperty.Rotation, first, 180);
        clip.SetKeyframe(ClipKeyframeProperty.Rotation, second, 90);
        Expect(clip.Keyframes.Count == 2, "adjacent keyframes merged");
        ClipTransformEditing.Set(clip, ClipKeyframeProperty.Rotation, first, 0);
        Expect(clip.Keyframes.Count == 2, "editing keyframe deleted neighbour");
        Near(clip.EffectValue(ClipKeyframeProperty.Rotation, first), 0,
            "keyed rotation reset");
        Near(clip.EffectValue(ClipKeyframeProperty.Rotation, second), 90,
            "neighbour keyframe");
        Expect(clip.RemoveKeyframe(ClipKeyframeProperty.Rotation, first),
            "unable to remove selected keyframe");
        Expect(clip.Keyframes.Count == 1, "removing keyframe deleted neighbour");
    }
});

Check("effect changes are undoable and redoable", () =>
{
    var project = new EditorProject();
    var clip = new TimelineClip { Name = "Test footage", Start = 0,
                                  Duration = 5, TrackIndex = 0 };
    project.Clips.Add(clip);
    var before = TimelineState.Capture(project, new[] { clip.Id });
    ClipTransformEditing.Set(clip, ClipKeyframeProperty.Rotation, 0, 180);
    ClipTransformEditing.Set(clip, ClipKeyframeProperty.Zoom, 0, 2);
    var after = TimelineState.Capture(project, new[] { clip.Id });
    var history = new TimelineEditHistory();
    Expect(history.Record(before, after), "edit history rejected change");
    history.Undo(after)!.Restore(project);
    Near(project.Clips.Single().RotationDegrees, 0, "undo rotation");
    Near(project.Clips.Single().Zoom, 1, "undo zoom");
    history.Redo(TimelineState.Capture(project, new[] { clip.Id }))!
        .Restore(project);
    Near(project.Clips.Single().RotationDegrees, 180, "redo rotation");
    Near(project.Clips.Single().Zoom, 2, "redo zoom");
});

Check("preview filter graph returns to neutral after a reset", () =>
{
    var clip = new TimelineClip { Start = 0, Duration = 5 };
    RenderSequence Snapshot()
    {
        var renderClip = new RenderClip("test", "fixture.mp4", 0, 0, 5, 0,
            clip.GetEffects(), false, false, "", clip.Keyframes.ToArray(),
            VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0);
        return new RenderSequence(new[] { renderClip }, 5, SequenceSettings.Default);
    }
    var neutral = TimelinePreviewGraph.VideoFilter(Snapshot());
    ClipTransformEditing.Set(clip, ClipKeyframeProperty.Rotation, 0, 180);
    ClipTransformEditing.Set(clip, ClipKeyframeProperty.Zoom, 0, 2);
    var changed = TimelinePreviewGraph.VideoFilter(Snapshot());
    Expect(changed != neutral && changed.Contains("rotate=a=", StringComparison.Ordinal),
        "the changed preview filter graph ignored rotation");
    ClipTransformEditing.Set(clip, ClipKeyframeProperty.Rotation, 0, 0);
    ClipTransformEditing.Set(clip, ClipKeyframeProperty.Zoom, 0, 1);
    var restored = TimelinePreviewGraph.VideoFilter(Snapshot());
    Expect(restored == neutral,
        "the neutral reset did not remove obsolete transform filters");
});

Check("still cache keys include project and proxy revisions", () =>
{
    var cache = new CompositeStillCache();
    var pixels = new byte[FfmpegMediaService.FrameByteCount];
    pixels[0] = 77;
    cache.Store(5, 120, 2, pixels);
    Expect(cache.TryGet(5, 120, 2, out var hit) && hit[0] == 77,
        "matching cached still not found");
    Expect(!cache.TryGet(6, 120, 2, out _), "old project still reused");
    Expect(!cache.TryGet(5, 120, 3, out _), "old proxy still reused");
    Expect(!cache.TryGet(5, 121, 2, out _), "neighbouring still reused");
    cache.Clear();
    Expect(cache.Count == 0, "cache clear retained frames");
});

Check("GPU-first deadlines are exact even on 4K/60 and NTSC timelines", () =>
{
    foreach (var rate in SequenceFrameRate.Standard)
    {
        var last = GpuFirstFrameSchedule.LastExclusive(120, rate);
        Expect(last == (long)Math.Ceiling(120 * rate.Value - 1e-8),
            "GPU-first final frame bound is wrong");
        var frame = SequenceTimecode.FrameAt(60, rate);
        var second = SequenceTimecode.SecondsAt(frame, rate);
        Expect(GpuFirstFrameSchedule.FrameAt(second, rate) == frame,
            "native frame deadline drifted from rational timebase");
        Expect(GpuFirstFrameSchedule.LastExclusive(0, rate) == 0,
            "empty timeline emitted frames");
    }
});

Check("GPU-first refuses stale plans and unavailable GPU surfaces", () =>
{
    bool Allowed(bool ready, bool present, bool project, bool sequence,
        long captured, long current, int sourceProxy = 3, int currentProxy = 3) =>
        GpuFirstFrameSchedule.IsEligible(ready, present, project,
            sequence, captured, current, sourceProxy, currentProxy);
    Expect(Allowed(true, true, true, true, 7, 7),
        "eligible current native plan refused");
    Expect(!Allowed(false, true, true, true, 7, 7),
        "missing GPU surface accepted");
    Expect(!Allowed(true, false, true, true, 7, 7),
        "missing GPU render plan accepted");
    Expect(!Allowed(true, true, false, true, 7, 7),
        "different project accepted");
    Expect(!Allowed(true, true, true, false, 7, 7),
        "different sequence accepted");
    Expect(!Allowed(true, true, true, true, 6, 7),
        "stale effect revision accepted");
    Expect(!Allowed(true, true, true, true, 7, 7, 2, 3),
        "stale proxy source accepted");
});

Check("GPU-first frame deadlines can seek without accumulating rounding error", () =>
{
    var rate = SequenceFrameRate.Fps59_94;
    var at = SequenceTimecode.FrameAt(10, rate);
    for (var index = 0; index < 10000; index++)
    {
        var seconds = SequenceTimecode.SecondsAt(at + index, rate);
        Expect(GpuFirstFrameSchedule.FrameAt(seconds, rate) == at + index,
            "GPU-first frame number drifted");
    }
});

Check("multi-lane batch moves preserve easing, spacing and other properties", () =>
{
    var clip = new TimelineClip { Start = 0, Duration = 10 };
    clip.SetKeyframe(ClipKeyframeProperty.Rotation, 1, 20, KeyframeEasing.EaseIn);
    clip.SetKeyframe(ClipKeyframeProperty.PositionX, 2, 50, KeyframeEasing.Hold);
    clip.SetKeyframe(ClipKeyframeProperty.VolumeDb, 3, -6);
    var selection = clip.Keyframes.Where(k =>
        k.Property != ClipKeyframeProperty.VolumeDb).ToArray();
    var moved = InspectorKeyframeWorkflow.Translate(clip, selection, 15, 30);
    Expect(moved.Count == 2, "batch move failed");
    Near(moved.Single(k => k.Property == ClipKeyframeProperty.Rotation).Time,
        1.5, "rotation moved incorrectly");
    Near(moved.Single(k => k.Property == ClipKeyframeProperty.PositionX).Time,
        2.5, "position moved incorrectly");
    Expect(moved.Single(k => k.Property == ClipKeyframeProperty.PositionX).Easing ==
        KeyframeEasing.Hold, "easing lost");
    Near(clip.Keyframes.Single(k => k.Property == ClipKeyframeProperty.VolumeDb).Time,
        3, "unselected lane moved");
});

Check("batch movement refuses collisions and clamps at clip edges", () =>
{
    var clip = new TimelineClip { Duration = 4 };
    clip.SetKeyframe(ClipKeyframeProperty.Rotation, 1, 5);
    clip.SetKeyframe(ClipKeyframeProperty.Rotation, 2, 50);
    var first = clip.Keyframes.Single(k => Math.Abs(k.Time - 1) < 1e-6);
    var conflict = InspectorKeyframeWorkflow.Translate(clip, new[] { first }, 30, 30);
    Expect(conflict.Count == 1 && conflict[0].Time < 2,
        "drag jumped across a neighbouring key");
    Near(conflict[0].Time, 59d / 30, "drag did not stop one frame before neighbour");
    Expect(clip.Keyframes.Count == 2, "collision changed the keyframe count");
    var moved = InspectorKeyframeWorkflow.Translate(clip,
        clip.Keyframes.ToArray(), 99999, 30);
    Expect(moved.Count == 2, "bounded movement failed");
    Expect(moved.All(k => k.Time >= 0 && k.Time <= 4), "keys exceeded clip");
    Near(moved.Max(k => k.Time), 4, "group did not stop at edge");
});

Check("curve clipboard anchors compatible X-Y curves and preserves easing", () =>
{
    var source = new TimelineClip { Duration = 8 };
    source.SetKeyframe(ClipKeyframeProperty.PositionX, .5, 40,
        KeyframeEasing.EaseOut);
    source.SetKeyframe(ClipKeyframeProperty.PositionX, 1, 100,
        KeyframeEasing.Hold);
    var copy = InspectorCurveClipboard.Copy(source, ClipKeyframeProperty.PositionX)!;
    var target = new TimelineClip { Duration = 5 };
    Expect(!copy.CanPaste(target, ClipKeyframeProperty.Rotation, 2, 30),
        "incompatible property accepted");
    Expect(!copy.CanPaste(target, ClipKeyframeProperty.PositionY, 4.8, 30),
        "out-of-bounds curve accepted");
    Expect(copy.Paste(target, ClipKeyframeProperty.PositionY, 2, 30),
        "compatible curve rejected");
    var keys = target.Keyframes.OrderBy(k => k.Time).ToArray();
    Expect(keys.Length == 2, "incorrect pasted point count");
    Near(keys[0].Time, 2, "incorrect anchored curve time");
    Near(keys[1].Time, 2.5, "incorrect relative curve spacing");
    Expect(keys[0].Easing == KeyframeEasing.EaseOut &&
           keys[1].Easing == KeyframeEasing.Hold, "curve easing changed");
});

Check("effect group bypass restores mixed states and survives JSON", () =>
{
    var clip = new TimelineClip { Duration = 5 };
    var a = StackEffectRules.Create(StackEffectKind.Blur);
    var b = StackEffectRules.Create(StackEffectKind.Contrast) with { Enabled = false };
    clip.EffectStack.AddRange(new[] { a, b });
    Expect(StackEffectGroupEditing.Group(clip, new[] { a.Id, b.Id }),
        "could not group neighbouring filters");
    var group = clip.EffectStack[0].GroupId;
    Expect(group.Length > 0 && clip.EffectStack[1].GroupId == group,
        "group membership mismatch");
    Expect(StackEffectGroupEditing.ToggleBypass(clip, group),
        "could not bypass group");
    Expect(clip.EffectStack.All(e => !e.Enabled && e.GroupEnabledBeforeBypass.HasValue),
        "bypass did not retain states");
    var json = System.Text.Json.JsonSerializer.Serialize(clip.EffectStack);
    var restored = System.Text.Json.JsonSerializer.Deserialize<StackEffect[]>(json)!;
    clip.EffectStack.Clear();
    clip.EffectStack.AddRange(restored);
    Expect(StackEffectGroupEditing.ToggleBypass(clip, group),
        "could not restore persisted bypass");
    Expect(clip.EffectStack[0].Enabled && !clip.EffectStack[1].Enabled &&
           clip.EffectStack.All(e => e.GroupEnabledBeforeBypass is null),
        "mixed original states were not restored");
    Expect(clip.EffectStack.All(e => StackEffectRules.IsValid(e, false)),
        "grouped effects failed validation");
});

Check("group ordering and undo restore without breaking adjacency", () =>
{
    var project = new EditorProject();
    var clip = new TimelineClip { Duration = 5 };
    var first = StackEffectRules.Create(StackEffectKind.Sepia);
    var second = StackEffectRules.Create(StackEffectKind.Blur);
    var third = StackEffectRules.Create(StackEffectKind.Contrast);
    clip.EffectStack.AddRange(new[] { first, second, third });
    project.Clips.Add(clip);
    var before = TimelineState.Capture(project, new[] { clip.Id });
    Expect(StackEffectGroupEditing.Group(clip, new[] { first.Id, second.Id }),
        "group failed");
    var id = clip.EffectStack[0].GroupId;
    Expect(StackEffectGroupEditing.Move(clip, id, 1), "group failed to move");
    Expect(clip.EffectStack[0].Id == third.Id &&
           clip.EffectStack[1].GroupId == id &&
           clip.EffectStack[2].GroupId == id, "group split during reorder");
    var history = new TimelineEditHistory();
    var after = TimelineState.Capture(project, new[] { clip.Id });
    Expect(history.Record(before, after), "group history not recorded");
    history.Undo(after)!.Restore(project);
    Expect(project.Clips.Single().EffectStack.All(e => e.GroupId == ""),
        "undo did not clear group metadata");
    history.Redo(TimelineState.Capture(project, new[] { clip.Id }))!
        .Restore(project);
    Expect(project.Clips.Single().EffectStack[1].GroupId == id,
        "redo did not restore grouped ordering");
});

Check("batch value edits retain per-property ranges and existing easing", () =>
{
    var clip = new TimelineClip { Duration = 5 };
    clip.SetKeyframe(ClipKeyframeProperty.Rotation, 1, 0, KeyframeEasing.Hold);
    clip.SetKeyframe(ClipKeyframeProperty.Zoom, 2, 1, KeyframeEasing.EaseIn);
    clip.SetKeyframe(ClipKeyframeProperty.VolumeDb, 3, -6);
    var selected = clip.Keyframes.Where(k =>
        k.Property != ClipKeyframeProperty.VolumeDb).ToArray();
    var moved = InspectorKeyframeWorkflow.AdjustValues(clip, selected, 10);
    Expect(moved.Count == 2, "multi-value nudge did not edit both lanes");
    Near(moved.Single(k => k.Property == ClipKeyframeProperty.Rotation).Value,
        36, "rotation nudge should use rotation range");
    Near(moved.Single(k => k.Property == ClipKeyframeProperty.Zoom).Value,
        1.375, "zoom nudge should use zoom range");
    Expect(moved.Single(k => k.Property == ClipKeyframeProperty.Rotation).Easing ==
        KeyframeEasing.Hold, "value nudge changed easing");
    Near(clip.Keyframes.Single(k => k.Property == ClipKeyframeProperty.VolumeDb).Value,
        -6, "unselected value was changed");
});

Console.WriteLine($"Playback/GPU-first/inspector regression checks: {passed}/18 passed.");
if (passed != 18) Environment.ExitCode = 1;
