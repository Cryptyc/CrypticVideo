namespace CrypticVideo.Services;

/// <summary>
/// Timeline zoom limits and stepping, shared by the timeline control,
/// toolbar, keyboard commands and project validation.
/// </summary>
internal static class TimelineZoom
{
    public const double Min = 8;
    /// <summary>33 px per frame at 60 fps, enough for frame-accurate trims.</summary>
    public const double Max = 2000;
    /// <summary>Upper bound for the scrollable control width (Skia float precision).</summary>
    public const double MaxTimelineWidth = 16_000_000;
    /// <summary>One zoom step multiplies or divides the scale by this factor.</summary>
    public const double StepFactor = 1.25;
    /// <summary>Width of one frame at the "zoom to frames" level.</summary>
    public const double FramePixels = 24;

    /// <summary>Clamp a zoom so the whole timeline still fits the control width.</summary>
    public static double Clamp(double pixelsPerSecond, double contentSeconds)
    {
        var span = Math.Max(75, (double.IsFinite(contentSeconds) ? contentSeconds : 0) + 15);
        var limit = Math.Min(Max, (MaxTimelineWidth - 400) / span);
        if (!double.IsFinite(pixelsPerSecond)) pixelsPerSecond = 24;
        return Math.Clamp(pixelsPerSecond, Min, Math.Max(Min, limit));
    }

    public static double Step(double pixelsPerSecond, int direction, double contentSeconds) =>
        Clamp(pixelsPerSecond * Math.Pow(StepFactor, Math.Sign(direction)), contentSeconds);

    public static double FrameLevel(double framesPerSecond, double contentSeconds) =>
        Clamp(FramePixels * Math.Max(1, framesPerSecond), contentSeconds);

    public static bool IsValid(double pixelsPerSecond) =>
        double.IsFinite(pixelsPerSecond) && pixelsPerSecond is >= Min and <= Max;
}
