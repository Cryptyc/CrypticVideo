using Avalonia;

namespace CrypticVideo.Controls;

/// <summary>
/// The preview bitmap is always a 16:9 frame (960x540) shown uniformly in
/// the viewer. A sequence canvas of another aspect ratio is centred inside
/// it with black bars. Overlays use this to map pointer positions onto the
/// actual canvas rather than the bars.
/// </summary>
internal static class ViewerCanvas
{
    public const double FrameAspect = 16.0 / 9;

    public static Rect Area(Size bounds, double canvasAspect)
    {
        var frameWidth = Math.Min(bounds.Width, bounds.Height * FrameAspect);
        var frameHeight = frameWidth / FrameAspect;
        if (!double.IsFinite(canvasAspect) || canvasAspect <= 0) canvasAspect = FrameAspect;
        var width = Math.Min(frameWidth, frameHeight * canvasAspect);
        var height = width / canvasAspect;
        return new Rect((bounds.Width - width) / 2, (bounds.Height - height) / 2, width, height);
    }
}
