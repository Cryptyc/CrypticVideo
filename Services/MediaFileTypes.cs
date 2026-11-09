namespace CrypticVideo.Services;

/// <summary>
/// The file types accepted by the Media Bin and by native Explorer timeline
/// drops. Drag-over can reject obviously incompatible tracks without running
/// ffprobe; placement still validates actual streams after probing.
/// </summary>
internal static class MediaFileTypes
{
    private static readonly HashSet<string> Video = new(
        new[] { ".mp4", ".m4v", ".mov", ".mkv", ".avi", ".webm", ".mxf",
                ".mpg", ".mpeg", ".wmv", ".mts", ".m2ts", ".flv" },
        StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Audio = new(
        new[] { ".mp3", ".wav", ".flac", ".aac", ".ogg", ".opus",
                ".m4a", ".aif", ".aiff" },
        StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Images = new(
        new[] { ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tif", ".tiff" },
        StringComparer.OrdinalIgnoreCase);

    internal static readonly HashSet<string> Extensions = new(
        Video.Concat(Audio).Concat(Images), StringComparer.OrdinalIgnoreCase);

    internal static bool CanPlaceOnTrack(string path, bool videoTrack)
    {
        var extension = Path.GetExtension(path);
        if (!Extensions.Contains(extension)) return false;
        return videoTrack ? !Audio.Contains(extension) : !Images.Contains(extension);
    }
}
