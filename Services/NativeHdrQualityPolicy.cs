namespace CrypticVideo.Services;

// Bound HDR raster allocation independently of the SDR bitmap pipeline.
// Adaptive chooses at session creation; changing mode retires the old session.
internal static class NativeHdrQualityPolicy
{
    internal static (int Width,int Height) Select(RenderSequence sequence,PreviewResolutionMode mode,
        bool? highMemoryPressure=null)
    {
        if(mode==PreviewResolutionMode.Performance)return (960,540);
        if(mode==PreviewResolutionMode.Balanced)return (1920,1080);
        var large=sequence.Settings.Width>1920 || sequence.Settings.Height>1080;
        if(!large)return (1920,1080);
        if(mode==PreviewResolutionMode.Full)return (3840,2160);
        return !(highMemoryPressure ?? AdaptivePreviewPolicy.HighMemoryPressure()) &&
            AdaptivePreviewPolicy.CompositionLayers(sequence)<=2 &&
            AdaptivePreviewPolicy.EffectiveVideoEffects(sequence)<=2
            ? (3840,2160) : (1920,1080);
    }
}
