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

    public static string Video(IEnumerable<ClipMask>? masks, double localStart = 0)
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
        return ",format=gbrap,geq=r='r(X,Y)':g='g(X,Y)':b='b(X,Y)':a='alpha(X,Y)*(" +
            opacity + ")',format=rgba";
    }

    private static string ShapeAlpha(ClipMask mask, string clock)
    {
        var cx = Coordinate(mask, clock, x: true);
        var cy = Coordinate(mask, clock, x: false);
        var dx = "abs(X/W-(" + cx + "))";
        var dy = "abs(Y/H-(" + cy + "))";
        string signed;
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
}
