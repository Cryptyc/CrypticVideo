namespace CrypticVideo.Services;

/// <summary>Reject a probe if the destination changed between inspection
/// and publication. This is a fast filesystem identity, not a content hash.</summary>
internal readonly record struct MediaSourceFileStamp(string Path, long Size, long LastWriteTicks)
{
    public static MediaSourceFileStamp Capture(string path)
    {
        var info = new FileInfo(System.IO.Path.GetFullPath(path));
        if (!info.Exists) throw new FileNotFoundException("Media disappeared during inspection.", path);
        return new MediaSourceFileStamp(info.FullName, info.Length, info.LastWriteTimeUtc.Ticks);
    }

    public bool Matches(string path)
    {
        try
        {
            var now = Capture(path);
            return string.Equals(Path, now.Path, StringComparison.OrdinalIgnoreCase) &&
                Size == now.Size && LastWriteTicks == now.LastWriteTicks;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
