using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// FFmpeg alpha-plane masks. Apply after grade/stack, before rotate/zoom.
/// X/Y are normalized to the decoded image; T is clip-local, including preview
/// slice offset. Multiple enabled masks combine by union, preserving the
/// incoming alpha channel (including transparent titles).
/// </summary>
internal static class ClipMaskFilterBuilder
{
    private static string N(double value) => value.ToString("0.########", CultureInfo.InvariantCulture);

    public static string Video(IEnumerable<ClipMask>? masks, double localStart = 0, int bitDepth = 8, bool separateApplications = false)
    {
        var active = (masks ?? Array.Empty<ClipMask>()).Where(m => m.Enabled && m.Application != MaskApplication.CornerPin).ToArray();
        if (active.Length == 0) return "";
        if (active.Length > ClipMask.MaxPerClip || active.Any(m => !ClipMask.IsValid(m, double.MaxValue)))
            throw new ArgumentException("Invalid clip mask.");
        var opacity = Coverage(active, localStart, separateApplications);
        var hdr = bitDepth == 10;
        return (hdr
            ? ",format=yuva444p10le,geq=lum='lum(X,Y)':cb='cb(X,Y)':cr='cr(X,Y)'"
            : ",format=gbrap,geq=r='r(X,Y)':g='g(X,Y)':b='b(X,Y)'") +
            ":a='alpha(X,Y)*(" + opacity + ")'" +
            (hdr ? ":interpolation=nearest" : ",format=rgba");
    }

    // The mask stream is independent of incoming alpha. All three colour
    // planes carry full-range coverage, including in 10-bit working space.
    internal static string CoverageVideo(IEnumerable<ClipMask> masks, double localStart, int bitDepth = 8)
    {
        var active = masks.Where(m => m.Enabled && m.Application == MaskApplication.Effects).ToArray();
        if (active.Length > ClipMask.MaxPerClip || active.Any(m => !ClipMask.IsValid(m, double.MaxValue)))
            throw new ArgumentException("Invalid effects mask.");
        var value = (bitDepth == 10 ? "1023" : "255") + "*(" + Coverage(active, localStart, false) + ")";
        return bitDepth == 10
            ? ",format=yuva444p10le,geq=lum='" + value + "':cb='" + value + "':cr='" + value + "':a='1023':interpolation=nearest"
            : ",format=gbrap,geq=r='" + value + "':g='" + value + "':b='" + value + "':a='255':interpolation=nearest";
    }

    private static string Coverage(ClipMask[] active, double localStart, bool separateApplications)
    {
        if (active.Length == 0) return "1";
        if (separateApplications)
            return "(" + Coverage(active.Where(m => m.Application == MaskApplication.Clip).ToArray(), localStart, false)
                + ")*(" + Coverage(active.Where(m => m.Application == MaskApplication.Effects).ToArray(), localStart, false) + ")";
        var clock = Math.Abs(localStart) < 1e-8 ? "T" : "(T+" + N(localStart) + ")";
        var opacity = ShapeAlpha(active[0], clock);
        if (active[0].CombineMode == MaskCombineMode.Subtract) opacity = "(1-(" + opacity + "))";
        foreach (var mask in active.Skip(1))
        {
            var coverage = ShapeAlpha(mask, clock);
            opacity = mask.CombineMode switch
            {
                MaskCombineMode.Subtract => "min(" + opacity + ",1-(" + coverage + "))",
                MaskCombineMode.Intersect => "min(" + opacity + "," + coverage + ")",
                _ => "max(" + opacity + "," + coverage + ")"
            };
        }
        return opacity;
    }

    private static string ShapeAlpha(ClipMask mask, string clock)
    {
        if (!mask.HasMotionBlur) return InstantAlpha(mask,clock);
        // Three equally weighted shutter samples. Average coverage, not
        // filtered RGB or incoming alpha, before ordered mask combination.
        var half=N(mask.MotionBlurSeconds*.5);
        return "(("+InstantAlpha(mask,clock)+")+("+InstantAlpha(mask,"("+clock+"-"+half+")")+
            ")+("+InstantAlpha(mask,"("+clock+"+"+half+")")+"))/3";
    }

    private static string InstantAlpha(ClipMask mask, string clock)
    {
        var cx = Coordinate(mask, clock, x: true);
        var cy = Coordinate(mask, clock, x: false);
        var dx = "abs(X/W-(" + cx + "))";
        var dy = "abs(Y/H-(" + cy + "))";
        string signed;
        if (mask.Shape == ClipMaskShape.Polygon)
        {
            var coverage = PolygonAlpha(mask, clock);
            return mask.Inverted ? "(1-(" + coverage + "))" : coverage;
        }
        if (mask.Shape == ClipMaskShape.Rectangle)
            signed = "min(" + N(mask.Width / 2) + "-" + dx + "," +
                N(mask.Height / 2) + "-" + dy + ")";
        else
            signed = "1-sqrt(pow(" + dx + "/" + N(mask.Width / 2) +
                ",2)+pow(" + dy + "/" + N(mask.Height / 2) + ",2))";
        string alpha = mask.Feather < 1e-7
            ? "if(gt(" + signed + ",0),1,0)"
            : "min(1,max(0,(" + signed + ")/" + N(mask.Feather) + "))";
        return mask.Inverted ? "(1-(" + alpha + "))" : alpha;
    }

