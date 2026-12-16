using System.Buffers.Binary;
using SkiaSharp;

namespace CrypticVideo.Services;

// Optional private PNG ancillary chunk. The PNG pixels remain the portable
// software reference; the native source loader consumes only bounded paths
// from the SAME leased file, never a mutable external sidecar or font file.
internal sealed class MotionVectorRecipe
{
    internal const int MaxBytes = 2 * 1024 * 1024;
    private const int MaxVerbs = 65536;
    private const int MaxDraws = 256;
    private readonly int _width, _height;
    private readonly List<byte[]> _draws = new();
    private int _verbs, _bytes;
    private bool _rejected;
    internal MotionVectorRecipe(int width, int height) { _width = width; _height = height; }
    internal void Reject() { _rejected = true; _draws.Clear(); }

    internal void Add(SKPath path, SKPaint paint, SKMatrix transform, float blur = 0)
    {
        if (_rejected || paint.Color.Alpha == 0 || path.IsEmpty) return;
        if (_draws.Count >= MaxDraws || !float.IsFinite(blur) || blur is < 0 or > 24)
        { Reject(); return; }
        try
        {
            using var filled = paint.Style == SKPaintStyle.Fill ? new SKPath(path) : paint.GetFillPath(path);
            if (filled is null) { Reject(); return; }
            if (filled.IsEmpty) return;
            if (filled.FillType is not (SKPathFillType.Winding or SKPathFillType.EvenOdd))
            { Reject(); return; }
            filled.Transform(transform);
            using var bytes = new MemoryStream();
            using var writer = new BinaryWriter(bytes);
            var c = paint.Color;
            writer.Write(((uint)c.Alpha << 24) | ((uint)c.Red << 16) | ((uint)c.Green << 8) | c.Blue);
            writer.Write(blur);
            writer.Write(filled.FillType == SKPathFillType.EvenOdd ? 1u : 0u);
            writer.Write(0u); // patched verb count
            var count = 0;
            bool Write(byte kind, params SKPoint[] points)
            {
                if (++count + _verbs > MaxVerbs || points.Any(p => !float.IsFinite(p.X) ||
                    !float.IsFinite(p.Y) || Math.Abs(p.X) > 100000 || Math.Abs(p.Y) > 100000))
                    return false;
                writer.Write(kind);
                foreach (var point in points) { writer.Write(point.X); writer.Write(point.Y); }
                return bytes.Length + _bytes < MaxBytes - 16;
            }
            using var iterator = filled.CreateRawIterator();
            var pts = new SKPoint[4];
            while (true)
            {
                var verb = iterator.Next(pts);
                if (verb == SKPathVerb.Done) break;
                bool valid;
                switch (verb)
                {
                    case SKPathVerb.Move: valid = Write(0, pts[0]); break;
                    case SKPathVerb.Line: valid = Write(1, pts[1]); break;
                    case SKPathVerb.Quad: valid = Write(2, pts[1], pts[2]); break;
                    case SKPathVerb.Cubic: valid = Write(3, pts[1], pts[2], pts[3]); break;
                    case SKPathVerb.Close: valid = Write(4); break;
                    case SKPathVerb.Conic:
                        var quads = SKPath.ConvertConicToQuads(pts[0], pts[1], pts[2], iterator.ConicWeight(), 3);
                        valid = quads.Length >= 3;
                        for (var i = 1; valid && i + 1 < quads.Length; i += 2)
                            valid = Write(2, quads[i], quads[i + 1]);
                        break;
                    default: valid = false; break;
                }
                if (!valid) { Reject(); return; }
            }
            if (count == 0) return;
            bytes.Position = 12;
            writer.Write((uint)count);
            writer.Flush();
            var draw = bytes.ToArray();
            _draws.Add(draw);
            _verbs += count;
            _bytes += draw.Length;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or NotSupportedException)
        { Reject(); }
    }

    // Called on the private temp file before atomic cache publication. No
    // bytes are written on rejection, so the ordinary Skia PNG is preserved.
    internal bool WritePng(Stream stream, byte[] png)
    {
        if (_rejected || _draws.Count == 0 || png.Length < 33 ||
            !png.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
            _width is < 2 or > 8192 || _height is < 2 or > 8192) return false;
        using var payload = new MemoryStream();
        using (var writer = new BinaryWriter(payload, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(0x31475643u); // CVG1
            writer.Write((uint)_width);
            writer.Write((uint)_height);
            writer.Write((uint)_draws.Count);
            foreach (var draw in _draws) writer.Write(draw);
        }
        var data = payload.ToArray();
        if (data.Length > MaxBytes) return false;
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
        stream.Write(png.AsSpan(0, 33));
        stream.Write(length);
        stream.Write("cvGr"u8);
        stream.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(length, Crc("cvGr"u8, data));
        stream.Write(length);
        stream.Write(png.AsSpan(33));
        return true;
    }

    private static uint Crc(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        var crc = 0xffffffffu;
        foreach (var b in type) crc = Step(crc, b);
        foreach (var b in data) crc = Step(crc, b);
        return ~crc;
        static uint Step(uint crc, byte b)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0u);
            return crc;
        }
    }
}
