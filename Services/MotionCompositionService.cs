using System.Globalization;
using System.Text;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

// Inert, portable recipe. The normal timeline graph remains authoritative;
// no executable expressions, font files, or GPU-specific project state.
public sealed record LayeredMotionSettings(
    MotionTextUnit Unit = MotionTextUnit.Whole, double Stagger = .12,
    double Entrance = .35, double Travel = 80,
    MotionEntrancePreset Preset = MotionEntrancePreset.Slide,
    MotionExitPreset Exit = MotionExitPreset.Fade,
    KeyframeEasing Easing = KeyframeEasing.EaseOut,
    IReadOnlyList<MotionLayerOverride>? Overrides = null);

public enum MotionEntrancePreset { Slide, Fade, Pop, Spin }
public enum MotionExitPreset { Fade, Slide, Shrink, None }

public enum MotionLayerMaskKind { Rectangle, Ellipse }

// Normalized source coordinates; a mask moves with the layer's transform.
public sealed record MotionLayerMask(MotionLayerMaskKind Kind = MotionLayerMaskKind.Rectangle,
    double X = .25, double Y = .25, double Width = .5, double Height = .5, bool Invert = false,
    double Feather = 0, IReadOnlyList<MaskTrackPoint>? CenterKeys = null)
{
    public static bool Valid(MotionLayerMask? mask) => mask is null ||
        Enum.IsDefined(mask.Kind) && double.IsFinite(mask.X) && double.IsFinite(mask.Y) &&
        double.IsFinite(mask.Width) && double.IsFinite(mask.Height) &&
        mask.X >= 0 && mask.Y >= 0 && mask.Width > 0 && mask.Height > 0 &&
        mask.X + mask.Width <= 1.000000001 && mask.Y + mask.Height <= 1.000000001 &&
        double.IsFinite(mask.Feather) && mask.Feather is >= 0 and <= .25 &&
        (mask.CenterKeys is null || mask.CenterKeys.Count <= 48 &&
            mask.CenterKeys.All(k => k is not null && double.IsFinite(k.Time) && k.Time is >= 0 and <= 1 &&
                double.IsFinite(k.X) && k.X is >= 0 and <= 1 &&
                double.IsFinite(k.Y) && k.Y is >= 0 and <= 1) &&
            mask.CenterKeys.Zip(mask.CenterKeys.Skip(1)).All(p => p.First.Time < p.Second.Time)) &&
        (!mask.UsesClipMask || mask.Width >= .02 && mask.Height >= .02);

    // Keep tiny legacy hard masks in their original raster representation.
    // Normal-sized masks use the shared source-space coverage engine.
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool UsesClipMask => Feather > 0 || CenterKeys is { Count: > 0 } ||
        Width >= .02 && Height >= .02;

    internal ClipMask ToClipMask(double duration, string id) => new(id,
        Kind == MotionLayerMaskKind.Ellipse ? ClipMaskShape.Ellipse : ClipMaskShape.Rectangle,
        "Motion layer mask", Inverted: Invert, CenterX: X + Width / 2, CenterY: Y + Height / 2,
        Width: Width, Height: Height, Feather: Feather,
        Track: CenterKeys?.Select(k => k with { Time = k.Time * duration }).ToArray());

    internal MotionLayerMask Detach() => this with
    {
        CenterKeys = CenterKeys is null ? null : Array.AsReadOnly(CenterKeys.ToArray())
    };
    internal static bool Same(MotionLayerMask? a, MotionLayerMask? b) =>
        a is null ? b is null : b is not null &&
        (a with { CenterKeys = null }) == (b with { CenterKeys = null }) &&
        (a.CenterKeys is null ? b.CenterKeys is null : b.CenterKeys is not null &&
            a.CenterKeys.SequenceEqual(b.CenterKeys));
}