    private static string Coordinate(ClipMask mask, string clock, bool x)
    {
        var points = mask.Track;
        if (points is null || points.Count == 0)
            return N(x ? mask.CenterX : mask.CenterY);
        var expression = N(x ? points[^1].X : points[^1].Y);
        for (int i = points.Count - 2; i >= 0; i--)
        {
            var a = points[i];
            var b = points[i + 1];
            var v0 = x ? a.X : a.Y;
            var v1 = x ? b.X : b.Y;
            var span = b.Time - a.Time;
            if (span <= 0) continue;
            var interpolated = N(v0) + "+(" + N(v1 - v0) + ")*(" +
                clock + "-" + N(a.Time) + ")/" + N(span);
            expression = "if(lt(" + clock + "," + N(b.Time) + ")," +
                interpolated + "," + expression + ")";
        }
        return "if(lt(" + clock + "," + N(points[0].Time) + ")," +
            N(x ? points[0].X : points[0].Y) + "," + expression + ")";
    }

    // Even-odd fill and nearest segment distance, evaluated independently
    // before combining masks or multiplying incoming alpha.
    private static string PolygonAlpha(ClipMask mask, string clock)
    {
        var count = mask.PolygonVertices?.Count ?? 0;
        if (count < 3) return "0";
        var samples = Enumerable.Range(0,count).SelectMany(edge =>
        {
            var steps = mask.SegmentSteps(edge);
            return Enumerable.Range(0,steps).Select(i => (Edge:edge, T:(double)i/steps));
        }).ToArray();
        var expression = new System.Text.StringBuilder("st(4,0);st(5,1000);st(6,0)");
        for (var i = 0; i < samples.Length; i++)
        {
            var a = samples[i]; var b = samples[(i+1)%samples.Length];
            expression.Append(";st(0,").Append(VertexCoordinate(mask,clock,a.Edge,a.T,true))
                .Append(");st(1,").Append(VertexCoordinate(mask,clock,a.Edge,a.T,false))
                .Append(");st(2,").Append(VertexCoordinate(mask,clock,b.Edge,b.T,true))
                .Append(");st(3,").Append(VertexCoordinate(mask,clock,b.Edge,b.T,false)).Append(')');
            expression.Append(";st(4,ld(4)+if(abs(gt(ld(1),Y/H)-gt(ld(3),Y/H)),")
                .Append("lt(X/W,ld(0)+(Y/H-ld(1))*(ld(2)-ld(0))/(ld(3)-ld(1))),0))");
            expression.Append(";st(7,clip(((X/W-ld(0))*(ld(2)-ld(0))+(Y/H-ld(1))*(ld(3)-ld(1)))/")
                .Append("max(0.000000000001,pow(ld(2)-ld(0),2)+pow(ld(3)-ld(1),2)),0,1))")
                .Append(";st(8,hypot(X/W-ld(0)-ld(7)*(ld(2)-ld(0)),Y/H-ld(1)-ld(7)*(ld(3)-ld(1))))")
                .Append(";if(lt(ld(8),ld(5)),st(5,ld(8))+st(6,")
                .Append(VertexExpression(mask,clock,vs => vs[a.Edge].EdgeFeather ?? mask.Feather))
                .Append("),0)");
        }
        expression.Append(";if(lte(ld(6),0.0000001),mod(ld(4),2),")
            .Append("st(9,clip(0.5+(2*mod(ld(4),2)-1)*ld(5)/(2*ld(6)),0,1));ld(9)*ld(9)*(3-2*ld(9)))");
        return "(" + expression + ")";
    }

    private static string VertexCoordinate(ClipMask mask, string clock, int edge, double t, bool x)
    {
        var expression = VertexExpression(mask, clock, vs =>
        {
            var v = ClipMask.SampleEdge(vs,edge,t);
            return x ? v.X : v.Y;
        });
        if (mask.Track is { Count: > 0 })
            expression = "(" + expression + "+" + Coordinate(mask,clock,x) + "-" +
                N(x ? mask.CenterX : mask.CenterY) + ")";
        return expression;
    }

    private static string VertexExpression(ClipMask mask, string clock,
        Func<IReadOnlyList<MaskVertex>,double> value)
    {
        var keys = mask.PolygonKeys;
        if (keys is not { Count: > 0 }) return N(value(mask.PolygonVertices!));
        var expression = N(value(keys[^1].Vertices));
        for (var i = keys.Count-2; i >= 0; i--)
        {
            var a = keys[i]; var b = keys[i+1];
            var before = value(a.Vertices); var after = value(b.Vertices);
            expression = "if(lt(" + clock + "," + N(b.Time) + ")," + N(before) + "+(" +
                N(after-before) + ")*(" + clock + "-" + N(a.Time) + ")/" +
                N(Math.Max(1e-8,b.Time-a.Time)) + "," + expression + ")";
        }
        return "if(lt(" + clock + "," + N(keys[0].Time) + ")," +
            N(value(keys[0].Vertices)) + "," + expression + ")";
    }
}
