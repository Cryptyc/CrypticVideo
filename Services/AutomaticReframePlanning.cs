using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal static class AutomaticReframePlanning
{
    internal static double Coverage(IEnumerable<(double Start, double End)> intervals, double duration)
    {
        if (!double.IsFinite(duration) || duration <= 0) return 0;
        double end = 0, total = 0;
        foreach (var interval in intervals.Where(x => double.IsFinite(x.Start) && double.IsFinite(x.End))
            .OrderBy(x => x.Start))
        {
            double lo = Math.Clamp(interval.Start, 0, duration);
            double hi = Math.Clamp(interval.End, lo, duration);
            total += Math.Max(0, hi - Math.Max(lo, end));
            end = Math.Max(end, hi);
        }
        return Math.Clamp(total / duration, 0, 1);
    }

    internal static (double X, double Y) Anchor(SubjectIsolationService.SubjectContour contour)
    {
        if (contour.RingCounts.Length == 0 || contour.RingCounts.Any(n => n < 3) ||
            contour.RingCounts.Sum(n => (long)n) != contour.Vertices.Length ||
            contour.Vertices.Any(v => !double.IsFinite(v.X) || !double.IsFinite(v.Y) ||
                v.X < 0 || v.X > 1 || v.Y < 0 || v.Y > 1))
            throw new InvalidOperationException("Invalid detected subject geometry.");
        var rings = new List<MaskVertex[]>();
        int offset = 0;
        foreach (int count in contour.RingCounts)
        {
            rings.Add(contour.Vertices.Skip(offset).Take(count).ToArray());
            offset += count;
        }
        static double Area(MaskVertex[] ring) => Enumerable.Range(0, ring.Length)
            .Sum(i => ring[i].X * ring[(i + 1) % ring.Length].Y -
                ring[i].Y * ring[(i + 1) % ring.Length].X) / 2;
        var main = rings.MaxBy(r => Math.Abs(Area(r)))!;
        if (Math.Abs(Area(main)) < .0005) throw new InvalidOperationException("No distinct foreground subject.");
        static bool Inside(MaskVertex[] ring, double x, double y)
        {
            bool inside = false;
            for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
            {
                var a = ring[i]; var b = ring[j];
                if ((a.Y > y) != (b.Y > y) && x < (b.X - a.X) * (y - a.Y) / (b.Y - a.Y) + a.X)
                    inside = !inside;
            }
            return inside;
        }
        var left = main.Min(v => v.X); var right = main.Max(v => v.X);
        var top = main.Min(v => v.Y); var bottom = main.Max(v => v.Y);
        var center = (X: (left + right) / 2, Y: (top + bottom) / 2);
        var best = (X: 0d, Y: 0d);
        double distance = double.PositiveInfinity;
        // Search an interior point near the bounding-box centre, excluding holes.
        for (int y = 0; y < 33; y++)
        for (int x = 0; x < 33; x++)
        {
            var px = left + (right - left) * (x + .5) / 33;
            var py = top + (bottom - top) * (y + .5) / 33;
            var d = (px - center.X) * (px - center.X) + (py - center.Y) * (py - center.Y);
            if (d >= distance || !Inside(main, px, py) ||
                rings.Count(r => Inside(r, px, py)) % 2 == 0) continue;
            best = (px, py); distance = d;
        }
        if (!double.IsFinite(distance)) throw new InvalidOperationException("No trackable foreground anchor.");
        return best;
    }
}
