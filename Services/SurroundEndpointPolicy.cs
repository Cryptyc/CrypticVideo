using NAudio.Wave;

namespace CrypticVideo.Services;

/// <summary>NAudio 2.2.1 WaveFormatExtensible has no public channel-mask
/// accessor. Read its documented WAVEFORMATEXTENSIBLE serialization,
/// which starts with the 4-byte fmt chunk length. Reject unknown masks.</summary>
internal static class SurroundEndpointPolicy
{
    internal const int Back51 = 0x3f;
    internal static bool SupportsDiscrete51(WaveFormat format)
    {
        if (format.Channels != 6 || format is not WaveFormatExtensible extensible)
            return false;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        extensible.Serialize(writer);
        writer.Flush();
        var bytes = stream.ToArray();
        return bytes.Length >= 28 &&
            System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(24, 4)) == Back51;
    }
}