// Custom key times are normalized (0..1 of the layer's own duration).
// A custom lane replaces the preset lane; other preset lanes remain intact.
public sealed record MotionLayerOverride(int Index, double X = 0, double Y = 0,
    double Zoom = 1, double Rotation = 0, double Opacity = 1, bool Visible = true,
    ClipBlendMode Blend = ClipBlendMode.Normal, MotionLayerMask? Mask = null,
    IReadOnlyList<ClipKeyframe>? Keys = null, string? LayerId = null,
    IReadOnlyList<ClipKeyframeProperty>? ReplacedLanes = null);

// The source clock survives trim/split via TimelineClip.SourceIn.
// No renderer-specific assets are persisted.
public sealed record MotionComposition(LayeredMotionSettings Settings,
    double SourceDuration, double ExitDuration);

internal sealed record MotionCompositionLayer(string Name, TitleGraphic Graphic,
    double Start, double Duration, double Entrance, double Travel, double FadeOut,
    MotionEntrancePreset Preset = MotionEntrancePreset.Slide,
    MotionExitPreset Exit = MotionExitPreset.Fade,
    KeyframeEasing Easing = KeyframeEasing.EaseOut,
    MotionLayerOverride? Override = null, string LayerId = "")
{
    public MotionLayerOverride Placement => Override ?? new(0);
    internal ClipMask? DynamicMask(string id) => Placement.Mask is { UsesClipMask: true } mask
        ? mask.ToClipMask(Duration, id) : null;
}

internal static class MotionCompositionService
{
    // The existing native compositor has twelve ordered stages in total.
    // Leave admission of surrounding footage and HDR to its normal checks.
    public const int MaxLayers = 12;

    internal static string[] Graphemes(string text)
    {
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        var result = new List<string>();
        while (enumerator.MoveNext()) result.Add(enumerator.GetTextElement());
        return result.ToArray();
    }

    // Formatting controls (including bidi isolates) are kept in shaping
    // context but must not consume a visible animation unit. A grapheme
    // containing a real character, combining mark or ZWJ emoji remains whole.
    internal static bool IsVisibleUnit(string element) => !string.IsNullOrWhiteSpace(element) &&
        element.EnumerateRunes().Any(r => Rune.GetUnicodeCategory(r) is not
            (UnicodeCategory.Format or UnicodeCategory.Control));

    internal static int[] UnitMap(string text, MotionTextUnit mode)
    {
        var result = new List<int>();
        var word = -1;
        var inside = false;
        foreach (var element in Graphemes(text))
        {
            if (string.IsNullOrWhiteSpace(element)) { inside = false; continue; }
            if (!IsVisibleUnit(element)) continue;
            if (!inside) { word++; inside = true; }
            result.Add(mode == MotionTextUnit.Grapheme ? result.Count :
                mode == MotionTextUnit.Word ? word : 0);
        }
        return result.ToArray();
    }

    internal static int UnitCount(string text, MotionTextUnit mode)
    {
        var map = UnitMap(text, mode);
        return map.Length == 0 ? 0 : map[^1] + 1;
    }

    // Back-to-front order matches the native and FFmpeg timeline compositors.
    // Separate shape/panel layers and logical text units retain the complete
    // title layout, so wrapped text does not re-centre on every entrance.
    public static MotionCompositionLayer[] Plan(TitleGraphic graphic,
        LayeredMotionSettings settings, double duration, double fps, double fadeOut)
    {
        GraphicOverlayService.Validate(graphic);
        return PlanValidated(graphic, settings, duration, fps, fadeOut);
    }

    private static readonly ClipKeyframeProperty[] TransformLanes =
        { ClipKeyframeProperty.PositionX, ClipKeyframeProperty.PositionY,
          ClipKeyframeProperty.Zoom, ClipKeyframeProperty.Rotation };

    private static bool ValidLanes(IReadOnlyList<ClipKeyframeProperty>? lanes) =>
        lanes is null || lanes.Count <= TransformLanes.Length &&
        lanes.Distinct().Count() == lanes.Count && lanes.All(TransformLanes.Contains);

