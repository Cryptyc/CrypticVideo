using Avalonia.Input;
using CrypticVideo.Models;

namespace CrypticVideo.Controls;

/// <summary>
/// Strongly typed in-process drag payload: keeps two assets with the same
/// filename distinct, and never exposes an arbitrary external file path.
/// </summary>
internal static class MediaDragData
{
    public static readonly DataFormat<MediaAsset> Asset =
        DataFormat.CreateInProcessFormat<MediaAsset>("crypticvideo-media-asset");
}
