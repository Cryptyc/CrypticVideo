using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

// Inert, portable recipe. The normal timeline graph remains authoritative;
// no executable expressions, font files, or GPU-specific project state.
internal sealed record LayeredMotionSettings(
    MotionTextUnit Unit = MotionTextUnit.Whole, double Stagger = .12,
    double Entrance = .35, double Travel = 80);

internal sealed record MotionCompositionLayer(string Name, TitleGraphic Graphic,
    double Start, double Duration, double Entrance, double Travel, double FadeOut);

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

    internal static int[] UnitMap(string text, MotionTextUnit mode)
    {
        var result = new List<int>();
        var word = -1;
        var inside = false;
        foreach (var element in Graphemes(text))
        {
            if (string.IsNullOrWhiteSpace(element)) { inside = false; continue; }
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
        if (!Enum.IsDefined(settings.Unit) ||
            !double.IsFinite(settings.Stagger) || settings.Stagger is < 0 or > 2 ||
            !double.IsFinite(settings.Entrance) || settings.Entrance is < .05 or > 3 ||
            !double.IsFinite(settings.Travel) || Math.Abs(settings.Travel) > 540 ||
            !double.IsFinite(duration) || duration is < .5 or > 120 ||
            !double.IsFinite(fps) || fps is < 1 or > 240 ||
            !double.IsFinite(fadeOut) || fadeOut < 0 ||
            graphic.Layout == TitleLayout.Caption || graphic.TextUnit != MotionTextUnit.Whole ||
            graphic.SuppressText || graphic.SuppressPanel || graphic.HighlightWordIndex != -1)
            throw new InvalidDataException("Invalid layered composition. Use an ordinary non-caption title.");
        var art = new List<(string Name, TitleGraphic Graphic)>();
        var empty = graphic with { Shapes = null, SuppressPanel = true };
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
        var exit = Math.Max(0, Frames(fadeOut));
        var layers = new List<MotionCompositionLayer>(art.Count);
        for (var i = 0; i < art.Count; i++)
        {
            var first = Frames(i * settings.Stagger);
            if (total - first < entry + exit + 1)
                throw new InvalidDataException("Increase duration or reduce stagger, entrance or exit time.");
            layers.Add(new(art[i].Name, art[i].Graphic, first / fps, (total - first) / fps,
                entry / fps, settings.Travel, exit / fps));
        }
        return layers.ToArray();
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
                PositionY = layer.Travel, VideoTransition = VideoTransitionKind.Dissolve,
                VideoFadeIn = layer.Entrance, VideoFadeOut = layer.FadeOut
            };
            clip.Keyframes.Add(new ClipKeyframe(ClipKeyframeProperty.PositionY,
                0, layer.Travel, KeyframeEasing.EaseOut));
            clip.Keyframes.Add(new ClipKeyframe(ClipKeyframeProperty.PositionY, layer.Entrance, 0));
            clips.Add(clip);
        }
        foreach (var clip in clips) project.Clips.Add(clip);
        return clips.ToArray();
    }
}