    // Text identities are logical, not visual. Repeated identical units
    // are occurrence-qualified; ambiguous text edits retire text overrides.
    private static string[] LayerIds(TitleGraphic graphic, MotionTextUnit unit)
    {
        var ids = new List<string>();
        var shapes = graphic.Shapes ?? Array.Empty<MotionShape>();
        if (shapes.Any(s => s is null || s.LayerId is { Length: > 100 }))
            throw new InvalidDataException("Invalid motion shape identity.");
        for (var i = 0; i < shapes.Count; i++)
            ids.Add("shape:" + (shapes[i].LayerId ?? "legacy-" + i));
        if (graphic.Layout == TitleLayout.LowerThird) ids.Add("panel");
        for (var i = 0; i < UnitCount(graphic.Text, unit); i++)
            ids.Add("text:" + unit + ":" + i);
        return ids.ToArray();
    }

    // Called at the authoring transaction boundary. Keep existing shape
    // identities on property edits/reorder, allocate IDs for newly authored
    // shapes, and never attach deleted text-unit edits to a different unit.
    internal static TitleGraphic MigrateArtwork(TitleGraphic before, TitleGraphic after)
    {
        if (after.Composition is not { } target) return after;
        var oldShapes = before.Shapes ?? Array.Empty<MotionShape>();
        var newShapes = (after.Shapes ?? Array.Empty<MotionShape>()).ToArray();
        if (newShapes.Any(s => s is null) || oldShapes.Any(s => s is null) || after.Text is null ||
            target.Settings is null || target.Settings.Overrides?.Any(o => o is null) == true)
            throw new InvalidDataException("Invalid composition artwork edit.");
        var used = new HashSet<int>();
        var oldIds = oldShapes.Select((s,i) => s.LayerId ?? "legacy-" + i).ToArray();
        for (var i = 0; i < newShapes.Length; i++)
        {
            var shape = newShapes[i];
            var match = Enumerable.Range(0, oldShapes.Count).FirstOrDefault(j =>
                !used.Contains(j) && (shape.LayerId is not null ? shape.LayerId == oldIds[j] :
                    ReferenceEquals(shape, oldShapes[j])), -1);
            // Prefer object identity for duplicate legacy shapes. Structural
            // matching is safe only when the old match is unambiguous.
            if (match < 0 && shape.LayerId is null)
            {
                var equal = Enumerable.Range(0, oldShapes.Count)
                    .Where(j => !used.Contains(j) && shape == oldShapes[j]).ToArray();
                if (equal.Length == 1) match = equal[0];
            }
            if (match < 0 && newShapes.Length == oldShapes.Count && !used.Contains(i) &&
                shape.LayerId is null && !newShapes.Where((_,j) => j != i).Any(s =>
                    ReferenceEquals(s,oldShapes[i]) || s == oldShapes[i])) match = i;
            if (match >= 0) used.Add(match);
            newShapes[i] = shape with { LayerId = match >= 0 ? oldIds[match] :
                shape.LayerId ?? Guid.NewGuid().ToString("N") };
        }
        after = after with { Shapes = after.Shapes is null ? null : newShapes };
        var ids = LayerIds(after, target.Settings.Unit);
        var source = before.Composition;
        var old = source is null ? ids : LayerIds(before, source.Settings.Unit);
        bool changedText = source is not null && (source.Settings.Unit != target.Settings.Unit ||
            before.Text != after.Text && target.Settings.Unit != MotionTextUnit.Whole);
        var migrated = new List<MotionLayerOverride>();
        foreach (var o in target.Settings.Overrides ?? Array.Empty<MotionLayerOverride>())
        {
            var id = o.LayerId ?? (o.Index >= 0 && o.Index < old.Length ? old[o.Index] : null);
            if (id is null || changedText && id.StartsWith("text:", StringComparison.Ordinal)) continue;
            var index = Array.IndexOf(ids, id);
            if (index >= 0) migrated.Add(o with { Index = index, LayerId = id });
        }
        return after with { Composition = target with { Settings = target.Settings with
            { Overrides = target.Settings.Overrides is null ? null : migrated.OrderBy(o=>o.Index).ToArray() } } };
    }

