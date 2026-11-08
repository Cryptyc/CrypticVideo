using Avalonia.Input;

namespace CrypticVideo.Controls;

/// <summary>Application-only ID for an effect dragged out of Effects Browser.</summary>
internal static class TimelineEffectDragData
{
    public static readonly DataFormat<string> EffectId =
        DataFormat.CreateStringApplicationFormat("crypticvideo-effect-id");
}
