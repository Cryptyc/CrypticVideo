using System.Runtime.CompilerServices;
using System.Text.Json;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

// Mutable lists and nested arrays are compared against detached copies.
// Reference identity alone is never evidence that a clip is unchanged.
internal sealed class TimelinePayloadCache
{
    private static readonly ConditionalWeakTable<TimelineClip, TimelinePayloadCache> Cache = new();
    internal static readonly string DefaultRemapJson = JsonSerializer.Serialize(new ClipTimeRemap());
    public static TimelinePayloadCache Of(TimelineClip clip) => Cache.GetValue(clip, _ => new());

    private sealed class Payload<T>
    {
        private T _copy = default!;
        private string? _json;
        public string Empty() { _copy = default!; _json = null; return "[]"; }
        public string Capture(T value, Func<T,T,bool> equal, Func<T,T> copy,
            JsonSerializerOptions? options=null)
        {
            if (_json is not null && equal(value, _copy)) return _json;
            var json = JsonSerializer.Serialize(value,options);
            _copy = copy(value);
            _json = json;
            return json;
        }
    }

    private readonly Payload<ClipKeyframe[]> _keys = new();
    private readonly Payload<CaptionWordTiming[]> _captions = new();
    private readonly Payload<StackEffect[]> _effects = new();
    private readonly Payload<ClipMask[]> _masks = new();
    private readonly Payload<Vst3EffectInstance[]> _vst = new();
    private readonly Payload<ClipTimeRemap> _remap = new();
    private readonly Payload<DialogueCleanupSettings> _cleanup = new();
    private TitleGraphic? _title;
    public TitleGraphic? Title(TimelineClip c)
    {
        var current = c.Title;
        if (current is null) { _title=null; return null; }
        if (_title is not null && (current with { Shapes=null }) == (_title with { Shapes=null }) &&
            Same(current.Shapes,_title.Shapes)) return _title;
        _title = current with { Shapes = current.Shapes is null ? null :
            Array.AsReadOnly(current.Shapes.ToArray()) };
        return _title;
    }
    public void SeedTitle(TitleGraphic? title) => _title = title;

    private static bool Same<T>(IEnumerable<T>? a, IEnumerable<T>? b) =>
        a is null ? b is null : b is not null && a.SequenceEqual(b);
    private static bool Same<T>(IEnumerable<T>? a, IEnumerable<T>? b, Func<T,T,bool> equal) =>
        a is null ? b is null : b is not null &&
            a.Count() == b.Count() && a.Zip(b).All(p => equal(p.First, p.Second));

