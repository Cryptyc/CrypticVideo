using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using HarfBuzzSharp;
using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace CrypticVideo.Services;

/// <summary>Windows Unicode itemization + HarfBuzz shaping + system font
/// fallback. Visual order is independent of the original UTF-16 cluster
/// indices used by word and grapheme animation.</summary>
internal sealed class MotionTextLayout : IDisposable
{
    internal sealed record GlyphRun(SKTypeface Face, ushort[] Glyphs, int[] Clusters, SKPoint[] Points);
    internal sealed record Line(float Width, IReadOnlyList<GlyphRun> Runs);
    internal sealed record LayoutLine(string Text, Line Shaped);
    internal sealed record DirectionalRun(int Start, int End, byte Level, int Item);
    private sealed record FontRun(int Start, int End, byte Level, int Item, SKTypeface Face);
    private readonly SKPaint _paint;
    private readonly SKTypeface _primary;
    private readonly string _family;
    private readonly Dictionary<string, SKTypeface> _fallback = new(StringComparer.Ordinal);
    private readonly Dictionary<SKTypeface, SKShaper> _shapers = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<SKTypeface> _owned = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(string Paragraph, int Start, int End, float Tracking), Line> _lines = new();

    internal MotionTextLayout(SKPaint paint, string family)
    {
        _paint = paint;
        _primary = paint.Typeface ?? SKTypeface.Default;
        _family = family;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScriptItem
    {
        public int Position;
        public ushort Analysis;
        public ushort State;
    }

    [DllImport("usp10.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int ScriptItemize([MarshalAs(UnmanagedType.LPWStr)] string text,
        int chars, int capacity, ref uint control, ref ushort state,
        [Out] ScriptItem[] items, out int count);

    [DllImport("usp10.dll", ExactSpelling = true)]
    private static extern int ScriptLayout(int count, [In] byte[] levels,
        [Out] int[] visualToLogical, [Out] int[] logicalToVisual);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetStringTypeW(uint type, [MarshalAs(UnmanagedType.LPWStr)] string text,
        int length, [Out] ushort[] types);

    // Windows 10/11 includes an unversioned ICU export surface. Use its
    // current UAX #9 implementation for embedding/isolate resolution,
    // retaining Uniscribe script boundaries and a legacy fallback.
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr ubidi_open();
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void ubidi_close(IntPtr bidi);
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void ubidi_setPara(IntPtr bidi, IntPtr text, int length,
        byte paragraphLevel, IntPtr embeddingLevels, ref int error);
    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr ubidi_getLevels(IntPtr bidi, ref int error);

    [DllImport("icu.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void ubidi_setLine(IntPtr paragraph, int start, int limit, IntPtr line, ref int error);

    internal static bool TryResolveIcuLevels(string text, out byte[] levels) =>
        TryResolveIcuLevels(text, 0, text.Length, out levels);

    internal static bool TryResolveIcuLevels(string text, int start, int end, out byte[] levels)
    {
        levels = Array.Empty<byte>();
        if (!OperatingSystem.IsWindows() || start < 0 || end > text.Length || end <= start) return false;
        IntPtr bidi = IntPtr.Zero, line = IntPtr.Zero;
        GCHandle pinned = default;
        try
        {
            bidi = ubidi_open();
            if (bidi == IntPtr.Zero) return false;
            pinned = GCHandle.Alloc(text.ToCharArray(), GCHandleType.Pinned);
            var error = 0;
            // UBIDI_DEFAULT_LTR: use the paragraph's first strong direction.
            ubidi_setPara(bidi, pinned.AddrOfPinnedObject(), text.Length, 0xfe, IntPtr.Zero, ref error);
            if (error > 0) return false;
            if (start != 0 || end != text.Length)
            {
                line = ubidi_open();
                if (line == IntPtr.Zero) return false;
                ubidi_setLine(bidi, start, end, line, ref error);
                if (error > 0) return false;
            }
            var pointer = ubidi_getLevels(line == IntPtr.Zero ? bidi : line, ref error);
            if (error > 0 || pointer == IntPtr.Zero) return false;
            var resolved = new byte[end - start];
            Marshal.Copy(pointer, resolved, 0, resolved.Length);
            if (resolved.Any(l => l > 126)) return false;
            levels = resolved;
            return true;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
        finally
        {
            try
            {
                if (line != IntPtr.Zero) ubidi_close(line);
                if (bidi != IntPtr.Zero) ubidi_close(bidi);
            }
            finally { if (pinned.IsAllocated) pinned.Free(); }
        }
    }

    internal static DirectionalRun[] Itemize(string line)
    {
        if (line.Length == 0) return Array.Empty<DirectionalRun>();
        if (!OperatingSystem.IsWindows())
            return new[] { new DirectionalRun(0, line.Length, 0, 0) };
        var types = new ushort[line.Length];
        byte level = 0;
        if (GetStringTypeW(2, line, line.Length, types))
            foreach (var value in types)
            {
                if (value == 1) break; // C2_LEFTTORIGHT
                if (value == 2) { level = 1; break; } // C2_RIGHTTOLEFT
            }
        uint control = 0;
        ushort state = level;
        var items = new ScriptItem[line.Length + 2];
        var hr = ScriptItemize(line, line.Length, items.Length, ref control, ref state, items, out var count);
        var scripts = hr < 0 || count < 1 || count >= items.Length || items[count].Position != line.Length
            ? new[] { new DirectionalRun(0, line.Length, level, 0) }
            : Enumerable.Range(0, count).Select(i => new DirectionalRun(
                items[i].Position, items[i + 1].Position, (byte)(items[i].State & 31), i)).ToArray();
        if (!TryResolveIcuLevels(line, out var resolved)) return scripts;
        var result = new List<DirectionalRun>();
        foreach (var script in scripts)
        {
            for (var at = script.Start; at < script.End;)
            {
                var first = at++;
                while (at < script.End && resolved[at] == resolved[first]) at++;
                result.Add(new DirectionalRun(first, at, resolved[first], result.Count));
            }
        }
        return result.ToArray();
    }

    internal static int[] VisualOrder(byte[] levels)
    {
        var logical = Enumerable.Range(0, levels.Length).ToArray();
        if (levels.Length < 2) return logical;
        if (OperatingSystem.IsWindows())
        {
            var visual = new int[levels.Length];
            if (ScriptLayout(levels.Length, levels, visual, logical) >= 0)
                return visual;
        }
        // Standard level reversal, also usable for portable model checks.
        logical = Enumerable.Range(0, levels.Length).ToArray();
        var lowestOdd = levels.Where(l => (l & 1) != 0).Select(l => (int)l).DefaultIfEmpty(127).Min();
        for (var level = (int)levels.Max(); level >= lowestOdd; level--)
        {
            for (var i = 0; i < levels.Length;)
            {
                if (levels[logical[i]] < level) { i++; continue; }
                var start = i++;
                while (i < levels.Length && levels[logical[i]] >= level) i++;
                Array.Reverse(logical, start, i - start);
            }
        }
        return logical;
    }

    private static bool NeedsGlyph(Rune rune) => Rune.GetUnicodeCategory(rune) is not
        (UnicodeCategory.Format or UnicodeCategory.Control) &&
        rune.Value is not (0xfe0e or 0xfe0f) && !(rune.Value >= 0xe0100 && rune.Value <= 0xe01ef);

    private SKTypeface FaceFor(string grapheme)
    {
        if (_fallback.TryGetValue(grapheme, out var existing)) return existing;
        var chars = grapheme.EnumerateRunes().Where(NeedsGlyph).Select(r => r.Value).ToArray();
        bool Covers(SKTypeface face)
        {
            using var font = new SKFont(face, _paint.TextSize);
            return chars.All(font.ContainsGlyph);
        }
        if (chars.Length == 0 || Covers(_primary)) return _fallback[grapheme] = _primary;
        SKTypeface? partial = null;
        foreach (var scalar in chars)
        {
            var face = SKFontManager.Default.MatchCharacter(_family, _primary.FontStyle,
                Array.Empty<string>(), scalar);
            if (face is null) continue;
            if (!ReferenceEquals(face, _primary) && !ReferenceEquals(face, SKTypeface.Default))
                _owned.Add(face);
            if (Covers(face)) return _fallback[grapheme] = face;
            partial ??= face;
        }
        return _fallback[grapheme] = partial ?? _primary;
    }

    internal Line Shape(string text, float tracking) =>
        ShapeRange(text, 0, text.Length, tracking, Itemize(text));

    // Resolve a whole paragraph first, not each independently wrapped line.
    // Line breaks then retain the paragraph's embedding levels and item IDs.
    internal LayoutLine[] Wrap(string text, float tracking, float maximumWidth)
    {
        var output = new List<LayoutLine>();
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var paragraph = System.Text.RegularExpressions.Regex.Replace(raw.Trim(), @"\s+", " ");
            var items = Itemize(paragraph);
            Line Measure(int start, int end) => ShapeRange(paragraph, start, end, tracking, items);
            void Add(int start, int end)
            {
                if (output.Count < 12)
                    output.Add(new LayoutLine(paragraph[start..end], Measure(start, end)));
            }
            if (paragraph.Length == 0) { Add(0, 0); continue; }
            var first = 0;
            var last = 0;
            foreach (System.Text.RegularExpressions.Match token in
                System.Text.RegularExpressions.Regex.Matches(paragraph, @"\S+"))
            {
                var begin = token.Index;
                var end = begin + token.Length;
                if (Measure(first, end).Width <= maximumWidth) { last = end; continue; }
                if (last > first) Add(first, last);
                first = begin;
                last = begin;
                if (Measure(begin, end).Width <= maximumWidth) { last = end; continue; }
                var at = begin;
                foreach (var element in MotionCompositionService.Graphemes(token.Value))
                {
                    at += element.Length;
                    if (last > first && Measure(first, at).Width > maximumWidth)
                    { Add(first, last); first = last; }
                    last = at;
                }
            }
            if (last > first) Add(first, last);
            if (output.Count >= 12) break;
        }
        return output.ToArray();
    }

    private Line ShapeRange(string paragraph, int begin, int end, float tracking, DirectionalRun[] items)
    {
        if (_lines.TryGetValue((paragraph, begin, end, tracking), out var cached)) return cached;
        if (begin == end) return new Line(0, Array.Empty<GlyphRun>());
        var text = paragraph[begin..end];
        var directional = items.Where(r => r.Start < end && r.End > begin)
            .Select(r => r with { Start = Math.Max(begin, r.Start) - begin,
                End = Math.Min(end, r.End) - begin }).ToArray();
        // UAX #9 L1 is line-local: retain paragraph embeddings, but let ICU
        // reset line-boundary whitespace/controls before visual ordering.
        if (TryResolveIcuLevels(paragraph, begin, end, out var lineLevels))
        {
            var adjusted = new List<DirectionalRun>();
            foreach (var run in directional)
                for (var pos = run.Start; pos < run.End;)
                {
                    var first = pos++;
                    while (pos < run.End && lineLevels[pos] == lineLevels[first]) pos++;
                    adjusted.Add(new DirectionalRun(first, pos, lineLevels[first], adjusted.Count));
                }
            directional = adjusted.ToArray();
        }
        var runs = new List<FontRun>();
        var item = 0;
        var at = 0;
        foreach (var grapheme in MotionCompositionService.Graphemes(text))
        {
            while (item + 1 < directional.Length && at >= directional[item].End) item++;
            var direction = directional[item];
            var face = FaceFor(grapheme);
            var graphemeEnd = at + grapheme.Length;
            if (runs.Count > 0 && runs[^1].Item == direction.Item &&
                runs[^1].Face.Handle == face.Handle)
                runs[^1] = runs[^1] with { End = graphemeEnd };
            else runs.Add(new FontRun(at, graphemeEnd, direction.Level, direction.Item, face));
            at = graphemeEnd;
        }
        var output = new List<GlyphRun>(runs.Count);
        var advance = 0f;
        var totalClusters = 0;
        foreach (var index in VisualOrder(runs.Select(r => r.Level).ToArray()))
        {
            var run = runs[index];
            if (!_shapers.TryGetValue(run.Face, out var shaper))
                _shapers[run.Face] = shaper = new SKShaper(run.Face);
            using var paint = _paint.Clone();
            paint.Typeface = run.Face;
            using var buffer = new HarfBuzzSharp.Buffer();
            // Supply the whole line as HarfBuzz context while shaping only
            // this font/directional item. Cluster offsets are line-relative.
            buffer.AddUtf16(text, run.Start, run.End - run.Start);
            if (OperatingSystem.IsWindows())
                buffer.Direction = (run.Level & 1) == 0 ? Direction.LeftToRight : Direction.RightToLeft;
            buffer.GuessSegmentProperties();
            var shaped = shaper.Shape(buffer, paint);
            var glyphs = new ushort[shaped.Codepoints.Length];
            var clusters = new int[glyphs.Length];
            var points = new SKPoint[glyphs.Length];
            uint? previous = null;
            var visualCluster = -1;
            for (var j = 0; j < glyphs.Length; j++)
            {
                var cluster = shaped.Clusters[j];
                if (cluster != previous) { visualCluster++; previous = cluster; }
                glyphs[j] = (ushort)shaped.Codepoints[j];
                clusters[j] = (int)cluster;
                points[j] = new SKPoint(advance + shaped.Points[j].X + visualCluster * tracking,
                    shaped.Points[j].Y);
            }
            var count = visualCluster + 1;
            advance += shaped.Width + count * tracking;
            totalClusters += count;
            output.Add(new GlyphRun(run.Face, glyphs, clusters, points));
        }
        var result = new Line(Math.Max(0, advance - (totalClusters > 0 ? tracking : 0)), output);
        // Wrap measures many candidate strings. Bound retained glyph arrays.
        if (_lines.Count >= 256) _lines.Clear();
        return _lines[(paragraph, begin, end, tracking)] = result;
    }

    public void Dispose()
    {
        foreach (var shaper in _shapers.Values) shaper.Dispose();
        foreach (var face in _owned) face.Dispose();
        _shapers.Clear(); _owned.Clear(); _fallback.Clear(); _lines.Clear();
    }
}
