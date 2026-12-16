using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CrypticVideo.Models;
using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace CrypticVideo.Services;

/// <summary>
/// Rasterizes editable titles to transparent PNGs for the shared FFmpeg
/// overlay engine. The raster matches the sequence aspect ratio with its
/// short side at 1080 px (1920x1080 for 16:9, 1080x1920 for 9:16), so font
/// sizes keep their meaning and layouts anchor to the real canvas edges. The clip, not this disposable cache, is the source
/// of truth. Skia is already used by Avalonia's rendering backend.
/// </summary>
internal static class GraphicOverlayService
{
    public const int CanvasWidth = 1920;
    public const int CanvasHeight = 1080;

    private static readonly HashSet<string> ImageExtensions = new(
        new[] { ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tif", ".tiff" },
        StringComparer.OrdinalIgnoreCase);

    private static readonly string CacheDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "GraphicCache");
    private static int _cacheChecked;

    public static bool IsImageFile(string path) =>
        ImageExtensions.Contains(Path.GetExtension(path));

    internal const long MaximumCompositionRasterBytes = 128L * 1024 * 1024;
    internal const int MaximumArtworkDimension = 8192;
    private static readonly object RasterGate = new();
    // Layout remains in authored coordinates. Scaling only the physical
    // raster preserves anchor offsets, text wrapping and mask coordinates.
    internal static (int Width,int Height) TitleLayoutCanvas(SequenceSettings? settings)
    {
        if(settings is null)return (CanvasWidth,CanvasHeight);
        if(!SequenceSettings.IsValid(settings))throw new InvalidDataException("Invalid title canvas.");
        var aspect=settings.AspectRatio;
        return aspect>=1
            ? ((int)Math.Round(CanvasHeight*aspect/2)*2,CanvasHeight)
            : (CanvasHeight,(int)Math.Round(CanvasHeight/aspect/2)*2);
    }

    public static (int Width,int Height) TitleCanvas(SequenceSettings? settings)
    {
        var (w,h)=TitleLayoutCanvas(settings);
        var pixels=MaximumCompositionRasterBytes/(4*MotionCompositionService.MaxLayers);
        var scale=Math.Min(1,Math.Min(MaximumArtworkDimension/(double)Math.Max(w,h),
            Math.Sqrt(pixels/((double)w*h))));
        int width=Math.Max(2,(int)Math.Floor(w*scale/2)*2);
        int height=Math.Max(2,(int)Math.Floor(h*scale/2)*2);
        if((long)width*height>pixels)throw new InvalidDataException("Title raster exceeds composition memory budget.");
        return (width,height);
    }