    internal static void ValidateRecipe(TitleGraphic graphic, LayeredMotionSettings settings,
        double duration, double fadeOut)
    {
        if (settings is null || !Enum.IsDefined(settings.Unit) ||
            !Enum.IsDefined(settings.Preset) || !Enum.IsDefined(settings.Exit) ||
            !Enum.IsDefined(settings.Easing) || settings.Easing == KeyframeEasing.Bezier ||
            settings.Easing == KeyframeEasing.Hold ||
            (settings.Overrides is { } overrides && (overrides.Count > MaxLayers ||
                overrides.Any(o => o is null || o.Index < 0 || o.Index >= MaxLayers ||
                    !double.IsFinite(o.X) || Math.Abs(o.X) > 960 ||
                    !double.IsFinite(o.Y) || Math.Abs(o.Y) > 540 ||
                    !double.IsFinite(o.Zoom) || o.Zoom is < .25 or > 4 ||
                    !double.IsFinite(o.Rotation) || Math.Abs(o.Rotation) > 180 ||
                    !double.IsFinite(o.Opacity) || o.Opacity is < 0 or > 1 ||
                    !Enum.IsDefined(o.Blend) || !MotionLayerMask.Valid(o.Mask) || !ValidCustomKeys(o.Keys) ||
                    !ValidLanes(o.ReplacedLanes) || o.LayerId is { Length: > 128 }) ||
                overrides.Select(o => o.Index).Distinct().Count() != overrides.Count)) ||
            !double.IsFinite(settings.Stagger) || settings.Stagger is < 0 or > 2 ||
            !double.IsFinite(settings.Entrance) || settings.Entrance is < .05 or > 3 ||
            !double.IsFinite(settings.Travel) || Math.Abs(settings.Travel) > 540 ||
            !double.IsFinite(duration) || duration is < .5 or > 120 ||
             !double.IsFinite(fadeOut) || fadeOut < 0 ||
            graphic.Layout == TitleLayout.Caption || graphic.TextUnit != MotionTextUnit.Whole ||
            graphic.SuppressText || graphic.SuppressPanel || graphic.HighlightWordIndex != -1 ||
            graphic.Text is null)
            throw new InvalidDataException("Invalid layered composition. Use an ordinary non-caption title.");
        var ids = LayerIds(graphic, settings.Unit);
        if (ids.Length is < 1 or > MaxLayers || ids.Distinct().Count() != ids.Length ||
            settings.Overrides?.Any(o => o.Index >= ids.Length ||
                o.LayerId is not null && o.LayerId != ids[o.Index]) == true)
            throw new InvalidDataException("Invalid or orphaned motion layer identity.");
    }

