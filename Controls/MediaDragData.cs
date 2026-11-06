using Avalonia.Input;

namespace CrypticVideo.Controls;

/// <summary>
/// Custom application drag payload containing only a media ID. The drop target
/// resolves it against the active project instead of accepting arbitrary paths.
/// Supported by the pinned Avalonia 11.3 release.
/// </summary>
internal static class MediaDragData
{
    public static readonly DataFormat<string> AssetId =
        DataFormat.CreateStringApplicationFormat("crypticvideo-media-id");
}
