using System.Text;

namespace CrypticVideo.Services;

/// <summary>Shared editor/worker intermediate container. Fixed 48 kHz stereo
/// float samples, 64-bit frame counts, RIFF for small files and RF64/ds64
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

    internal static long WriteHeader(Stream stream, long frames)
    {
        if (frames < 0) throw new ArgumentOutOfRangeException(nameof(frames));
        var bytes = checked(frames * FrameBytes);
        var rf64 = bytes > uint.MaxValue - (RiffHeaderBytes - 8);
        var header = rf64 ? Rf64HeaderBytes : RiffHeaderBytes;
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
        Tag("fmt "); writer.Write(16u);
        writer.Write((ushort)3); // IEEE float
        writer.Write((ushort)2); writer.Write((uint)Rate);
        writer.Write((uint)(Rate * FrameBytes)); writer.Write((ushort)FrameBytes);
        writer.Write((ushort)32);
        Tag("fact"); writer.Write(4u);
        writer.Write(frames > uint.MaxValue ? uint.MaxValue : (uint)frames);
        Tag("data"); writer.Write(rf64 ? uint.MaxValue : (uint)bytes);
        writer.Flush();
        return header;
    }

    internal static long ReadHeader(Stream stream)
    {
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
                if (!formatted || bytes < 0 || bytes % FrameBytes != 0 ||
                    bytes > limit - start || (largeFrames.HasValue && largeFrames.Value != bytes / FrameBytes))
                    throw new InvalidDataException("Invalid VST3 WAV sample data.");
                return bytes / FrameBytes;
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
                formatted = format == 3 && channels == 2 && rate == Rate &&
                    byteRate == Rate * FrameBytes && align == FrameBytes && bits == 32;
            }
            stream.Position = checked(start + size + (size & 1));
        }
        throw new InvalidDataException("Missing VST3 float WAV sample data.");
    }

    internal static void Validate(string path, long expectedFrames)
    {
        using var stream = File.OpenRead(path);
        if (ReadHeader(stream) != expectedFrames ||
            stream.Length - stream.Position != checked(expectedFrames * FrameBytes))
            throw new InvalidDataException("VST3 intermediate sample count differs from its scheduled length.");
    }
}