    internal static MotionCompositionLayer[] PlanValidated(TitleGraphic graphic,
        LayeredMotionSettings settings, double duration, double fps, double fadeOut)
    {
        ValidateRecipe(graphic, settings, duration, fadeOut);
        if (!double.IsFinite(fps) || fps is < 1 or > 240)
            throw new InvalidDataException("Invalid composition frame rate.");
        var ids = LayerIds(graphic, settings.Unit);
        var art = new List<(string Name, TitleGraphic Graphic)>();
        var empty = graphic with { Shapes = null, SuppressPanel = true, Composition = null,
            ShapedTypography = true };
        foreach (var shape in graphic.Shapes ?? Array.Empty<MotionShape>())
            art.Add(("Shape " + (art.Count + 1),
                empty with { Shapes = new[] { shape }, SuppressText = true }));
        if (graphic.Layout == TitleLayout.LowerThird)
            art.Add(("Panel", empty with { SuppressPanel = false, SuppressText = true }));
        var count = UnitCount(graphic.Text, settings.Unit);
        for (var i = 0; i < count; i++)
            art.Add((settings.Unit == MotionTextUnit.Whole ? "Text" :
                settings.Unit + " " + (i + 1), empty with
                {
                    TextUnit = settings.Unit,
                    TextUnitIndex = settings.Unit == MotionTextUnit.Whole ? -1 : i
                }));
        if (art.Count is < 1 or > MaxLayers)
            throw new InvalidDataException($"Composition needs 1–{MaxLayers} layers; shorten the text or use words.");
        long Frames(double seconds) => (long)Math.Round(seconds * fps, MidpointRounding.AwayFromZero);
        var total = Frames(duration);
        var entry = Math.Max(1, Frames(settings.Entrance));
        var exit = settings.Exit == MotionExitPreset.None ? 0 : Math.Max(0, Frames(fadeOut));
        var layers = new List<MotionCompositionLayer>(art.Count);
        for (var i = 0; i < art.Count; i++)
        {
            var first = Frames(i * settings.Stagger);
            if (total - first < entry + exit + 1)
                throw new InvalidDataException("Increase duration or reduce stagger, entrance or exit time.");
            var placement = settings.Overrides?.FirstOrDefault(o => o.Index == i);
            var layer = new MotionCompositionLayer(art[i].Name,
                art[i].Graphic with { RasterMask = placement?.Mask is { UsesClipMask: false } legacy ? legacy : null }, first / fps, (total - first) / fps,
                entry / fps, settings.Travel, exit / fps, settings.Preset, settings.Exit,
                settings.Easing, placement, ids[i]);
            if (!ClipKeyframeMath.ValidKeys(new TimelineClip { Duration = layer.Duration }, Keys(layer)))
                throw new InvalidDataException("Layer keys are too close together for this duration.");
            if (layer.DynamicMask("motion-mask") is { } mask && !ClipMask.IsValid(mask, layer.Duration))
                throw new InvalidDataException("Invalid motion layer mask at this duration.");
            layers.Add(layer);
        }
        return layers.ToArray();
    }

    // Render-only child: the parent remains one normal title with one set
    // of clip-wide effects, masks, opacity and transforms. Source paths are
    // content-addressed stills; a frame never creates a new raster file.
    internal static RenderSequence Capture(TitleGraphic graphic, SequenceSettings settings,
        double requiredEnd, string clipId)
    {
        GraphicOverlayService.Validate(graphic);
        var composition = graphic.Composition ?? throw new InvalidOperationException("Missing composition.");
        if (!double.IsFinite(requiredEnd) || requiredEnd <= 0 || requiredEnd > 86400)
            throw new InvalidDataException("Invalid composition source interval.");
        var layers = PlanValidated(graphic with { Composition = null }, composition.Settings,
            composition.SourceDuration, settings.FrameRate.Value, composition.ExitDuration);
        var clips = new List<RenderClip>();
        for (var i = 0; i < layers.Length; i++)
        {
            var layer = layers[i];
            var place = layer.Placement;
            // Retain real authored leaves even when every layer is hidden.
            // A transparent group remains a valid source, without a dummy PNG.
            clips.Add(new RenderClip(layer.Name, GraphicOverlayService.GetOrCreateTitle(layer.Graphic, settings),
                layers.Length - 1 - i, layer.Start, layer.Duration, 0,
                new ClipEffects(PositionX: place.X, PositionY: place.Y, Zoom: place.Zoom,
                    RotationDegrees: place.Rotation, Opacity: place.Visible ? place.Opacity : 0,
                    Masks: layer.DynamicMask("motion-mask-" + i) is { } mask ? new[] { mask } : null),
                false, false, "", Keys(layer), VideoTransitionKind.Dissolve,
                layer.Entrance, layer.FadeOut, AudioTransitionKind.None, 0, 0,
                IsStillImage: true, TransitionFullDuration: layer.Duration,
                ClipId: clipId + "/motion/" + i,
                MaskSourceAspect: settings.AspectRatio, BlendMode: place.Blend));
        }
        return new RenderSequence(clips.ToArray(), Math.Max(requiredEnd, layers.Max(l => l.Start + l.Duration)),
            settings, ColourSettings: new ColourManagementSettings(),
            TransparentComposition: true);
    }