    public string Keys(TimelineClip c) => c.Keyframes.Count == 0 ? _keys.Empty() :
        _keys.Capture(c.Keyframes.OrderBy(k => k.Property).ThenBy(k => k.Time).ToArray(),
            (a,b) => Same(a,b), a => a);
    public string Captions(TimelineClip c) => c.CaptionWords.Count == 0 ? _captions.Empty() :
        _captions.Capture(c.CaptionWords.ToArray(), (a,b) => Same(a,b), a => a);
    public string Effects(TimelineClip c) => c.EffectStack.Count == 0 ? _effects.Empty() :
        _effects.Capture(c.EffectStack.ToArray(), (a,b) => Same(a,b, (x,y) =>
            (x with { AmountKeys = null, Parameter1Keys=null, Parameter2Keys=null }) ==
            (y with { AmountKeys = null, Parameter1Keys=null, Parameter2Keys=null }) &&
            Same(x.AmountKeys,y.AmountKeys) && Same(x.Parameter1Keys,y.Parameter1Keys) &&
            Same(x.Parameter2Keys,y.Parameter2Keys)),
            a => a.Select(StackEffectAutomation.Detach).ToArray());
    public string Masks(TimelineClip c) => c.Masks.Count == 0 ? _masks.Empty() :
        _masks.Capture(c.Masks.ToArray(), (a,b) => Same(a,b, (x,y) =>
            (x with { Track = null, PolygonVertices = null, PolygonKeys = null,PolygonRingCounts=null }) ==
            (y with { Track = null, PolygonVertices = null, PolygonKeys = null,PolygonRingCounts=null }) &&
            Same(x.Track,y.Track) && Same(x.PolygonVertices,y.PolygonVertices) &&
            Same(x.PolygonRingCounts,y.PolygonRingCounts) &&
            Same(x.PolygonKeys,y.PolygonKeys, (p,q) => p.Time == q.Time &&
                p.Generated==q.Generated && p.PinTransform==q.PinTransform && Same(p.Vertices,q.Vertices))),
            a => a.Select(x => x.DeepCopy()).ToArray(),CompactProjectMaskConverter.DocumentOptions);
    public string Remap(TimelineClip c) => _remap.Capture(c.TimeRemap,
        (x,y) => (x with { Points = null }) == (y with { Points = null }) && Same(x.Points,y.Points),
        x => x with { Points = x.Points?.ToArray() });
    public string Cleanup(TimelineClip c) => _cleanup.Capture(c.DialogueCleanup,
        (x,y) => (x with { NoiseBands = null }) == (y with { NoiseBands = null }) &&
            Same(x.NoiseBands,y.NoiseBands), x => x.DeepCopy());
    public string Vst(TimelineClip c) => c.Vst3Effects.Count == 0 ? _vst.Empty() :
        _vst.Capture(c.Vst3Effects.ToArray(), (a,b) => Same(a,b, (x,y) =>
            (x with { Parameters = null }) == (y with { Parameters = null }) &&
            Same(x.Parameters,y.Parameters,(p,q) => (p with { Keys = null }) == (q with { Keys = null }) &&
                Same(p.Keys,q.Keys))),
            a => a.Select(x => x with { Parameters = x.Parameters?.Select(p =>
                p with { Keys = p.Keys?.ToArray() }).ToArray() }).ToArray());
}

internal static class EditHistoryOrder
{
    private static long _next;
    public static long Next() => Interlocked.Increment(ref _next);
    public static bool Prefer(long candidate, long current, bool redo) =>
        candidate > 0 && (current == 0 || (redo ? candidate < current : candidate > current));
}

/// <summary>Bound by estimated retained bytes and entry count, not only count.
/// Charging shared payloads again is conservative. Eviction always removes
/// the far end of a stack so a replay never silently skips a middle edit.</summary>
internal sealed class BoundedEditStack<T> where T : class
{
    internal const long DefaultBudget = 64L * 1024 * 1024;
    private readonly long _budget;
    private readonly List<(T State,long Order,long Bytes)> _items = new();
    public BoundedEditStack(long budget = DefaultBudget) => _budget = budget;
    public int Count => _items.Count;
    public long Bytes { get; private set; }
    private long _eviction;
    public long TakeEviction() { var order=_eviction; _eviction=0; return order; }
    public void EvictPrefix(int n)
    {
        if (n<=0) return;
        _eviction=_items[n-1].Order;
        RemovePrefix(n);
    }
    public void DiscardBeyond(bool redo,long order)
    {
        if (order==0) return;
        var count=0;
        while (count<Count && (redo ? _items[count].Order>=order : _items[count].Order<=order)) count++;
        if (count>0) RemovePrefix(count);
    }
    public T? Peek => Count == 0 ? null : _items[^1].State;
    public long Order => Count == 0 ? 0 : _items[^1].Order;
    public long OldestOrder => Count == 0 ? 0 : _items[0].Order;
    public T At(int i) => _items[i].State;
    public void Push(T state,long order,long bytes)
    {
        _items.Add((state,order,Math.Max(1,bytes)));
        Bytes += Math.Max(1,bytes);
        while (Count > 100 || Bytes > _budget) EvictPrefix(1);
    }
    public void Pop() { Bytes -= _items[^1].Bytes; _items.RemoveAt(Count-1); }
    public void RemovePrefix(int n)
    {
        for (var i=0;i<n;i++) Bytes -= _items[i].Bytes;
        _items.RemoveRange(0,n);
    }
    public int RemoveWhere(Func<T,bool> predicate)
    {
        var removed = 0;
        for (var i=Count-1;i>=0;i--)
            if (predicate(_items[i].State)) { Bytes -= _items[i].Bytes; _items.RemoveAt(i); removed++; }
        return removed;
    }
    public void Clear() { _items.Clear(); Bytes=0; _eviction=0; }
}
