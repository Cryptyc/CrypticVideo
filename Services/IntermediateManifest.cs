using System.Security.Cryptography;
using System.Text.Json;

namespace CrypticVideo.Services;

internal sealed record IntermediateManifest(string Key, int Frames, string Rate,
    int Width, int Height, string Codec, long Bytes, string Hash)
{
    internal static string PathFor(string media) => media + ".manifest.json";
    private static string Digest(string path, CancellationToken token)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        int n;
        while ((n = stream.Read(buffer, 0, buffer.Length)) != 0)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, n);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static IntermediateManifest Create(BackgroundPreviewCache.Segment segment,
        string media, string codec, CancellationToken token) =>
        new(segment.Key, segment.FrameCount, segment.Rate.Ffmpeg, segment.Width, segment.Height,
            codec, new FileInfo(media).Length, Digest(media, token));

    internal bool Matches(BackgroundPreviewCache.Segment segment, string media, CancellationToken token) =>
        Key == segment.Key && Frames == segment.FrameCount && Rate == segment.Rate.Ffmpeg &&
        Width == segment.Width && Height == segment.Height &&
        (segment.HdrNativeInspection ? Codec is "hevc-main10" or "hevc-main10-software" : segment.NativePlayback ? Codec == "h264" : Codec is "ffv1" or "png") &&
        Bytes > 1024 && Bytes == new FileInfo(media).Length &&
        Hash == Digest(media, token);

    internal static bool Verify(BackgroundPreviewCache.Segment segment, CancellationToken token)
    {
        try
        {
            var path = PathFor(segment.FilePath);
            if (!File.Exists(segment.FilePath) || !File.Exists(path) || new FileInfo(path).Length > 16384)
                return false;
            var manifest = JsonSerializer.Deserialize<IntermediateManifest>(File.ReadAllText(path));
            return manifest?.Matches(segment, segment.FilePath, token) == true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { return false; }
    }

    internal void Write(string path) => File.WriteAllText(path, JsonSerializer.Serialize(this));
}
