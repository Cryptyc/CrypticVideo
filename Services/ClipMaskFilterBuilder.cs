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

    public static string Video(IEnumerable<ClipMask>? masks, double localStart = 0, int bitDepth = 8)
    {
        var active = (masks ?? Array.Empty<ClipMask>()).Where(m => m.Enabled).ToArray();
        if (active.Length == 0) return "";
        if (active.Length > ClipMask.MaxPerClip || active.Any(m => !ClipMask.IsValid(m, double.MaxValue)))
            throw new ArgumentException("Invalid clip mask.");
        var clock = Math.Abs(localStart) < 1e-8 ? "T" : "(T+" + N(localStart) + ")";
        var opacity = ShapeAlpha(active[0], clock);
        foreach (var mask in active.Skip(1))
            opacity = "max(" + opacity + "," + ShapeAlpha(mask, clock) + ")";
        // 'alpha(X,Y)' samples existing transparency; 'a(X,Y)' is not a geq function.
        // gbrap is required so geq can preserve RGB channels and change alpha.
        var hdr = bitDepth == 10;
        // In HDR keep the native BT.2020 YUV code values exactly; alpha
        // is full resolution in yuva444p10le. No 8-bit RGB detour.
        var result = (hdr
            ? ",format=yuva444p10le,geq=lum='lum(X,Y)':cb='cb(X,Y)':cr='cr(X,Y)'"
            : ",format=gbrap,geq=r='r(X,Y)':g='g(X,Y)':b='b(X,Y)'") +
            ":a='alpha(X,Y)*(" + opacity + ")'" +
            (hdr ? ":interpolation=nearest" : ",format=rgba");
        // Feather only the resulting alpha plane. The subject's RGB remains
        // sharp, including colour-graded and independently keyed pixels.
        var polygonFeather = active.Where(mask =>
            mask.Shape == ClipMaskShape.Polygon).Select(mask => mask.Feather)
            .DefaultIfEmpty(0).Max();
        if (polygonFeather > 0)
            result += (hdr ? ",format=yuva444p10le" : ",format=yuva444p") +
                ",boxblur=lr=0:lp=0:cr=0:cp=0:ar=" +
                "min(20\\,ceil(w*" + N(polygonFeather) + ")):ap=1" +
                (hdr ? "" : ",format=rgba");
        return result;
    }

    private static string ShapeAlpha(ClipMask mask, string clock)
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

    /// <summary>
    /// Even-odd ray casting in FFmpeg geq. Contours can be concave, and the
    /// vertices interpolate linearly between per-shape keyframes. Using geq's
    /// scratch registers avoids expanding each vertex expression 3–5 times
    /// per edge. The evaluation clock includes window/seek mask-local offset.
    ///
    /// Alpha-only blur is applied after this coverage function; polygon
    /// feather does not soften the foreground image itself.
    /// </summary>
    private static string PolygonAlpha(ClipMask mask, string clock)
    {
        var count = mask.PolygonVertices?.Count ?? 0;
        if (count < 3) return "0";
        var expression = new System.Text.StringBuilder("st(4,0)");
        for (var i = 0; i < count; i++)
        {
            var j = (i + 1) % count;
            expression.Append(";st(0,").Append(VertexCoordinate(mask, clock, i, true))
                .Append(");st(1,").Append(VertexCoordinate(mask, clock, i, false))
                .Append(");st(2,").Append(VertexCoordinate(mask, clock, j, true))
                .Append(");st(3,").Append(VertexCoordinate(mask, clock, j, false))
                .Append(')');
            // A horizontal half-open ray crosses edge (i,j) only when
            // the edge straddles this Y and its X-intersection is to the
            // right of the pixel. abs(gt(a,y)-gt(b,y)) is the XOR test.
            expression.Append(";st(4,ld(4)+if(")
                .Append("abs(gt(ld(1),Y/H)-gt(ld(3),Y/H)),")
                .Append("lt(X/W,ld(0)+(Y/H-ld(1))*(ld(2)-ld(0))/")
                .Append("(ld(3)-ld(1)+0.00000001)),0))");
        }
        expression.Append(";if(gt(mod(ld(4),2),0),1,0)");
        return "(" + expression + ")";
    }

    private static string VertexCoordinate(ClipMask mask, string clock,
        int vertexIndex, bool x)
    {
        var vertices = mask.PolygonVertices!;
        var keys = mask.PolygonKeys;
        string Value(MaskVertex v) => N(x ? v.X : v.Y);
        var expression = Value(vertices[vertexIndex]);
        if (keys is { Count: > 0 })
        {
            expression = Value(keys[^1].Vertices[vertexIndex]);
            for (var i = keys.Count - 2; i >= 0; i--)
            {
                var a = keys[i];
                var b = keys[i + 1];
                var before = x ? a.Vertices[vertexIndex].X : a.Vertices[vertexIndex].Y;
                var after = x ? b.Vertices[vertexIndex].X : b.Vertices[vertexIndex].Y;
                var span = Math.Max(1e-8, b.Time - a.Time);
                expression = "if(lt(" + clock + "," + N(b.Time) + ")," +
                    N(before) + "+(" + N(after - before) + ")*(" +
                    clock + "-" + N(a.Time) + ")/" + N(span) + "," + expression + ")";
            }
            expression = "if(lt(" + clock + "," + N(keys[0].Time) + ")," +
                Value(keys[0].Vertices[vertexIndex]) + "," + expression + ")";
        }
        // Existing motion tracking moves the entire contour by centre delta,
        // so hand-adjusted vertices remain correctly registered to the object.
        if (mask.Track is { Count: > 0 })
            expression = "(" + expression + "+" +
                Coordinate(mask, clock, x) + "-" +
                N(x ? mask.CenterX : mask.CenterY) + ")";
        return expression;
    }
}
