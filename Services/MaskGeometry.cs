using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Mask coordinates refer to the fitted, pre-affine clip raster,
/// not the padded/composited sequence canvas. Preserve that project convention
/// when mapping monitor input, analysis results and baked attachments.</summary>
internal static class MaskGeometry
{
    internal static double SourceAspect(MediaAsset? asset, double fallback)
    {
        if (asset is null || asset.Width <= 0 || asset.Height <= 0) return fallback;
        return Math.Abs(asset.RotationDegrees % 180) == 90
            ? (double)asset.Height / asset.Width : (double)asset.Width / asset.Height;
    }

    internal static double SourceAspect(EditorProject project,TimelineClip clip,double fallback)
    {
        if(!string.IsNullOrEmpty(clip.SourceSequenceId))
            return project.Sequences.FirstOrDefault(s=>s.Id==clip.SourceSequenceId)?.Settings.AspectRatio??fallback;
        return SourceAspect(project.Media.FirstOrDefault(a=>a.Id==clip.MediaId),fallback);
    }

    internal static (double Zoom,double Rotation,double X,double Y) AffineAt(TimelineClip clip,double time)
    {
        // Evaluating four affine channels must not repeatedly deep-copy a
        // potentially large mask/roto bank via TimelineClip.GetEffects().
        var fx=new ClipEffects(RotationDegrees:clip.RotationDegrees,Zoom:clip.Zoom,
            PositionX:clip.PositionX,PositionY:clip.PositionY);
        double Value(ClipKeyframeProperty p)=>ClipKeyframeMath.Evaluate(fx,clip.Keyframes,p,time);
        return (Value(ClipKeyframeProperty.Zoom),Value(ClipKeyframeProperty.Rotation),
            Value(ClipKeyframeProperty.PositionX),Value(ClipKeyframeProperty.PositionY));
    }

    // Same positive AV_ROUND_NEAR_INF and force_divisible_by rule as
    // FFmpeg CanvasScale. Shared with native delivery and reframe admission.
    internal static (int Width, int Height) FittedRasterSize(CanvasFit fit,
        int sourceWidth, int sourceHeight, int canvasWidth, int canvasHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || canvasWidth <= 0 || canvasHeight <= 0)
            throw new ArgumentException("Invalid fitted raster dimensions.");
        static int Rescale(int value, int numerator, int denominator, int divisible)
        {
            long d = (long)denominator * divisible;
            return checked((int)(((long)value * numerator + d / 2) / d * divisible));
        }
        int divisible = fit == CanvasFit.Fill ? 2 : 1;
        int fromHeight = Rescale(canvasHeight, sourceWidth, sourceHeight, divisible);
        int fromWidth = Rescale(canvasWidth, sourceHeight, sourceWidth, divisible);
        return (fit == CanvasFit.Stretch ? canvasWidth : fit == CanvasFit.Fill
                ? Math.Max(canvasWidth, fromHeight) : Math.Min(canvasWidth, fromHeight),
            fit == CanvasFit.Stretch ? canvasHeight : fit == CanvasFit.Fill
                ? Math.Max(canvasHeight, fromWidth) : Math.Min(canvasHeight, fromWidth));
    }

    internal static (double Width, double Height) RasterSize(CanvasFit fit,
        double sourceAspect, double canvasWidth, double canvasHeight)
    {
        if (fit == CanvasFit.Stretch || !double.IsFinite(sourceAspect) || sourceAspect <= 0)
            return (canvasWidth, canvasHeight);
        var width = canvasHeight * sourceAspect;
        var useWidth = fit == CanvasFit.Fill ? width < canvasWidth : width > canvasWidth;
        return useWidth ? (canvasWidth, canvasWidth / sourceAspect) : (width, canvasHeight);
    }

    internal static (double X, double Y) CanvasPoint(double x, double y,
        double rasterWidth, double rasterHeight, double canvasWidth, double canvasHeight,
        double zoom, double degrees, double positionX, double positionY)
    {
        var px = (x - .5) * rasterWidth * zoom;
        var py = (y - .5) * rasterHeight * zoom;
        var radians = degrees * Math.PI / 180;
        var c = Math.Cos(radians); var s = Math.Sin(radians);
        return (.5 + (c * px - s * py + positionX) / canvasWidth,
                .5 + (s * px + c * py + positionY) / canvasHeight);
    }

    internal static double RasterAspect(TimelineClip clip, MediaAsset? asset, SequenceSettings settings)
    {
        var (w,h) = settings.FitWithin(FfmpegMediaService.PreviewWidth,FfmpegMediaService.PreviewHeight);
        return clip.Fit == CanvasFit.Stretch ? (double)w/h : SourceAspect(asset,(double)w/h);
    }

    // Immutable file identity, including external replacement at the same path.
    internal static (long Length, long WriteTicks) FileRevision(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? (file.Length, file.LastWriteTimeUtc.Ticks) : (-1, -1);
        }
        catch (IOException) { return (-1,-1); }
        catch (UnauthorizedAccessException) { return (-1,-1); }
        catch (ArgumentException) { return (-1,-1); }
    }

    internal sealed class AnalysisRequest
    {
        private readonly EditorProject _project;
        private readonly string _sequence;
        private readonly SequenceSettings _settings;
        private readonly TimelineClip _clip;
        private readonly MediaAsset _asset;
        private readonly SourceMediaSettings _sourceSettings;
        private readonly double _in, _duration, _start;
        private readonly int _track;
        private readonly CanvasFit _fit;
        private readonly VideoStabilizationSettings _stabilization;
        private readonly (long Length,long WriteTicks) _revision;

        internal AnalysisRequest(EditorProject project, TimelineClip clip, MediaAsset asset)
        {
            _project=project; _sequence=project.ActiveSequenceId; _settings=project.SequenceSettings;
            _clip=clip; _asset=asset; _sourceSettings=asset.SourceSettings;
            _in=clip.SourceIn; _duration=clip.Duration; _start=clip.Start; _track=clip.TrackIndex;
            _fit=clip.Fit; _stabilization=clip.Stabilization; _revision=FileRevision(asset.FilePath);
        }

        internal bool Current(EditorProject project)
        {
            if (!ReferenceEquals(project,_project) || project.ActiveSequenceId!=_sequence ||
                project.SequenceSettings!=_settings || !project.Clips.Contains(_clip) ||
                _clip.MediaId!=_asset.Id || _clip.SourceIn!=_in || _clip.Duration!=_duration ||
                _clip.Start!=_start || _clip.TrackIndex!=_track || _clip.Fit!=_fit ||
                _clip.TimeRemap.Enabled || _clip.Stabilization!=_stabilization ||
                !project.TrackExists(_track) || project.LockedTracks[_track] ||
                !project.Media.Any(a=>ReferenceEquals(a,_asset) && a.SourceSettings==_sourceSettings))
                return false;
            try { return _revision.Length>=0 && FileRevision(_asset.FilePath)==_revision; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
}