    // Detached read-only parameter collections are required by timeline
    // snapshots and clipboard operations, not merely record equality.
    internal static TitleGraphic Detach(TitleGraphic title) => title with
    {
        Shapes = title.Shapes is null ? null : Array.AsReadOnly(title.Shapes.ToArray()),
        RasterMask = title.RasterMask?.Detach(),
        Composition = title.Composition is { } c ? c with
        {
            Settings = c.Settings with { Overrides = c.Settings.Overrides is { } values
                ? Array.AsReadOnly(values.Select(o => o with { Keys = o.Keys is { } keys
                    ? Array.AsReadOnly(keys.ToArray()) : null, Mask = o.Mask?.Detach(),
                    ReplacedLanes = o.ReplacedLanes is { } lanes ? Array.AsReadOnly(lanes.ToArray()) : null }).ToArray()) : null }
        } : null
    };

    internal static bool SameArtwork(TitleGraphic a, TitleGraphic b)
    {
        if ((a with { Shapes = null, Composition = null, RasterMask = null }) !=
            (b with { Shapes = null, Composition = null, RasterMask = null }) ||
            !Same(a.Shapes, b.Shapes) || !MotionLayerMask.Same(a.RasterMask, b.RasterMask)) return false;
        if (a.Composition is not { } ac || b.Composition is not { } bc)
            return a.Composition is null && b.Composition is null;
        return ac.SourceDuration == bc.SourceDuration && ac.ExitDuration == bc.ExitDuration &&
            (ac.Settings with { Overrides = null }) == (bc.Settings with { Overrides = null }) &&
            SameOverrides(ac.Settings.Overrides, bc.Settings.Overrides);
        static bool SameOverrides(IReadOnlyList<MotionLayerOverride>? a, IReadOnlyList<MotionLayerOverride>? b) =>
            a is null ? b is null : b is not null && a.Count == b.Count &&
                a.Zip(b).All(pair => (pair.First with { Keys = null, Mask = null, ReplacedLanes = null }) ==
                    (pair.Second with { Keys = null, Mask = null, ReplacedLanes = null }) &&
                    Same(pair.First.ReplacedLanes, pair.Second.ReplacedLanes) && Same(pair.First.Keys, pair.Second.Keys) && MotionLayerMask.Same(pair.First.Mask, pair.Second.Mask));
        static bool Same<T>(IEnumerable<T>? a, IEnumerable<T>? b) =>
            a is null ? b is null : b is not null && a.SequenceEqual(b);
    }

    internal static bool ValidCustomKeys(IReadOnlyList<ClipKeyframe>? keys) =>
        keys is null || keys.Count <= 128 &&
        keys.All(k => k is not null && k.Property is (ClipKeyframeProperty.PositionX or
            ClipKeyframeProperty.PositionY or ClipKeyframeProperty.Zoom or ClipKeyframeProperty.Rotation)) &&
        ClipKeyframeMath.ValidKeys(new TimelineClip { Duration = 1 }, keys) &&
        keys.All(k => k.Time <= 1);

