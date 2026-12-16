using System.Text;
using System.Text.Json;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Portable, inert title artwork and animation recipe. Never embeds binary
/// assets, FFmpeg expressions, scripts, source paths or external dependencies.
/// The editor materialises these values as normal editable TimelineClips.
/// </summary>
internal sealed record MotionGraphicsTemplate(
    string Id, string Name, string Category, string Description,
    TitleGraphic Graphic, double Duration,
    double PositionX, double PositionY, double Zoom, double Rotation,
    IReadOnlyList<ClipKeyframe> Keys,
    double FadeIn = 0.3, double FadeOut = 0.3,
    bool MotionOnly = false,
    VideoTransitionKind Transition = VideoTransitionKind.Dissolve,
    double TransitionSoftness = 0,
    KeyframeEasing TransitionEasing = KeyframeEasing.Linear,
    LayeredMotionSettings? Composition = null);

internal sealed record MotionTemplatePackage(int Version, MotionGraphicsTemplate Template);

internal static class MotionGraphicsTemplateLibrary
{
    public const int MaxCustom = 100;
    private const long MaxFileBytes = 512 * 1024;
    private const int MaxMotionKeys = 160;
    private const int PackageVersion = 7;
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };
    private static string DirectoryName => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo");
    private static string CustomFile => Path.Combine(DirectoryName, "motion-templates.json");
    private static string FavouritesFile => Path.Combine(DirectoryName, "motion-template-favourites.json");

    public static bool Valid(MotionGraphicsTemplate? template)
    {
        if (template is null || template.Id is not { Length: >= 1 and <= 90 } ||
            template.Name is not { Length: >= 1 and <= 90 } ||
            string.IsNullOrWhiteSpace(template.Name) ||
            template.Category is not { Length: >= 1 and <= 48 } ||
            string.IsNullOrWhiteSpace(template.Category) ||
            template.Description is not { Length: <= 300 } ||
            !double.IsFinite(template.Duration) || template.Duration is < .5 or > 120 ||
            !double.IsFinite(template.PositionX) || template.PositionX is < -960 or > 960 ||
            !double.IsFinite(template.PositionY) || template.PositionY is < -540 or > 540 ||
            !double.IsFinite(template.Zoom) || template.Zoom is < .25 or > 4 ||
            !double.IsFinite(template.Rotation) || template.Rotation is < -180 or > 180 ||
            !double.IsFinite(template.FadeIn) || !double.IsFinite(template.FadeOut) ||
            template.FadeIn < 0 || template.FadeOut < 0 ||
            template.FadeIn + template.FadeOut > template.Duration ||
            !Enum.IsDefined(template.Transition) ||
            !Enum.IsDefined(template.TransitionEasing) || template.TransitionEasing == KeyframeEasing.Bezier ||
            !double.IsFinite(template.TransitionSoftness) ||
            template.TransitionSoftness is < 0 or > .25 ||
            template.Graphic is null ||
            template.Keys is not { Count: <= MaxMotionKeys } ||
            template.Keys.Any(key => !ValidKey(key, template.Duration)) ||
            template.Keys.GroupBy(key => (key.Property, Frame: ClipKeyframeMath.TimeSlot(key.Time)))
                .Any(group => group.Count() > 1))
            return false;
        try
        {
            GraphicOverlayService.Validate(template.Graphic);
            if (template.Graphic.Composition is not null) return false;
            if (template.Composition is not null)
            {
                if (template.MotionOnly) return false;
                MotionCompositionService.ValidateRecipe(template.Graphic, template.Composition,
                    template.Duration, template.FadeOut);
            }
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException) { return false; }
    }

    private static bool ValidKey(ClipKeyframe? key, double duration)
    {
        if (key is null || key.Property is not
            (ClipKeyframeProperty.PositionX or ClipKeyframeProperty.PositionY or
             ClipKeyframeProperty.Zoom or ClipKeyframeProperty.Rotation) ||
            !Enum.IsDefined(key.Easing) ||
            !ClipKeyframeMath.ValidTimeControls(key.BezierTimeOut, key.BezierTimeIn) ||
            !double.IsFinite(key.BezierOut) || key.BezierOut is < -1 or > 1 ||
            !double.IsFinite(key.BezierIn) || key.BezierIn is < -1 or > 1 ||
            !double.IsFinite(key.Time) || key.Time < 0 || key.Time > duration ||
            !double.IsFinite(key.Value)) return false;
        var range = ClipKeyframeMath.Range(key.Property);
        return key.Value >= range.Min && key.Value <= range.Max;
    }

    private static MotionGraphicsTemplate BuiltIn(
        string id, string name, string category, string description,
        TitleGraphic graphic, string animation, double duration = 4,
        bool motionOnly = false)
    {
        var arrival = Math.Min(.6, duration * .25);
        var keys = animation switch
        {
            "slide-up" => new[] {
                new ClipKeyframe(ClipKeyframeProperty.PositionY, 0, 170, KeyframeEasing.EaseOut),
                new ClipKeyframe(ClipKeyframeProperty.PositionY, arrival, 0) },
            "slide-left" => new[] {
                new ClipKeyframe(ClipKeyframeProperty.PositionX, 0, -490, KeyframeEasing.EaseOut),
                new ClipKeyframe(ClipKeyframeProperty.PositionX, arrival, 0) },
            "slide-right" => new[] {
                new ClipKeyframe(ClipKeyframeProperty.PositionX, 0, 490, KeyframeEasing.EaseOut),
                new ClipKeyframe(ClipKeyframeProperty.PositionX, arrival, 0) },
            "pop" => new[] {
                new ClipKeyframe(ClipKeyframeProperty.Zoom, 0, .55, KeyframeEasing.EaseOut),
                new ClipKeyframe(ClipKeyframeProperty.Zoom, arrival, 1) },
            "spin" => new[] {
                new ClipKeyframe(ClipKeyframeProperty.Rotation, 0, -35, KeyframeEasing.EaseOut),
                new ClipKeyframe(ClipKeyframeProperty.Rotation, arrival, 0) },
            "pulse" => new[] {
                new ClipKeyframe(ClipKeyframeProperty.Zoom, 0, .92, KeyframeEasing.EaseOut),
                new ClipKeyframe(ClipKeyframeProperty.Zoom, duration * .3, 1.08, KeyframeEasing.EaseInOut),
                new ClipKeyframe(ClipKeyframeProperty.Zoom, duration * .6, 1) },
            "drift" => new[] {
                new ClipKeyframe(ClipKeyframeProperty.PositionY, 0, 20, KeyframeEasing.EaseInOut),
                new ClipKeyframe(ClipKeyframeProperty.PositionY, duration * .5, -20, KeyframeEasing.EaseInOut),
                new ClipKeyframe(ClipKeyframeProperty.PositionY, duration, 20) },
            _ => Array.Empty<ClipKeyframe>()
        };
        return new MotionGraphicsTemplate(
            "builtin-" + id, name, category, description, graphic,
            duration, 0, 0, 1, 0, keys, .28, .28, motionOnly);
    }

    public static IReadOnlyList<MotionGraphicsTemplate> BuiltIns()
    {
        var white = new TitleGraphic();
        var lower = white with
        {
            Text = "ALEX MORGAN\nCreative Director", Layout = TitleLayout.LowerThird,
            FontSize = 66, Alignment = TitleTextAlignment.Left,
            PanelColor = "#D017233A", ShadowColor = "#66000000",
            Shapes = new[] {
                new MotionShape(X: 960, Y: 995, Width: 1640, Height: 8,
                    Fill: "#FF42C7D5", CornerRadius: 3) }
        };
        var callout = white with
        {
            Text = "DISCOVER MORE", FontSize = 80, Tracking = 3,
            Shapes = new[] {
                new MotionShape(Kind: MotionShapeKind.Ellipse,
                    X: 960, Y: 540, Width: 1170, Height: 235,
                    Fill: "#C0192845", Stroke: "#FF4ED7DB",
                    StrokeWidth: 5) }
        };
        var caption = white with
        {
            Text = "EVERY MOMENT COUNTS",
            Layout = TitleLayout.Caption, FontSize = 73,
            PanelColor = "#D5000000", OutlineWidth = 4,
            ShadowColor = "#FF000000"
        };
        var overlay = white with
        {
            Text = "NEW COLLECTION", FontSize = 112, Tracking = 5,
            Shapes = new[] {
                new MotionShape(X: 960, Y: 540, Width: 1550, Height: 300,
                    Fill: "#A0131C32", Stroke: "#FFEFAB60",
                    StrokeWidth: 4, CornerRadius: 28) }
        };
        return new[]
        {
            BuiltIn("layered-broadcast", "Layered Broadcast", "Lower Thirds",
                "Separate accent, panel and text enter in sequence; in a single editable composition.",
                lower, "slide-left") with { Composition = new LayeredMotionSettings() },
            BuiltIn("word-rise", "Word Rise", "Overlays",
                "Two independently animated words in a single composition.",
                white with { Text = "CREATE MORE", FontSize = 110 }, "slide-up")
                with { Composition = new LayeredMotionSettings(MotionTextUnit.Word) },
            BuiltIn("letter-rise", "Letter Rise", "Overlays",
                "Short headline with staggered grapheme entrances.",
                white with { Text = "GO!", FontSize = 150 }, "slide-up")
                with { Composition = new LayeredMotionSettings(MotionTextUnit.Grapheme) },
            BuiltIn("broadcast", "Broadcast Teal", "Lower Thirds",
                "Broadcast identification with teal accent and lower panel.", lower, "slide-left"),
            BuiltIn("cinematic", "Cinematic Identity", "Lower Thirds",
                "Elegant lower-third typography with a gold rule.",
                lower with { Color = "#FFFFDFB0", PanelColor = "#D01B1A23",
                    Shapes = new[] {
                        new MotionShape(X: 960, Y: 995, Width: 1640, Height: 7,
                            Fill: "#FFE1AE71") } }, "slide-up"),
            BuiltIn("minimal", "Minimal Speaker", "Lower Thirds",
                "Minimal speaker name with no border.",
                lower with { PanelColor = "#99202230", Color = "#FFFFFFFF",
                    Shapes = Array.Empty<MotionShape>() }, "slide-up"),
            BuiltIn("neon-name", "Neon ID", "Lower Thirds",
                "Bright purple edge and glowing name.",
                lower with { Color = "#FFEDDEFF", OutlineColor = "#FF9A55FC",
                    OutlineWidth = 5, ShadowColor = "#AA8B48FF", ShadowBlur = 14,
                    PanelColor = "#D0171228" }, "slide-right"),
            BuiltIn("tip", "Quick Tip Bubble", "Callouts",
                "Pill-shaped tip that springs into view.", callout, "pop"),
            BuiltIn("pointer", "Annotation Pointer", "Callouts",
                "An arrow-like accent line and centered annotation.",
                callout with { Text = "LOOK HERE", FontSize = 85,
                    Shapes = new[] {
                        new MotionShape(Kind: MotionShapeKind.Line, X: 1200,
                            Y: 675, Width: 440, Height: 10, Fill: "#00000000",
                            Stroke: "#FFFFB759", StrokeWidth: 14, Rotation: 25) } },
                "slide-left"),
            BuiltIn("location", "Location Tag", "Callouts",
                "Travel location and rounded label.",
                callout with { Text = "📍 LONDON", FontSize = 90,
                    Color = "#FFFFFFFF" }, "slide-up"),
            BuiltIn("social", "Social Caption", "Captions",
                "High contrast social short caption.", caption, "pop", 2.8),
            BuiltIn("subtitle", "Documentary Caption", "Captions",
                "Understated documentary subtitle on dark panel.",
                caption with { Text = "A story worth telling…",
                    FontSize = 58, Bold = false,
                    PanelColor = "#BC0B101B" }, "slide-up", 3.5),
            BuiltIn("outlined", "Outlined Caption", "Captions",
                "Strong white outlined caption with transparent panel.",
                caption with { PanelColor = "#00000000",
                    OutlineWidth = 8, OutlineColor = "#FF000000" }, "pop", 2.5),
            BuiltIn("intro", "Trailer Headline", "Overlays",
                "Dramatic full-frame title with editorial card.", overlay, "pop"),
            BuiltIn("subscribe", "Subscribe Banner", "Overlays",
                "Animated social call-to-action.",
                overlay with { Text = "SUBSCRIBE", FontSize = 130,
                    Color = "#FFFFFFFF", Shapes = new[] {
                        new MotionShape(X: 960, Y: 540, Width: 1450, Height: 290,
                            Fill: "#E0BD2553", CornerRadius: 60) } }, "slide-up"),
            BuiltIn("score", "Match Score", "Overlays",
                "Compact score / status overlay.",
                overlay with { Text = "HOME  2 : 1  AWAY", Layout = TitleLayout.Top,
                    FontSize = 70, Shapes = new[] {
                        new MotionShape(X: 960, Y: 140, Width: 1150, Height: 150,
                            Fill: "#CC192C45", CornerRadius: 20) } }, "slide-right"),
            BuiltIn("watermark", "Corner Signature", "Overlays",
                "Subtle reusable overlay signature.",
                white with { Text = "YOUR BRAND", Layout = TitleLayout.Top,
                    Alignment = TitleTextAlignment.Right, FontSize = 52,
                    Color = "#BBFFFFFF", OutlineWidth = 0 }, "drift", 6),
            BuiltIn("slide-motion", "Smooth Slide", "Motion Presets",
                "Apply a smooth slide-up entrance to an existing title.",
                white with { Text = "SMOOTH SLIDE" }, "slide-up", 3, true),
            BuiltIn("fly-motion", "Fly Across", "Motion Presets",
                "Slide in from the left with smooth easing.",
                white with { Text = "FLY ACROSS" }, "slide-left", 3, true),
            BuiltIn("pop-motion", "Spring Pop", "Motion Presets",
                "Quick scale-up entrance.",
                white with { Text = "SPRING POP" }, "pop", 3, true),
            BuiltIn("spin-motion", "Gentle Spin", "Motion Presets",
                "Rotate into position.",
                white with { Text = "GENTLE SPIN" }, "spin", 3, true),
            BuiltIn("pulse-motion", "Soft Pulse", "Motion Presets",
                "Soft scale pulse for animated text.",
                white with { Text = "SOFT PULSE" }, "pulse", 3, true),
            BuiltIn("drift-motion", "Slow Drift", "Motion Presets",
                "Continuous vertical drift.",
                white with { Text = "SLOW DRIFT" }, "drift", 5, true)
        };
    }

    /// <summary>
    /// Surface existing user-saved title styles alongside newer animated
    /// recipes. The legacy file is read-only here and keeps working in the
    /// inspector's established style controls.
    /// </summary>
    public static IReadOnlyList<MotionGraphicsTemplate> SavedTitleStyles() =>
        TitleStyleLibrary.Load().Select(style => new MotionGraphicsTemplate(
            "style-" + style.Name.ToUpperInvariant(),
            style.Name, "Saved Styles",
            "Existing saved title style. Apply or add motion with the inspector.",
            style.Graphic with { Composition = null, TextUnit = MotionTextUnit.Whole,
                TextUnitIndex = -1, SuppressPanel = false, SuppressText = false }, 5, 0, 0, 1, 0,
            Array.Empty<ClipKeyframe>(), .25, .25)).ToArray();

    public static List<MotionGraphicsTemplate> LoadCustom()
    {
        try
        {
            if (!File.Exists(CustomFile)) return new();
            if (new FileInfo(CustomFile).Length > MaxFileBytes) return new();
            var items = JsonSerializer.Deserialize<List<MotionGraphicsTemplate>>(
                File.ReadAllText(CustomFile), Json) ?? new();
            if (items.Count > MaxCustom || items.Any(p => !Valid(p)) ||
                items.Any(p => p.Id.StartsWith("builtin-", StringComparison.Ordinal) ||
                    p.Id.StartsWith("style-", StringComparison.Ordinal)) ||
                items.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != items.Count)
                return new();
            return items;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                     or JsonException) { return new(); }
    }

    public static void SaveCustom(IReadOnlyList<MotionGraphicsTemplate> items)
    {
        if (items.Count > MaxCustom || items.Any(p => !Valid(p)) ||
            items.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != items.Count ||
            items.Any(p => p.Id.StartsWith("builtin-", StringComparison.Ordinal) ||
                p.Id.StartsWith("style-", StringComparison.Ordinal)))
            throw new InvalidDataException("Invalid or duplicate custom templates.");
        var json = JsonSerializer.Serialize(items, Json);
        if (Encoding.UTF8.GetByteCount(json) > MaxFileBytes)
            throw new InvalidDataException("Template library exceeds 512 KiB.");
        AtomicFile.WriteAllText(CustomFile, json);
    }

    public static HashSet<string> LoadFavourites()
    {
        try
        {
            if (!File.Exists(FavouritesFile)) return new(StringComparer.Ordinal);
            if (new FileInfo(FavouritesFile).Length > 32_768)
                return new(StringComparer.Ordinal);
            var ids = JsonSerializer.Deserialize<string[]>(File.ReadAllText(FavouritesFile), Json);
            return (ids ?? Array.Empty<string>())
                .Where(id => id is { Length: > 0 and <= 90 }).Take(200)
                .ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                     or JsonException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    public static void SaveFavourites(IReadOnlyCollection<string> favourites)
    {
        if (favourites.Count > 200 || favourites.Any(id => id.Length is < 1 or > 90))
            throw new InvalidDataException("Invalid favourite IDs.");
        AtomicFile.WriteAllText(FavouritesFile,
            JsonSerializer.Serialize(favourites.OrderBy(id => id), Json));
    }

    public static MotionGraphicsTemplate Capture(TimelineClip clip, string name,
        string category)
    {
        if (clip.Title is null || clip.IsAudio ||
            !double.IsFinite(clip.Duration) || clip.Duration is < .5 or > 120 ||
            string.IsNullOrWhiteSpace(name) || name.Trim().Length > 90 ||
            string.IsNullOrWhiteSpace(category) || category.Trim().Length > 48)
            throw new InvalidOperationException(
                "Select a title between 0.5 and 120 seconds, and enter a name and category.");
        var duration = clip.Title.Composition?.SourceDuration ?? clip.Duration;
        var keys = clip.Keyframes.Where(k => k.Property is
            ClipKeyframeProperty.PositionX or ClipKeyframeProperty.PositionY or
            ClipKeyframeProperty.Rotation or ClipKeyframeProperty.Zoom)
            .Where(k => k.Time <= duration).ToArray();
        var preset = new MotionGraphicsTemplate(
            Guid.NewGuid().ToString("N"), name.Trim(), category.Trim(),
            "Reusable title and motion captured from an edited timeline clip.",
            clip.Title with { Shapes = clip.Title.Shapes?.ToArray(), Composition = null },
            duration, clip.PositionX, clip.PositionY, clip.Zoom,
            clip.RotationDegrees, keys,
            clip.Title.Composition is null ? Math.Min(clip.VideoFadeIn, duration / 2) : 0,
            clip.Title.Composition?.ExitDuration ?? Math.Min(clip.VideoFadeOut, duration / 2),
            Transition: clip.VideoTransition,
            TransitionSoftness: clip.VideoTransitionSoftness,
            TransitionEasing: clip.VideoTransitionEasing,
            Composition: clip.Title.Composition?.Settings);
        if (!Valid(preset))
            throw new InvalidDataException(
                "This title contains unsupported or out-of-range template values.");
        return preset;
    }

    public static MotionGraphicsTemplate Import(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length > MaxFileBytes)
            throw new InvalidDataException("Motion template is missing or larger than 512 KiB.");
        var document = JsonSerializer.Deserialize<MotionTemplatePackage>(
            File.ReadAllText(path), Json);
        if (document is null || document.Version is < 1 or > PackageVersion || !Valid(document.Template))
            throw new InvalidDataException(
                "Unsupported or invalid .crypticmotion template (supported versions 1–7).");
        return document.Template with
        {
            Id = Guid.NewGuid().ToString("N"),
            Graphic = document.Template.Graphic with
            {
                Shapes = document.Template.Graphic.Shapes?.ToArray()
            },
            Keys = document.Template.Keys.ToArray()
        };
    }

    public static void Export(MotionGraphicsTemplate template, string path)
    {
        if (!Valid(template))
            throw new InvalidDataException("Invalid motion template cannot be exported.");
        var document = JsonSerializer.Serialize(
            new MotionTemplatePackage(PackageVersion, template), Json);
        if (Encoding.UTF8.GetByteCount(document) > MaxFileBytes)
            throw new InvalidDataException("Template exceeds 512 KiB.");
        AtomicFile.WriteAllText(path, document);
    }

    // Scale the effective, already bounded control positions in the same
    // coordinate space as endpoints. Preview and apply use this exact plan.
    internal static ClipKeyframe[] ScaleKeys(MotionGraphicsTemplate template,double duration,double strength)
    {
        if(!double.IsFinite(duration)||duration<=0||!double.IsFinite(strength)||strength<0||strength>2)
            throw new InvalidOperationException("Invalid motion scaling.");
        var result=new List<ClipKeyframe>();
        foreach(var lane in template.Keys.GroupBy(k=>k.Property))
        {
            var property=lane.Key;
            var basis=property switch
            {
                ClipKeyframeProperty.PositionX=>template.PositionX,
                ClipKeyframeProperty.PositionY=>template.PositionY,
                ClipKeyframeProperty.Zoom=>template.Zoom,
                _=>template.Rotation
            };
            var (min,max)=ClipKeyframeMath.Range(property);
            double Scale(double value)=>ClipKeyframeMath.ClampValue(property,basis+(value-basis)*strength);
            var points=lane.OrderBy(k=>k.Time).ToArray();
            for(var k=0;k<points.Length;k++)
            {
                var point=points[k];
                var scaled=point with {Time=Math.Clamp(point.Time*duration/template.Duration,0,duration),Value=Scale(point.Value)};
                if(k+1<points.Length && point.Easing==KeyframeEasing.Bezier)
                {
                    var right=points[k+1];
                    var (b,c)=ClipKeyframeMath.BezierControls(point,right);
                    scaled=scaled with {BezierOut=(Scale(b)-scaled.Value)/(max-min),
                        BezierIn=(Scale(c)-Scale(right.Value))/(max-min)};
                }
                result.Add(scaled);
            }
        }
        if(result.Count>MaxMotionKeys || result.Select(k=>(k.Property,ClipKeyframeMath.TimeSlot(k.Time))).Distinct().Count()!=result.Count)
            throw new InvalidOperationException("Motion scaling would collide animation keys.");
        return result.OrderBy(k=>k.Time).ToArray();
    }

    /// <summary>Apply as a native editable title, preserving subframe timing.</summary>
    public static void Apply(TimelineClip clip, MotionGraphicsTemplate template,
        TitleGraphic graphic, double duration, double motionStrength,
        double frameRate, bool replaceAppearance = true)
    {
        if (template.Composition is not null)
            throw new InvalidOperationException("Insert a layered composition instead of applying it to one clip.");
        if (!Valid(template) || clip.IsAudio || clip.Title is null ||
            !double.IsFinite(duration) || duration is < .5 or > 120 ||
            !double.IsFinite(motionStrength) || motionStrength is < 0 or > 2)
            throw new InvalidOperationException("Invalid title, duration or motion strength.");
        if (replaceAppearance && !template.MotionOnly)
            GraphicOverlayService.Validate(graphic);
        var scaled=ScaleKeys(template,duration,motionStrength);
        if(clip.Keyframes.Count(k=>k.Property is not (ClipKeyframeProperty.PositionX or
            ClipKeyframeProperty.PositionY or ClipKeyframeProperty.Zoom or ClipKeyframeProperty.Rotation))+scaled.Length>2048)
            throw new InvalidOperationException("Motion template exceeds the animation key limit.");
        // Existing titles may carry masks, caption timing and filters whose
        // time coordinates must remain valid. Callers normally preserve the
        // target duration on application. Reject an unsafe duration change
        // rather than saving a project with out-of-range annotations.
        if (clip.Masks.Any(mask => !ClipMask.IsValid(mask, duration)) ||
            clip.Keyframes.Any(k =>
                k.Property is not (ClipKeyframeProperty.PositionX or
                    ClipKeyframeProperty.PositionY or ClipKeyframeProperty.Zoom or
                    ClipKeyframeProperty.Rotation) && k.Time > duration))
            throw new InvalidOperationException(
                "This title has timed effects beyond the requested duration. " +
                "Keep its existing duration or trim the timed effects first.");
        clip.Duration = duration;
        if (replaceAppearance && !template.MotionOnly)
        {
            clip.Title = graphic with { Shapes = graphic.Shapes?.ToArray() };
            // Replacing artwork or text invalidates word-level caption
            // timings even when the new template is also caption-styled.
            clip.CaptionWords.Clear();
            clip.CaptionGroupId = "";
        }
        clip.PositionX = template.PositionX;
        clip.PositionY = template.PositionY;
        clip.Zoom = template.Zoom;
        clip.RotationDegrees = template.Rotation;
        clip.Keyframes.RemoveAll(k => k.Property is
            ClipKeyframeProperty.PositionX or ClipKeyframeProperty.PositionY or
            ClipKeyframeProperty.Zoom or ClipKeyframeProperty.Rotation);
        clip.Keyframes.AddRange(scaled);
        clip.Keyframes.Sort((a, b) => a.Time.CompareTo(b.Time));
        clip.VideoTransition = template.Transition;
        clip.VideoTransitionSoftness = template.TransitionSoftness;
        clip.VideoTransitionEasing = template.TransitionEasing;
        clip.VideoFadeIn = Math.Min(template.FadeIn * duration / template.Duration,
            duration / 2);
        clip.VideoFadeOut = Math.Min(template.FadeOut * duration / template.Duration,
            duration - clip.VideoFadeIn);
        clip.ClampTransitionsToDuration(duration);
    }
}
