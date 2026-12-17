using System.Text.Json;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Immutable parameter snapshots per chain location. Only parameter
/// values/automation can change live; module, state, bypass, order, routing
/// and FFmpeg input/processing changes require a new graph.</summary>
internal sealed class Vst3LiveControls
{
    private sealed record Topology(string Id, string ModulePath, string ClassId, string StateBase64);
    private sealed record Snapshot(Dictionary<string, Vst3EffectInstance[]> Chains);
    private Snapshot _snapshot;
    private readonly string _identity;
    internal bool Surround { get; }

    private Vst3LiveControls(Snapshot snapshot, string identity, bool surround)
    { _snapshot = snapshot; _identity = identity; Surround = surround; }

    public static string ClipKey(RenderClip clip) => "clip:" + clip.ClipId;
    public static string TrackKey(int index) => "track:" + index;
    public static string NestedPrefix(RenderClip clip) => "nested:" + clip.ClipId + "/";
    public const string MasterKey = "master";
    public static string BusKey(string id) => "bus:" + id;

    public static Vst3LiveControls? TryCreate(RenderSequence sequence, bool surround = false)
    {
        if (!Vst3RealtimePreview.CanStream(sequence)) return null;
        var chains = new Dictionary<string, Vst3EffectInstance[]>(StringComparer.Ordinal);
        bool Add(string key, IReadOnlyList<Vst3EffectInstance>? effects)
        {
            var active = Vst3EffectRules.Active(effects);
            if (active.Count == 0) return true;
            if (!Vst3EffectRules.Valid(active)) return false;
            var snapshot = active.Select(e => e with
            {
                Parameters = e.Parameters?.Select(s => s with { Keys = s.Keys?.ToArray() }).ToArray()
            }).ToArray();
            return chains.TryAdd(key, snapshot);
        }

        var placements = new List<object>();
        bool Visit(RenderSequence current, string scope)
        {
            placements.Add(new { Scope = scope, current.AudioAutomationStart });
            foreach (var clip in TimelinePreviewGraph.ForAudio(current).Clips)
            {
                if (!Add(scope + ClipKey(clip), clip.Vst3Effects)) return false;
                var nested = clip.NestedSequence is { } child && Vst3AudioPreparation.HasEffects(child);
                if (nested || Vst3EffectRules.Active(clip.Vst3Effects).Count > 0)
                    placements.Add(new { Scope = scope, clip.ClipId, clip.TrackIndex,
                        clip.Start, clip.Duration, clip.SourceIn });
                if (nested && !Visit(clip.NestedSequence!, scope + NestedPrefix(clip))) return false;
            }
            if (current.AudioTracks is { } strips)
                for (var i = 0; i < strips.Count; i++)
                    if (!Add(scope + TrackKey(i), strips[i].Vst3Effects)) return false;
            if (current.MasterAudio?.Buses is { } bank)
                foreach (var id in bank.Ids())
                    if (!Add(scope + BusKey(id), bank.Get(id).Vst3Effects)) return false;
            return Add(scope + MasterKey, current.MasterAudio?.Vst3Effects);
        }
        if (!Visit(sequence, "")) return null;
        var topology = chains.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new
        {
            pair.Key,
            Effects = pair.Value.Select(e => new Topology(e.Id, e.ModulePath, e.ClassId, e.StateBase64))
        });
        // Include actual plugin clip ranges/IDs so changing the placement
        // of an otherwise identical plugin does not retain the wrong chain.
        var identity = PlaybackAudioIdentity.Of(sequence, surround) + "\n" + JsonSerializer.Serialize(new
        {
            Topology = topology,
            Placements = placements
        });
        return new Vst3LiveControls(new Snapshot(chains), identity, surround);
    }

    public bool CompatibleWith(Vst3LiveControls other) =>
        string.Equals(_identity, other._identity, StringComparison.Ordinal);

    public void Publish(Vst3LiveControls other)
    {
        if (!CompatibleWith(other)) throw new InvalidOperationException("VST3 topology changed.");
        var previous = Volatile.Read(ref _snapshot).Chains;
        var next = Volatile.Read(ref other._snapshot).Chains;
        var merged = new Dictionary<string, Vst3EffectInstance[]>(StringComparer.Ordinal);
        foreach (var pair in next)
        {
            var old = previous[pair.Key];
            // Retain identical arrays: unrelated chain workers do not
            // serialize or send parameters when only one effect changes.
            merged.Add(pair.Key, Vst3StreamingProtocol.SameChainParameters(old, pair.Value)
                ? old : pair.Value);
        }
        Volatile.Write(ref _snapshot, new Snapshot(merged));
    }

    public Vst3EffectInstance[]? Chain(string key) =>
        Volatile.Read(ref _snapshot).Chains.GetValueOrDefault(key);
}