    public static string GetOrCreateTitle(TitleGraphic title, SequenceSettings? settings = null)
    {
        Validate(title);
        var (width, height) = TitleCanvas(settings);
        var (layoutWidth,layoutHeight)=TitleLayoutCanvas(settings);
        if (title.Composition is not null)
            throw new InvalidOperationException("Animated compositions must use their render sequence, not a still.");
        // Keep historic cache keys for the original 16:9 raster.
        var recipe = (width == CanvasWidth && height == CanvasHeight
            ? $"titles-1920x1080-v10-{layoutWidth}x{layoutHeight}|" :
                $"titles-{width}x{height}-v10-{layoutWidth}x{layoutHeight}|") +
            JsonSerializer.Serialize(title with { Composition = null });
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(recipe)))
            .ToLowerInvariant();
        var path = Path.Combine(CacheDirectory, key + ".png");
        if (File.Exists(path)) return path;
        Directory.CreateDirectory(CacheDirectory);
        if (Interlocked.Exchange(ref _cacheChecked, 1) == 0)
            PruneOldCache();
        var temporary = Path.Combine(CacheDirectory, "." + Guid.NewGuid().ToString("N") + ".png");
        lock(RasterGate)
        {
        if(File.Exists(path))return path;
        try
        {
            using (var surface = SKSurface.Create(new SKImageInfo(
                       width, height, SKColorType.Rgba8888, SKAlphaType.Premul)))
            {
                if (surface is null)
                    throw new InvalidOperationException("Could not allocate transparent title artwork.");
                var vectors = title.ShapedTypography && title.RasterMask is null
                    ? new MotionVectorRecipe(width, height) : null;
                surface.Canvas.Scale(width/(float)layoutWidth,height/(float)layoutHeight);
                PaintTitle(surface.Canvas, title, layoutWidth, layoutHeight, vectors: vectors);
                using var image = surface.Snapshot();
                using var data = image.Encode(SKEncodedImageFormat.Png, 100) ??
                    throw new InvalidOperationException("Could not encode title artwork.");
                using var stream = File.Create(temporary);
                if (vectors is null || !vectors.WritePng(stream, data.ToArray())) data.SaveTo(stream);
            }
            try { File.Move(temporary, path); }
            catch (IOException) when (File.Exists(path))
            {
                // An identical title was generated by another preview thread.
            }
            return path;
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (IOException) { }
        }
        }
    }

    /// <summary>
    /// Generate a real, small visual preview using the exact same text and
    /// shape renderer used by exported title PNGs. Thumbnails are kept in
    /// memory by the browser and never enter the project render cache.
    /// </summary>
    public static byte[] RenderTemplateThumbnail(TitleGraphic title)
    {
        Validate(title);
        const int width = 400;
        const int height = 225;
        using var surface = SKSurface.Create(new SKImageInfo(
            width, height, SKColorType.Rgba8888, SKAlphaType.Premul)) ??
            throw new InvalidOperationException("Could not render a title thumbnail.");
        surface.Canvas.Scale(width / (float)CanvasWidth, height / (float)CanvasHeight);
        PaintTitle(surface.Canvas, title, CanvasWidth, CanvasHeight);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 90) ??
            throw new InvalidOperationException("Could not encode a title thumbnail.");
        return data.ToArray();
    }

    // Small, bounded browser preview; production materialises the very
    // same plan as independent PNG-backed timeline clips.
    internal sealed class CompositionPreviewCache : IDisposable
    {
        private readonly Dictionary<TitleGraphic, SKImage> _images = new();
        private (int Width, int Height) _canvas;

        internal SKImage Get(TitleGraphic title, int cw, int ch, int width, int height)
        {
            if (_canvas != (cw, ch)) { Clear(); _canvas = (cw, ch); }
            if (_images.TryGetValue(title, out var image)) return image;
            if (_images.Count >= MotionCompositionService.MaxLayers) Clear();
            using var surface = SKSurface.Create(new SKImageInfo(width, height,
                SKColorType.Rgba8888, SKAlphaType.Premul)) ??
                throw new InvalidOperationException("Cannot allocate motion preview artwork.");
            surface.Canvas.Scale(width / (float)cw, height / (float)ch);
            PaintTitle(surface.Canvas, title, cw, ch);
            image = surface.Snapshot();
            _images.Add(title, image);
            return image;
        }

        public void Clear()
        {
            foreach (var image in _images.Values) image.Dispose();
            _images.Clear();
        }
        public void Dispose() => Clear();
    }

    internal static byte[] RenderCompositionThumbnail(
        IReadOnlyList<MotionCompositionLayer> layers, double time, SequenceSettings settings,
        CompositionPreviewCache? cache = null)
    {
        var (cw, ch) = TitleLayoutCanvas(settings);
        var scale = Math.Min(400f / cw, 225f / ch);
        var width = Math.Max(1, (int)Math.Round(cw * scale));
        var height = Math.Max(1, (int)Math.Round(ch * scale));
        using var surface = SKSurface.Create(new SKImageInfo(width, height,
            SKColorType.Rgba8888, SKAlphaType.Premul)) ??
            throw new InvalidOperationException("Could not allocate composition preview.");
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        var needsBlend = layers.Any(l => l.Placement.Blend != ClipBlendMode.Normal);
        using var scratch = needsBlend ? new SKBitmap(new SKImageInfo(width, height,
            SKColorType.Rgba8888, SKAlphaType.Premul)) : null;
        using var scratchCanvas = scratch is null ? null : new SKCanvas(scratch);
        var composite = needsBlend ? new byte[checked(width * height * 4)] : null;
        foreach (var layer in layers)
        {
            var local = time - layer.Start;
            if (local < 0 || local >= layer.Duration) continue;
            var progress = Math.Clamp(local / layer.Entrance, 0, 1);
            var place = layer.Placement;
            if (!place.Visible || place.Opacity <= 0) continue;
            var alpha = Math.Min(progress, layer.FadeOut > 0
                ? Math.Clamp((layer.Duration - local) / layer.FadeOut, 0, 1) : 1);
            var target = scratchCanvas ?? canvas;
            if (scratchCanvas is not null) target.Clear(SKColors.Transparent);
            using var paint = new SKPaint { Color = SKColors.White.WithAlpha((byte)Math.Round(alpha * place.Opacity * 255)) };
            target.Save();
            target.Scale(width / (float)cw, height / (float)ch);
            target.SaveLayer(paint);
            try
            {
                var keys = MotionCompositionService.Keys(layer);
                double Value(ClipKeyframeProperty property, double basis) =>
                    ClipKeyframeMath.EvaluateSorted(basis, keys.Where(k => k.Property == property).ToArray(), local);
                var space = settings.FitWithin(FfmpegMediaService.PreviewWidth, FfmpegMediaService.PreviewHeight);
                var positionScale = cw / (double)space.Width;
                target.Translate((float)(Value(ClipKeyframeProperty.PositionX, place.X) * positionScale),
                    (float)(Value(ClipKeyframeProperty.PositionY, place.Y) * positionScale));
                target.Translate(cw / 2f, ch / 2f);
                target.RotateDegrees((float)Value(ClipKeyframeProperty.Rotation, place.Rotation));
                var zoom = (float)Value(ClipKeyframeProperty.Zoom, place.Zoom);
                target.Scale(zoom, zoom);
                target.Translate(-cw / 2f, -ch / 2f);
                if (cache is null) PaintTitle(target, layer.Graphic, cw, ch, clear: false);
                else target.DrawImage(cache.Get(layer.Graphic, cw, ch, width, height),
                    new SKRect(0, 0, cw, ch));
                if (layer.DynamicMask("preview-mask") is { } mask)
                    ApplyPreviewMask(target, mask, local, layer.Duration, settings, cw, ch, width, height);
            }
            finally { target.Restore(); target.Restore(); }
            if (scratch is not null)
            {
                target.Flush();
                MotionPreviewBlend.Composite(composite!, scratch.Bytes, place.Blend);
            }
        }
        if (scratch is not null)
        {
            System.Runtime.InteropServices.Marshal.Copy(composite!, 0, scratch.GetPixels(), composite!.Length);
            scratch.NotifyPixelsChanged();
            canvas.DrawBitmap(scratch, 0, 0);
        }
        using var image = surface.Snapshot();
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 90) ??
            throw new InvalidOperationException("Could not encode composition preview.");
        return encoded.ToArray();
    }

    private static void ApplyPreviewMask(SKCanvas canvas, ClipMask mask, double local,
        double duration, SequenceSettings settings, int cw, int ch, int width, int height)
    {
        // Use the actual production coverage formula, including the
        // layer-local motion clock, rather than a differently feathered clip.
        var w = Math.Max(2, width);
        var h = Math.Max(2, height);
        var raster = new SoftwareMaskRasterizer(new MaskRasterRequest(new[] { mask },
            local, 8, false, Math.Max(cw, ch), new MaskRasterTiming(w, h, settings.FrameRate, duration)));
        raster.BeginFrame(0);
        using var pixels = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        var row = new byte[w];
        var rgba = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            raster.Row(y, row);
            for (var x = 0; x < w; x++)
            {
                var at = (y * w + x) * 4;
                rgba[at] = rgba[at + 1] = rgba[at + 2] = rgba[at + 3] = row[x];
            }
        }
        System.Runtime.InteropServices.Marshal.Copy(rgba, 0, pixels.GetPixels(), rgba.Length);
        using var paint = new SKPaint { BlendMode = SKBlendMode.DstIn };
        canvas.DrawBitmap(pixels, new SKRect(0, 0, cw, ch), paint);
    }

    private static void PruneOldCache()
    {
        try
        {
            var files = new DirectoryInfo(CacheDirectory)
                .EnumerateFiles("*.png", SearchOption.TopDirectoryOnly)
                .OrderBy(file => file.LastWriteTimeUtc).ToArray();
            var total = files.Sum(file => file.Length);
            const long limit = 512L * 1024 * 1024;
            foreach (var file in files)
            {
                if (total <= limit &&
                    file.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-60))
                    break;
                try
                {
                    file.Delete();
                    total -= file.Length;
                }
                catch (IOException) { /* Existing preview might have opened it. */ }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static void Validate(TitleGraphic title)
    {
        if (title.Text is null || title.FontFamily is null ||
            title.Text.Length > 800 || title.FontFamily.Length is < 1 or > 128 ||
            title.FontSize is < 18 or > 240 ||
            title.OutlineWidth is < 0 or > 24 ||
            title.ShadowBlur is < 0 or > 24 ||
            !double.IsFinite(title.FontSize) ||
            !double.IsFinite(title.OutlineWidth) ||
            !double.IsFinite(title.ShadowX) || Math.Abs(title.ShadowX) > 32 ||
            !double.IsFinite(title.ShadowY) || Math.Abs(title.ShadowY) > 32 ||
            !double.IsFinite(title.ShadowBlur) ||
            !Enum.IsDefined(title.Layout) ||
            !Enum.IsDefined(title.Alignment) ||
            title.HighlightWordIndex is < -1 or > 200 ||
            !IsColor(title.HighlightColor) ||
            !double.IsFinite(title.Tracking) || title.Tracking is < -5 or > 30)
            throw new InvalidDataException("Invalid title typography or layout.");

        if (!Enum.IsDefined(title.TextUnit) ||
            (title.TextUnit == MotionTextUnit.Whole ? title.TextUnitIndex != -1 :
                title.TextUnitIndex < 0 || title.TextUnitIndex >= MotionCompositionService.UnitCount(title.Text, title.TextUnit)) ||
            (title.SuppressText && title.TextUnit != MotionTextUnit.Whole) ||
            (title.Layout == TitleLayout.Caption && (title.TextUnit != MotionTextUnit.Whole || title.SuppressText || title.SuppressPanel)))
            throw new InvalidDataException("Invalid independent title layer.");

        if (!MotionLayerMask.Valid(title.RasterMask) ||
            title.RasterMask is { } raster && (raster.Feather != 0 || raster.CenterKeys is { Count: > 0 }) ||
            title.Composition is not null && title.RasterMask is not null)
            throw new InvalidDataException("Invalid layer mask.");
        if (title.Composition is { } composition)
        {
            if (title.SuppressText || title.SuppressPanel || title.TextUnit != MotionTextUnit.Whole)
                throw new InvalidDataException("A composition must own its full artwork.");
            MotionCompositionService.ValidateRecipe(title with { Composition = null },
                composition.Settings, composition.SourceDuration, composition.ExitDuration);
        }

        if (title.Shapes is { } shapes)
        {
            if (shapes.Count > 24)
                throw new InvalidDataException("A title supports at most 24 shapes.");
            foreach (var shape in shapes)
            {
                if (shape is null || !Enum.IsDefined(shape.Kind) ||
                    !double.IsFinite(shape.X) || shape.X is < -1920 or > 3840 ||
                    !double.IsFinite(shape.Y) || shape.Y is < -1080 or > 2160 ||
                    !double.IsFinite(shape.Width) || shape.Width is < 1 or > 3840 ||
                    !double.IsFinite(shape.Height) || shape.Height is < 1 or > 2160 ||
                    !double.IsFinite(shape.Rotation) || Math.Abs(shape.Rotation) > 360 ||
                    !double.IsFinite(shape.StrokeWidth) ||
                    shape.StrokeWidth is < 0 or > 60 ||
                    !double.IsFinite(shape.CornerRadius) ||
                    shape.CornerRadius is < 0 or > 300 ||
                    !IsColor(shape.Fill) || !IsColor(shape.Stroke))
                    throw new InvalidDataException("Invalid shape geometry or colour.");
            }
        }

        foreach (var color in new[] { title.Color, title.OutlineColor,
                     title.ShadowColor, title.PanelColor })
            if (!IsColor(color))
                throw new InvalidDataException(
                    "Title colours must be #RRGGBB or #AARRGGBB hexadecimal values.");
    }

    public static bool IsColor(string? color) =>
        color is { Length: 7 or 9 } && color[0] == '#' &&
        color.Skip(1).All(c => char.IsAsciiHexDigit(c));

    private static SKColor Color(string hex)
    {
        // The UI uses #AARRGGBB for transparent colours, matching Skia.
        if (hex.Length == 7) hex = "#FF" + hex[1..];
        return SKColor.Parse(hex);
    }

    private static void PaintTitle(SKCanvas canvas, TitleGraphic title,
        int canvasWidth, int canvasHeight, bool clear = true, MotionVectorRecipe? vectors = null)
    {
        if (clear) canvas.Clear(SKColors.Transparent);
        canvas.Save();
        try
        {
            if (title.RasterMask is { } mask)
            {
                var rect = new SKRect((float)(mask.X * canvasWidth), (float)(mask.Y * canvasHeight),
                    (float)((mask.X + mask.Width) * canvasWidth), (float)((mask.Y + mask.Height) * canvasHeight));
                using var path = new SKPath();
                if (mask.Kind == MotionLayerMaskKind.Ellipse) path.AddOval(rect);
                else path.AddRect(rect);
                canvas.ClipPath(path, mask.Invert ? SKClipOperation.Difference : SKClipOperation.Intersect, true);
            }
            PaintTitleCore(canvas, title, canvasWidth, canvasHeight, vectors);
        }
        finally { canvas.Restore(); }
    }

    private static void PaintTitleCore(SKCanvas canvas, TitleGraphic title, int canvasWidth, int canvasHeight,
        MotionVectorRecipe? vectors)
    {
        // Layout constants were authored for 1920x1080. Vertical anchors are
        // measured from the nearest edge; shapes keep their offset from centre.
        using var face = SKTypeface.FromFamilyName(title.FontFamily,
            new SKFontStyle(title.Bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal,
                SKFontStyleWidth.Normal,
                title.Italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright));
        using var textPaint = new SKPaint
        {
            IsAntialias = true,
            Typeface = face ?? SKTypeface.Default,
            TextSize = (float)title.FontSize,
            TextAlign = SKTextAlign.Left,
            Color = Color(title.Color)
        };

        // Shapes are part of the same raster source as text: transforms,
        // keyframes, opacity, masks and export all use existing clip effects.
        canvas.Save();
        canvas.Translate((canvasWidth - CanvasWidth) / 2f, (canvasHeight - CanvasHeight) / 2f);
        foreach (var shape in title.Shapes ?? Array.Empty<MotionShape>())
            PaintShape(canvas, shape, vectors);
        canvas.Restore();

        float bottomInset = canvasHeight - CanvasHeight;
        using var layout = title.ShapedTypography && title.Layout != TitleLayout.Caption
            ? new MotionTextLayout(textPaint, title.FontFamily) : null;
        var trackingAmount = (float)title.Tracking;
        var shapedLines = layout?.Wrap(title.Text, trackingAmount, canvasWidth - 280);
        var lines = shapedLines?.Select(line => line.Text).ToArray() ??
            Wrap(title.Text, textPaint, canvasWidth - 280, trackingAmount);
        var lineHeight = (float)title.FontSize * 1.22f;
        var total = lines.Length * lineHeight;
        var baseline = title.Layout switch
        {
            TitleLayout.Top => 160f,
            TitleLayout.LowerThird => 812f + bottomInset,
            TitleLayout.Caption => Math.Max(150f,
                972f + bottomInset - (lines.Length - 1) * lineHeight),
            _ => canvasHeight / 2f - total / 2 + (float)title.FontSize
        };
        float TextX(int index)
        {
            var width = shapedLines is null ? MeasuredTextWidth(textPaint, lines[index], trackingAmount)
                : shapedLines[index].Shaped.Width;
            return title.Alignment switch
            {
                TitleTextAlignment.Left => 160,
                TitleTextAlignment.Right => canvasWidth - 160 - width,
                _ => (canvasWidth - width) / 2
            };
        }

        if (!title.SuppressPanel && title.Layout == TitleLayout.Caption)
        {
            // Keep caption edges inside the broadcast-safe lower area.
            var top = baseline - (float)title.FontSize - 28;
            var bottom = baseline + (lines.Length - 1) * lineHeight + 25;
            using var panel = new SKPaint
            {
                Color = Color(title.PanelColor),
                IsAntialias = true
            };
            canvas.DrawRoundRect(new SKRect(105, top, canvasWidth - 105,
                Math.Min(canvasHeight - 35, bottom)), 16, 16, panel);
        }
        if (!title.SuppressPanel && title.Layout == TitleLayout.LowerThird)
        {
            var top = baseline - (float)title.FontSize - 28;
            var bottom = baseline + (lines.Length - 1) * lineHeight + 44;
            using var panel = new SKPaint { Color = Color(title.PanelColor), IsAntialias = true };
            var panelRect = new SKRect(130, top, canvasWidth - 130, Math.Min(canvasHeight - 40, bottom));
            canvas.DrawRoundRect(panelRect, 22, 22, panel);
            using var accent = new SKPaint { Color = Color(title.Color), IsAntialias = true };
            var accentRect = new SKRect(130, top, 144, Math.Min(canvasHeight - 40, bottom));
            canvas.DrawRect(accentRect, accent);
            if (vectors is not null)
            {
                using var panelPath = new SKPath();
                panelPath.AddRoundRect(panelRect, 22, 22);
                vectors.Add(panelPath, panel, canvas.TotalMatrix);
                using var accentPath = new SKPath();
                accentPath.AddRect(accentRect);
                vectors.Add(accentPath, accent, canvas.TotalMatrix);
            }
        }

        if (title.SuppressText) return;
        using var shadowPaint = textPaint.Clone();
        shadowPaint.Color = Color(title.ShadowColor);
        shadowPaint.Style = SKPaintStyle.Fill;
        using var outlinePaint = textPaint.Clone();
        outlinePaint.Color = Color(title.OutlineColor);
        outlinePaint.Style = SKPaintStyle.Stroke;
        outlinePaint.StrokeWidth = (float)title.OutlineWidth;
        outlinePaint.StrokeJoin = SKStrokeJoin.Round;
        if (title.ShadowBlur > 0)
            shadowPaint.MaskFilter = SKMaskFilter.CreateBlur(
                SKBlurStyle.Normal, (float)title.ShadowBlur);

        if (layout is not null)
        {
            // Resolve directional/script/font runs before splitting logical
            // layers. A shaped glyph cluster always belongs to its first
            // logical grapheme, even when displayed in right-to-left order.
            var map = MotionCompositionService.UnitMap(title.Text, title.TextUnit);
            var cursor = 0;
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.Length == 0) continue;
                var logical = new int[line.Length];
                Array.Fill(logical, -1);
                var at = 0;
                foreach (var element in MotionCompositionService.Graphemes(line))
                {
                    if (MotionCompositionService.IsVisibleUnit(element))
                    {
                        var unit = cursor < map.Length ? map[cursor] : -1;
                        cursor++;
                        for (var c = 0; c < element.Length; c++) logical[at + c] = unit;
                    }
                    at += element.Length;
                }
                var shaped = shapedLines![i].Shaped;
                var blobs = new List<SKTextBlob>();
                using var outline = vectors is null ? null : new SKPath();
                var x = TextX(i);
                var y = baseline + i * lineHeight;
                try
                {
                    foreach (var run in shaped.Runs)
                    {
                        using var font = new SKFont(run.Face, textPaint.TextSize);
                        var glyphs = new List<ushort>();
                        var points = new List<SKPoint>();
                        for (var j = 0; j < run.Glyphs.Length; j++)
                        {
                            var cluster = run.Clusters[j];
                            if (cluster < 0 || cluster >= logical.Length ||
                                title.TextUnit != MotionTextUnit.Whole &&
                                logical[cluster] != title.TextUnitIndex) continue;
                            glyphs.Add(run.Glyphs[j]);
                            points.Add(run.Points[j]);
                            if (outline is null || logical[cluster] < 0) continue;
                            using var glyphPath = font.GetGlyphPath(run.Glyphs[j]);
                            if (glyphPath is null || glyphPath.IsEmpty)
                            { vectors!.Reject(); continue; }
                            outline.AddPath(glyphPath, x + run.Points[j].X, y + run.Points[j].Y);
                        }
                        if (glyphs.Count == 0) continue;
                        using var builder = new SKTextBlobBuilder();
                        builder.AddPositionedRun(glyphs.ToArray(), font, points.ToArray());
                        if (builder.Build() is { } blob) blobs.Add(blob);
                    }
                    if (shadowPaint.Color.Alpha > 0)
                        foreach (var blob in blobs)
                            canvas.DrawText(blob, x + (float)title.ShadowX, y + (float)title.ShadowY, shadowPaint);
                    if (title.OutlineWidth > 0)
                        foreach (var blob in blobs) canvas.DrawText(blob, x, y, outlinePaint);
                    foreach (var blob in blobs) canvas.DrawText(blob, x, y, textPaint);
                    if (outline is not null)
                    {
                        if (shadowPaint.Color.Alpha > 0)
                        {
                            using var shadow = new SKPath(outline);
                            shadow.Offset((float)title.ShadowX, (float)title.ShadowY);
                            vectors!.Add(shadow, shadowPaint, canvas.TotalMatrix, (float)title.ShadowBlur);
                        }
                        if (title.OutlineWidth > 0) vectors!.Add(outline, outlinePaint, canvas.TotalMatrix);
                        vectors!.Add(outline, textPaint, canvas.TotalMatrix);
                    }
                }
                finally { foreach (var blob in blobs) blob.Dispose(); }
            }
            return;
        }

        if (title.TextUnit != MotionTextUnit.Whole)
        {
            // Retain the complete layout on every layer. Map visible graphemes
            // back to logical units so a wrapped word keeps its identity.
            var map = MotionCompositionService.UnitMap(title.Text, title.TextUnit);
            var cursor = 0;
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var y = baseline + i * lineHeight;
                var x = TextX(i);
                var tracking = (float)title.Tracking;
                var start = -1;
                var end = 0;
                void DrawRun()
                {
                    if (start < 0) return;
                    var run = line[start..end];
                    var prefix = line[..start];
                    var left = x + MeasuredTextWidth(textPaint, prefix, tracking) +
                        (prefix.Length > 0 ? tracking : 0);
                    if (shadowPaint.Color.Alpha > 0)
                        DrawTrackedText(canvas, run, left + (float)title.ShadowX,
                            y + (float)title.ShadowY, shadowPaint, tracking);
                    if (title.OutlineWidth > 0)
                        DrawTrackedText(canvas, run, left, y, outlinePaint, tracking);
                    DrawTrackedText(canvas, run, left, y, textPaint, tracking);
                    start = -1;
                }
                var at = 0;
                foreach (var element in MotionCompositionService.Graphemes(line))
                {
                    var chosen = MotionCompositionService.IsVisibleUnit(element) &&
                        cursor < map.Length && map[cursor] == title.TextUnitIndex;
                    if (MotionCompositionService.IsVisibleUnit(element)) cursor++;
                    if (chosen)
                    {
                        if (start < 0) start = at;
                        end = at + element.Length;
                    }
                    else DrawRun();
                    at += element.Length;
                }
                DrawRun();
            }
            return;
        }

        var wordCounter = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var y = baseline + i * lineHeight;
            var x = TextX(i);
            if (Color(title.ShadowColor).Alpha > 0)
                DrawTrackedText(canvas, lines[i], x + (float)title.ShadowX,
                    y + (float)title.ShadowY, shadowPaint, (float)title.Tracking);
            if (title.OutlineWidth > 0)
                DrawTrackedText(canvas, lines[i], x, y, outlinePaint, (float)title.Tracking);
            if (title.Layout == TitleLayout.Caption && title.HighlightWordIndex >= 0)
            {
                // The highlighted karaoke segment is a normal title PNG:
                // playback, GPU/CPU compositing and export all see exactly
                // the same frame. Tracking and centring match the base text.
                using var activePaint = textPaint.Clone();
                activePaint.Color = Color(title.HighlightColor);
                foreach (var part in System.Text.RegularExpressions.Regex.Matches(
                    lines[i], @"\S+|\s+").Cast<System.Text.RegularExpressions.Match>())
                {
                    var partText = part.Value;
                    var space = string.IsNullOrWhiteSpace(partText);
                    var chosen = !space && wordCounter == title.HighlightWordIndex;
                    DrawTrackedText(canvas, partText, x, y,
                        chosen ? activePaint : textPaint, (float)title.Tracking);
                    if (!space) wordCounter++;
                    x += MeasuredTextWidth(textPaint, partText, (float)title.Tracking)
                        + (float)title.Tracking;
                }
            }
            else DrawTrackedText(canvas, lines[i], x, y, textPaint, (float)title.Tracking);
        }
    }

    private static float MeasuredTextWidth(SKPaint paint, string text, float tracking)
    {
        if (text.Length == 0) return 0;
        if (Math.Abs(tracking) < .01f) return paint.MeasureText(text);
        var elements = MotionCompositionService.Graphemes(text);
        return elements.Sum(element => paint.MeasureText(element)) +
            tracking * (elements.Length - 1);
    }

    private static void DrawTrackedText(SKCanvas canvas, string value,
        float x, float baseline, SKPaint paint, float tracking)
    {
        if (Math.Abs(tracking) < .01f)
        {
            canvas.DrawText(value, x, baseline, paint);
            return;
        }
        foreach (var glyph in MotionCompositionService.Graphemes(value))
        {
            canvas.DrawText(glyph, x, baseline, paint);
            x += paint.MeasureText(glyph) + tracking;
        }
    }

    private static void PaintShape(SKCanvas canvas, MotionShape shape, MotionVectorRecipe? vectors = null)
    {
        canvas.Save();
        try
        {
            canvas.Translate((float)shape.X, (float)shape.Y);
            canvas.RotateDegrees((float)shape.Rotation);
            var rect = new SKRect(-(float)shape.Width / 2,
                -(float)shape.Height / 2, (float)shape.Width / 2,
                (float)shape.Height / 2);
            using var fill = new SKPaint { Color = Color(shape.Fill),
                IsAntialias = true, Style = SKPaintStyle.Fill };
            using var stroke = new SKPaint { Color = Color(shape.Stroke),
                IsAntialias = true, Style = SKPaintStyle.Stroke,
                StrokeWidth = (float)shape.StrokeWidth };
            void Draw(SKPaint paint)
            {
                switch (shape.Kind)
                {
                    case MotionShapeKind.Rectangle:
                        canvas.DrawRoundRect(rect,
                            (float)shape.CornerRadius, (float)shape.CornerRadius, paint);
                        break;
                    case MotionShapeKind.Ellipse:
                        canvas.DrawOval(rect, paint);
                        break;
                    case MotionShapeKind.Line:
                        canvas.DrawLine(rect.Left, 0, rect.Right, 0, paint);
                        break;
                }
                if (vectors is not null)
                {
                    using var path = new SKPath();
                    switch (shape.Kind)
                    {
                        case MotionShapeKind.Rectangle:
                            path.AddRoundRect(rect, (float)shape.CornerRadius, (float)shape.CornerRadius);
                            break;
                        case MotionShapeKind.Ellipse:
                            path.AddOval(rect);
                            break;
                        case MotionShapeKind.Line:
                            path.MoveTo(rect.Left, 0);
                            path.LineTo(rect.Right, 0);
                            break;
                    }
                    vectors.Add(path, paint, canvas.TotalMatrix);
                }
            }
            if (shape.Kind != MotionShapeKind.Line && fill.Color.Alpha > 0)
                Draw(fill);
            if (shape.StrokeWidth > 0 && stroke.Color.Alpha > 0)
                Draw(stroke);
        }
        finally { canvas.Restore(); }
    }

    private static string[] Wrap(string text, SKPaint paint, float maxWidth,
        float tracking, Func<string, float>? measure = null)
    {
        measure ??= value => MeasuredTextWidth(paint, value, tracking);
        if (string.IsNullOrWhiteSpace(text)) return new[] { " " };
        var result = new List<string>();
        foreach (var paragraph in text.Replace("\r", "").Split('\n'))
        {
            var line = "";
            foreach (var word in System.Text.RegularExpressions.Regex.Split(paragraph.Trim(), @"\s+").Where(w => w.Length != 0))
            {
                var candidate = line.Length == 0 ? word : line + " " + word;
                if (measure(candidate) <= maxWidth)
                {
                    line = candidate;
                    continue;
                }
                if (line.Length > 0)
                {
                    result.Add(line);
                    line = "";
                }
                if (measure(word) <= maxWidth)
                {
                    line = word;
                    continue;
                }
                // Long unspaced names/URLs must wrap too; a single
                // oversized token should not bleed outside the canvas.
                foreach (var character in MotionCompositionService.Graphemes(word))
                {
                    var extended = line + character;
                    if (line.Length > 0 && measure(extended) > maxWidth)
                    {
                        result.Add(line);
                        line = "";
                    }
                    line += character;
                }
            }
            result.Add(line.Length == 0 ? " " : line);
        }
        return result.Take(12).ToArray();
    }
}
