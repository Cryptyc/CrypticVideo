using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal static class AutomaticReframePlanning
{
    // Position units are fitted preview pixels. FFmpeg uses the width scale
    // for both axes; native delivery may use independent axis scales. Bound
    // against both by using the greater relevant scale for each axis.
    internal sealed record RasterEnvelope(int Width, int Height, int FillWidth, int FillHeight,
        double ScaleX, double ScaleY)
    {
        internal bool Covers(double zoom) =>
            Math.Floor(FillWidth * zoom) >= Width && Math.Floor(FillHeight * zoom) >= Height;

        internal (double X, double Y) Room(double zoom)
        {
            // The FFmpeg zoom filter truncates dimensions. Overlay may
            // truncate coordinates and align to a two-pixel chroma lattice.
            // Reserve two output pixels on each side when panning. Centered
            // Fill remains valid even when there is no surplus raster.
            double Axis(int fill, int canvas, double scale) =>
                Math.Max(0, (Math.Floor(fill * zoom) - canvas) / 2 - 2) / scale;
            return (Axis(FillWidth, Width, ScaleX), Axis(FillHeight, Height, ScaleY));
        }
    }

    internal static RasterEnvelope[] RenderEnvelopes(SequenceSettings settings, int sourceWidth, int sourceHeight)
    {
        var space = settings.FitWithin(FfmpegMediaService.PreviewWidth, FfmpegMediaService.PreviewHeight);
        var outputs = ExportProfiles.Resolutions.Select(r => (r.Width, r.Height))
            .Append((settings.Width, settings.Height))
            .Prepend((FfmpegMediaService.PreviewWidth, FfmpegMediaService.PreviewHeight));
        return outputs.Select(o => settings.FitWithin(o.Item1, o.Item2)).Distinct().Select(canvas =>
        {
            var fitted = MaskGeometry.FittedRasterSize(CanvasFit.Fill, sourceWidth, sourceHeight,
                canvas.Width, canvas.Height);
            double sx = canvas.Width / (double)space.Width;
            double sy = Math.Max(sx, canvas.Height / (double)space.Height);
            return new RasterEnvelope(canvas.Width, canvas.Height, fitted.Width, fitted.Height, sx, sy);
        }).ToArray();
    }

    internal static string? IncompatibleTransform(TimelineClip clip)
    {
        if (clip.Masks.Any(m => m.Application == MaskApplication.CornerPin))
            return "Auto-reframe is not compatible with corner-pin masks. Use a separate nested sequence.";
        if (Math.Abs(clip.RotationDegrees) > 1e-6 ||
            clip.Keyframes.Any(k => k.Property == ClipKeyframeProperty.Rotation))
            return "Auto-reframe requires no static or animated clip rotation. Remove rotation or use a nested sequence.";
        if ((clip.VideoFadeIn > 1e-6 || clip.VideoFadeOut > 1e-6) &&
            (ProfessionalTransitionLibrary.IsSlide(clip.VideoTransition) ||
             ProfessionalTransitionLibrary.IsZoom(clip.VideoTransition)))
            return "Auto-reframe cannot certify a slide or zoom transition. Remove the motion transition before reframing.";
        return null;
    }

    // Positions are in the same fitted preview coordinate space as the
    // existing affine renderer. The caller proposes normalized camera pans;
    // this method supplies linear keys whose entire intervals are safe.
    internal static MaskTrackPoint[] SafePanKeys(IReadOnlyList<MaskTrackPoint> proposed,
        double duration, double baseZoom, IReadOnlyList<ClipKeyframe> zoomKeys,
        double fillWidth, double fillHeight, double canvasWidth, double canvasHeight,
        int preferredLimit, int availablePairs, CancellationToken token = default,
        IReadOnlyList<RasterEnvelope>? renderEnvelopes = null)
    {
        if (!double.IsFinite(duration) || duration <= 0 || proposed.Count < 2 ||
            !double.IsFinite(baseZoom) || !double.IsFinite(fillWidth) || !double.IsFinite(fillHeight) ||
            !double.IsFinite(canvasWidth) || !double.IsFinite(canvasHeight) ||
            fillWidth <= 0 || fillHeight <= 0 || canvasWidth <= 0 || canvasHeight <= 0 ||
            availablePairs < 2 || preferredLimit < 2 ||
            proposed.Any(p => !double.IsFinite(p.Time) || !double.IsFinite(p.X) || !double.IsFinite(p.Y)))
            throw new InvalidOperationException("Invalid reframe geometry or insufficient position keyframe budget.");
        var zoom = zoomKeys.OrderBy(k => k.Time).ToArray();
        double ZoomAt(double time) => ClipKeyframeMath.EvaluateSorted(baseZoom, zoom, time);

        // Eased/linear/Hold segments are monotone between their endpoint
        // values. Bezier segments can overshoot: preserve their interior
        // extrema as well as every authored zoom boundary.
        var critical = new SortedSet<double> { 0, duration };
        foreach (var key in zoom)
            if (key.Time > 0 && key.Time < duration) critical.Add(key.Time);
        for (int i = 1; i < zoom.Length; i++)
        {
            var left = zoom[i - 1]; var right = zoom[i];
            foreach (var fraction in ClipKeyframeMath.BezierExtrema(left, right))
            {
                var time = left.Time + (right.Time - left.Time) * fraction;
                if (time > 0 && time < duration) critical.Add(time);
            }
        }
        var extrema = critical.Select(t => (Time: t, Value: ZoomAt(t))).ToArray();
        // The previous value of a Hold is already represented at the
        // preceding key or interval start, including a jump at clip end.
        double Minimum(double from, double to)
        {
            var value = Math.Min(ZoomAt(from), ZoomAt(to));
            foreach (var point in extrema)
            {
                if (point.Time > to) break;
                if (point.Time > from) value = Math.Min(value, point.Value);
            }
            // At a Hold jump the exact right key evaluates to the new
            // value. Include the old value whenever its half-open segment
            // intersects this interval, independent of critical-time sampling.
            for (int i = 1; i < zoom.Length; i++)
                if (zoom[i - 1].Easing == KeyframeEasing.Hold &&
                    zoom[i - 1].Time < to && zoom[i].Time > from)
                    value = Math.Min(value, zoom[i - 1].Value);
            return value;
        }
        var rasters = renderEnvelopes ?? new[] { new RasterEnvelope((int)Math.Ceiling(canvasWidth),
            (int)Math.Ceiling(canvasHeight), (int)Math.Floor(fillWidth), (int)Math.Floor(fillHeight), 1, 1) };
        if (rasters.Count == 0 || rasters.Any(r => r.Width <= 0 || r.Height <= 0 || r.FillWidth <= 0 ||
            r.FillHeight <= 0 || !double.IsFinite(r.ScaleX) || !double.IsFinite(r.ScaleY) || r.ScaleX <= 0 || r.ScaleY <= 0))
            throw new InvalidOperationException("Invalid renderer geometry.");
        var minimum = Minimum(0, duration);
        if (!double.IsFinite(minimum) || fillWidth * minimum < canvasWidth - 1e-7 ||
            fillHeight * minimum < canvasHeight - 1e-7 || rasters.Any(r => !r.Covers(minimum)))
            throw new InvalidOperationException("Existing zoom exposes canvas edges even at zero pan. Raise the minimum zoom or remove the zoom animation before auto-reframing.");

        // Key slots match project persistence. Preserve authored zoom
        // boundaries first; optional subject motion samples never displace
        // them. If they cannot fit the project limit, fail without editing.
        var times = new SortedDictionary<long, double>();
        void Put(double t)
        {
            if (t >= 0 && t <= duration) times.TryAdd(ClipKeyframeMath.TimeSlot(t), t);
        }
        Put(0); Put(duration);
        foreach (var time in critical) Put(time);
        if (times.Count < 2 || times.Count > availablePairs)
            throw new InvalidOperationException("Zoom animation exceeds the available reframe keyframe budget. Split the clip or simplify zoom keys.");
        int limit = Math.Min(availablePairs, Math.Max(preferredLimit, times.Count));
        var samples = proposed.OrderBy(p => p.Time).ToArray();
        var simplified = MaskMotionTracker.Simplify(samples, preferredLimit);
        // Add neighbouring motion samples to preserve more useful pan near
        // sharp zoom changes, then retain the ordinary simplified motion.
        foreach (var time in critical)
        {
            if (times.Count >= limit) break;
            int index = LowerBound(samples, time);
            if (index > 0) Put(samples[index - 1].Time);
            if (index < samples.Length && times.Count < limit) Put(samples[index].Time);
        }
        foreach (var sample in simplified)
        {
            if (times.Count >= limit) break;
            Put(sample.Time);
        }
        var clock = times.Values.OrderBy(t => t).ToArray();
        var bounds = new double[clock.Length - 1];
        for (int i = 0; i < bounds.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            bounds[i] = Minimum(clock[i], clock[i + 1]);
        }
        (double X, double Y) Room(double z)
        {
            var x = Math.Max(0, (fillWidth * z - canvasWidth) / 2 - 1e-7);
            var y = Math.Max(0, (fillHeight * z - canvasHeight) / 2 - 1e-7);
            foreach (var raster in rasters)
            {
                var room = raster.Room(z);
                x = Math.Min(x, room.X); y = Math.Min(y, room.Y);
            }
            return (x, y);
        }
        var result = new MaskTrackPoint[clock.Length];
        for (int i = 0; i < clock.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var lower = Math.Min(bounds[Math.Max(0, i - 1)], bounds[Math.Min(i, bounds.Length - 1)]);
            var room = Room(lower);
            var desired = Interpolate(samples, clock[i]);
            result[i] = new MaskTrackPoint(clock[i],
                ClipKeyframeMath.ClampValue(ClipKeyframeProperty.PositionX,
                    Math.Clamp(desired.X * canvasWidth, -room.X, room.X)),
                ClipKeyframeMath.ClampValue(ClipKeyframeProperty.PositionY,
                    Math.Clamp(desired.Y * canvasHeight, -room.Y, room.Y)));
        }
        // Continuous interval certificate: linear interpolation is a convex
        // combination of endpoints. Both endpoints must lie inside the
        // smallest envelope across the interval, including eased/Bezier
        // extrema and Hold jumps. This proves safety at subframes too.
        for (int i = 0; i < bounds.Length; i++)
        {
            var room = Room(bounds[i]);
            if (Math.Max(Math.Abs(result[i].X), Math.Abs(result[i + 1].X)) > room.X + 1e-8 ||
                Math.Max(Math.Abs(result[i].Y), Math.Abs(result[i + 1].Y)) > room.Y + 1e-8)
                throw new InvalidOperationException("Unable to certify reframe pan bounds.");
        }
        return result;
    }

    private static int LowerBound(IReadOnlyList<MaskTrackPoint> points, double time)
    {
        int lo = 0, hi = points.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (points[mid].Time < time) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    private static (double X, double Y) Interpolate(IReadOnlyList<MaskTrackPoint> points, double time)
    {
        int index = LowerBound(points, time);
        if (index == 0) return (points[0].X, points[0].Y);
        if (index == points.Count) return (points[^1].X, points[^1].Y);
        var a = points[index - 1]; var b = points[index];
        double t = (time - a.Time) / (b.Time - a.Time);
        return (a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
    }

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
