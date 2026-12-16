using System.Text;

namespace CrypticVideo.Services;

/// <summary>Shared editor/worker intermediate container. Fixed 48 kHz stereo
/// or explicitly masked 5.1 float samples, 64-bit frame counts, RIFF for small files and RF64/ds64
/// for large files. No NAudio 32-bit RIFF length or whole-file allocation.</summary>
internal static class Vst3PcmWave
{
    internal const int Rate = 48000, FrameBytes = 8;
    private const int RiffHeaderBytes = 56, Rf64HeaderBytes = 92;
    internal static long Frames(double duration)
    {
        if (!double.IsFinite(duration) || duration < 0)
            throw new ArgumentOutOfRangeException(nameof(duration));
        return checked((long)Math.Round(duration * Rate));
    }

    internal static void CheckFreeSpace(string output, long frames, int channels)
    {
        var required = checked(frames * channels * 4 + 4096);
        var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(output))!);
        if (drive.AvailableFreeSpace < required + 256L * 1024 * 1024)
            throw new IOException("Not enough temporary disk space for continuous audio preparation (256 MiB reserve).");
    }

    internal static long WriteHeader(Stream stream, long frames, int channels = 2)
    {
        if (frames < 0) throw new ArgumentOutOfRangeException(nameof(frames));
        if (channels is not (2 or 6)) throw new ArgumentOutOfRangeException(nameof(channels));
        var frameBytes = channels * 4;
        var bytes = checked(frames * frameBytes);
        var extra = channels == 6 ? 24 : 0;
        var rf64 = bytes > uint.MaxValue - (RiffHeaderBytes + extra - 8);
        var header = (rf64 ? Rf64HeaderBytes : RiffHeaderBytes) + extra;
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        void Tag(string value) => writer.Write(Encoding.ASCII.GetBytes(value));
        Tag(rf64 ? "RF64" : "RIFF");
        writer.Write(rf64 ? uint.MaxValue : (uint)(bytes + header - 8));
        Tag("WAVE");
        if (rf64)
        {
            Tag("ds64"); writer.Write(28u);
            writer.Write(checked((ulong)(bytes + header - 8)));
            writer.Write((ulong)bytes); writer.Write((ulong)frames);
            writer.Write(0u); // no additional large chunks
        }
        Tag("fmt "); writer.Write(channels == 6 ? 40u : 16u);
        writer.Write((ushort)(channels == 6 ? 0xfffe : 3)); // extensible or IEEE float
        writer.Write((ushort)channels); writer.Write((uint)Rate);
        writer.Write((uint)(Rate * frameBytes)); writer.Write((ushort)frameBytes);
        writer.Write((ushort)32);
        if (channels == 6)
        {
            writer.Write((ushort)22); writer.Write((ushort)32); writer.Write(0x3fu);
            writer.Write(new Guid("00000003-0000-0010-8000-00aa00389b71").ToByteArray());
        }
        Tag("fact"); writer.Write(4u);
        writer.Write(frames > uint.MaxValue ? uint.MaxValue : (uint)frames);
        Tag("data"); writer.Write(rf64 ? uint.MaxValue : (uint)bytes);
        writer.Flush();
        return header;
    }

    internal static long ReadHeader(Stream stream, int expectedChannels = 2)
    {
        if (expectedChannels is not (2 or 6)) throw new ArgumentOutOfRangeException(nameof(expectedChannels));
        var frameBytes = expectedChannels * 4;
        using var reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
        string Tag() => Encoding.ASCII.GetString(reader.ReadBytes(4));
        var type = Tag();
        var riffSize = reader.ReadUInt32();
        if (type is not ("RIFF" or "RF64") || Tag() != "WAVE" ||
            (type == "RF64" && riffSize != uint.MaxValue))
            throw new InvalidDataException("Invalid VST3 WAV container.");
        long? largeData = null, largeFrames = null;
        var formatted = false;
        var limit = type == "RIFF" ? checked(8L + riffSize) : stream.Length;
        if (limit > stream.Length) throw new InvalidDataException("Truncated VST3 WAV.");
        for (int chunks = 0; chunks < 1024 && stream.Position + 8 <= limit; chunks++)
        {
            var tag = Tag();
            var size = reader.ReadUInt32();
            var start = stream.Position;
            if (tag == "data")
            {
                var bytes = type == "RF64" && size == uint.MaxValue
                    ? largeData ?? throw new InvalidDataException("Missing RF64 ds64 data size.")
                    : size;
                if (!formatted || bytes < 0 || bytes % frameBytes != 0 ||
                    bytes > limit - start || (largeFrames.HasValue && largeFrames.Value != bytes / frameBytes))
                    throw new InvalidDataException("Invalid VST3 WAV sample data.");
                return bytes / frameBytes;
            }
            if (size > limit - start) throw new InvalidDataException("Truncated VST3 WAV chunk.");
            if (tag == "ds64" && type == "RF64" && size >= 28)
            {
                var total = checked((long)reader.ReadUInt64() + 8);
                largeData = checked((long)reader.ReadUInt64());
                largeFrames = checked((long)reader.ReadUInt64());
                if (total > stream.Length || total < start + size)
                    throw new InvalidDataException("Invalid RF64 container size.");
                limit = total;
            }
            else if (tag == "fmt " && size >= 16)
            {
                var format = reader.ReadUInt16(); var channels = reader.ReadUInt16();
                var rate = reader.ReadUInt32(); var byteRate = reader.ReadUInt32();
                var align = reader.ReadUInt16(); var bits = reader.ReadUInt16();
                var validFormat = format == 3 && expectedChannels == 2;
                if (format == 0xfffe && expectedChannels == 6 && size >= 40)
                    validFormat = reader.ReadUInt16() == 22 && reader.ReadUInt16() == 32 &&
                        reader.ReadUInt32() == 0x3f && new Guid(reader.ReadBytes(16)) ==
                        new Guid("00000003-0000-0010-8000-00aa00389b71");
                formatted = validFormat && channels == expectedChannels && rate == Rate &&
                    byteRate == Rate * frameBytes && align == frameBytes && bits == 32;
            }
            stream.Position = checked(start + size + (size & 1));
        }
        throw new InvalidDataException("Missing VST3 float WAV sample data.");
    }

    internal static void Validate(string path, long expectedFrames, int channels = 2)
    {
        using var stream = File.OpenRead(path);
        if (ReadHeader(stream, channels) != expectedFrames ||
            stream.Length - stream.Position != checked(expectedFrames * channels * 4))
            throw new InvalidDataException("VST3 intermediate sample count differs from its scheduled length.");
    }
}
