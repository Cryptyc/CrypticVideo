using CrypticVideo.Models;
using CrypticVideo.Services;
using HarfBuzzSharp;
using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace CrypticVideo.Tests;

// Independent whole-run HarfBuzz reference, with explicit run boundaries
// and expected visual ordering rather than MotionTextLayout itemization.
// Compare glyph IDs, UTF-16 clusters, positions and actual painted coverage.
// Font versions may change glyph numbers; compare against the SAME face.
internal static class MotionTypographyReferenceChecks
{
    private static void Require(bool ok,string reason)
    { if(!ok)throw new InvalidOperationException("Typography reference: "+reason); }

    internal static void Run()
    {
        if(!OperatingSystem.IsWindows())return;
        Check("سلام","Arial",new[]{(0,4,Direction.RightToLeft)});
        Check("नमस्ते","Nirmala UI",new[]{(0,6,Direction.LeftToRight)});
        const string mixed="ABC אבג 123";
        // UAX #9 reference visual run order: LTR prefix, European digits,
        // RTL Hebrew and intervening space.
        Require(MotionTextLayout.TryResolveIcuLevels(mixed,out var levels) &&
            levels.SequenceEqual(new byte[]{0,0,0,0,1,1,1,1,2,2,2}),
            "mixed-direction reference embedding levels");
        Check(mixed,"Arial",new[]{(0,4,Direction.LeftToRight),(8,3,Direction.LeftToRight),(4,4,Direction.RightToLeft)});
        Console.WriteLine("PASS Arabic, Indic and mixed-direction reference glyph/coverage fixtures");
    }

    private static void Check(string text,string family,(int Start,int Length,Direction Direction)[] runs)
    {
        using var face=SKTypeface.FromFamilyName(family,new SKFontStyle(
            SKFontStyleWeight.Normal,SKFontStyleWidth.Normal,SKFontStyleSlant.Upright))
            ?? throw new InvalidOperationException("Missing reference font: "+family);
        Require(face.FamilyName.Equals(family,StringComparison.OrdinalIgnoreCase),"reference font substituted: "+family);
        using var paint=new SKPaint { Typeface=face,TextSize=92,IsAntialias=true,
            TextAlign=SKTextAlign.Left,Color=SKColors.White };
        using var font=new SKFont(face,paint.TextSize);
        // Fixed fixtures intentionally use complete primary-font coverage.
        foreach(var rune in text.EnumerateRunes())Require(font.ContainsGlyph(rune.Value),"missing reference glyph in "+family);
        using var shaper=new SKShaper(face);
        var expectedGlyphs=new List<ushort>();
        var expectedClusters=new List<int>();
        var expectedPoints=new List<SKPoint>();
        float width=0;
        foreach(var run in runs)
        {
            using var buffer=new HarfBuzzSharp.Buffer();
            buffer.AddUtf16(text,run.Start,run.Length);
            buffer.Direction=run.Direction;
            buffer.GuessSegmentProperties();
            var result=shaper.Shape(buffer,paint);
            expectedGlyphs.AddRange(result.Codepoints.Select(g=>(ushort)g));
            expectedClusters.AddRange(result.Clusters.Select(c=>(int)c));
            expectedPoints.AddRange(result.Points.Select(p=>new SKPoint(p.X+width,p.Y)));
            width+=result.Width;
        }
        using var layout=new MotionTextLayout(paint,family);
        var actual=layout.Shape(text,0);
        Require(actual.Runs.SelectMany(r=>r.Glyphs).SequenceEqual(expectedGlyphs),"glyph IDs differ: "+text);
        Require(actual.Runs.SelectMany(r=>r.Clusters).SequenceEqual(expectedClusters),"logical clusters differ: "+text);
        Require(Math.Abs(actual.Width-width)<.01,"advance width differs: "+text);
        Require(actual.Runs.SelectMany(r=>r.Points).Zip(expectedPoints,
            (a,b)=>Math.Abs(a.X-b.X)<.01 && Math.Abs(a.Y-b.Y)<.01).All(v=>v),"glyph placement differs: "+text);
        // Paint the independent shaped run directly; compare its alpha
        // coverage with the full production title PNG, not just coordinates.
        using var surface=SKSurface.Create(new SKImageInfo(1920,1080,SKColorType.Rgba8888,SKAlphaType.Premul))
            ?? throw new InvalidOperationException("Cannot allocate reference typography image.");
        surface.Canvas.Clear(SKColors.Transparent);
        using var builder=new SKTextBlobBuilder();
        builder.AddPositionedRun(expectedGlyphs.ToArray(),font,expectedPoints.ToArray());
        using var blob=builder.Build() ?? throw new InvalidOperationException("Missing reference glyph blob.");
        surface.Canvas.DrawText(blob,(1920-width)/2,540-92*1.22f/2+92,paint);
        using var image=surface.Snapshot();
        using var encoded=image.Encode(SKEncodedImageFormat.Png,100);
        using var expected=SKBitmap.Decode(encoded.ToArray());
        var title=new TitleGraphic(Text:text,FontFamily:family,FontSize:92,Bold:false,
            OutlineWidth:0,ShadowColor:"#00000000",ShadowBlur:0,ShapedTypography:true);
        using var painted=SKBitmap.Decode(GraphicOverlayService.GetOrCreateTitle(title));
        Require(expected is not null && painted is not null && painted.Width==1920 && painted.Height==1080,
            "reference bitmap dimensions");
        var a=expected.Pixels;var b=painted.Pixels;
        long error=0,covered=0,severe=0;
        for(int i=0;i<a.Length;i++)
        {
            if(a[i].Alpha==0 && b[i].Alpha==0)continue;
            covered++;
            int delta=Math.Abs(a[i].Alpha-b[i].Alpha);
            error+=delta;if(delta>12)severe++;
        }
        Require(covered>100 && error<=covered*2 && severe*100<=covered,
            "production glyph alpha differs from independent reference: "+text);
    }
}