    internal static ClipKeyframe[] Keys(MotionCompositionLayer layer)
    {
        var place = layer.Placement;
        var values = new List<ClipKeyframe>();
        void Lane(ClipKeyframeProperty property, double basis, double? from, double? to)
        {
            if (from is null && to is null) return;
            var range = ClipKeyframeMath.Range(property);
            double Bound(double v) => Math.Clamp(v, range.Min, range.Max);
            if (from is not null)
            {
                values.Add(new(property, 0, Bound(from.Value), layer.Easing));
                values.Add(new(property, layer.Entrance, basis));
            }
            if (to is not null && layer.FadeOut > 0)
            {
                values.Add(new(property, layer.Duration - layer.FadeOut, basis, KeyframeEasing.EaseIn));
                values.Add(new(property, layer.Duration, Bound(to.Value)));
            }
        }
        Lane(ClipKeyframeProperty.PositionY, place.Y,
            layer.Preset == MotionEntrancePreset.Slide ? place.Y + layer.Travel : null,
            layer.Exit == MotionExitPreset.Slide ? place.Y - layer.Travel : null);
        Lane(ClipKeyframeProperty.Zoom, place.Zoom,
            layer.Preset == MotionEntrancePreset.Pop ? place.Zoom * .65 : null,
            layer.Exit == MotionExitPreset.Shrink ? place.Zoom * .65 : null);
        Lane(ClipKeyframeProperty.Rotation, place.Rotation,
            layer.Preset == MotionEntrancePreset.Spin ? place.Rotation - 45 : null, null);
        var custom = place.Keys ?? Array.Empty<ClipKeyframe>();
        var properties = custom.Select(k => k.Property)
            .Concat(place.ReplacedLanes ?? Array.Empty<ClipKeyframeProperty>()).ToHashSet();
        values.RemoveAll(k => properties.Contains(k.Property));
        values.AddRange(custom.Select(k => k with { Time = k.Time * layer.Duration }));
        return values.OrderBy(k => k.Time).ToArray();
    }

    // Build every clip and validate every destination before touching the
    // project. Caller owns the normal timeline undo transaction.
    public static TimelineClip[] Insert(EditorProject project, int topTrack, double playhead,
        IReadOnlyList<MotionCompositionLayer> layers)
    {
        if (layers.Count is < 1 or > MaxLayers || topTrack < 0 ||
            topTrack + layers.Count > project.VideoTrackCount ||
            !double.IsFinite(playhead) || playhead < 0)
            throw new InvalidOperationException($"Choose {layers.Count} contiguous video tracks, starting with the topmost.");
        var fps = project.FrameRate;
        var anchor = Math.Round(playhead * fps, MidpointRounding.AwayFromZero) / fps;
        var clips = new List<TimelineClip>(layers.Count);
        for (var i = 0; i < layers.Count; i++)
        {
            var layer = layers[i];
            var track = topTrack + layers.Count - 1 - i;
            var start = anchor + layer.Start;
            if (project.LockedTracks[track] || !project.Tracks[track].Visible ||
                project.Clips.Any(c => c.TrackIndex == track &&
                    c.Start < start + layer.Duration - 1e-7 && c.Start + c.Duration > start + 1e-7))
                throw new InvalidOperationException("Composition requires clear, visible, unlocked destination tracks.");
            var clip = new TimelineClip
            {
                Name = layer.Name, TrackIndex = track, Start = start,
                Duration = layer.Duration, Title = layer.Graphic,
                PositionX = layer.Placement.X, PositionY = layer.Placement.Y,
                Zoom = layer.Placement.Zoom, RotationDegrees = layer.Placement.Rotation,
                Opacity = layer.Placement.Visible ? layer.Placement.Opacity : 0,
                BlendMode = layer.Placement.Blend,
                VideoTransition = VideoTransitionKind.Dissolve,
                VideoFadeIn = layer.Entrance, VideoFadeOut = layer.FadeOut
            };
            clip.Keyframes.AddRange(Keys(layer));
            if (layer.DynamicMask(clip.Id + "/mask") is { } mask) clip.Masks.Add(mask);
            clips.Add(clip);
        }
        foreach (var clip in clips) project.Clips.Add(clip);
        return clips.ToArray();
    }
}
