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

    private Vst3LiveControls(Snapshot snapshot, string identity)
    { _snapshot = snapshot; _identity = identity; }

    public static string ClipKey(RenderClip clip) => "clip:" + clip.ClipId;
    public static string TrackKey(int index) => "track:" + index;
    public const string MasterKey = "master";

    public static Vst3LiveControls? TryCreate(RenderSequence sequence)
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

        foreach (var clip in TimelinePreviewGraph.ForAudio(sequence).Clips)
            if (!Add(ClipKey(clip), clip.Vst3Effects)) return null;
        if (sequence.AudioTracks is { } strips)
            for (var i = 0; i < strips.Count; i++)
                if (!Add(TrackKey(i), strips[i].Vst3Effects)) return null;
        if (!Add(MasterKey, sequence.MasterAudio?.Vst3Effects)) return null;
        var topology = chains.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new
        {
            pair.Key,
            Effects = pair.Value.Select(e => new Topology(e.Id, e.ModulePath, e.ClassId, e.StateBase64))
        });
        // Include actual plugin clip ranges/IDs so changing the placement
        // of an otherwise identical plugin does not retain the wrong chain.
        var identity = PlaybackAudioIdentity.Of(sequence) + "\n" + JsonSerializer.Serialize(new
        {
            sequence.AudioAutomationStart,
            Topology = topology,
            Clips = TimelinePreviewGraph.ForAudio(sequence).Clips.Where(c => c.Vst3Effects?.Any(e => e.Active) == true)
                .Select(c => new { c.ClipId, c.TrackIndex, c.Start, c.Duration })
        });
        return new Vst3LiveControls(new Snapshot(chains), identity);
    }

    public bool CompatibleWith(Vst3LiveControls other) =>
        string.Equals(_identity, other._identity, StringComparison.Ordinal);

    public void Publish(Vst3LiveControls other)
    {
        if (!CompatibleWith(other)) throw new InvalidOperationException("VST3 topology changed.");
        Volatile.Write(ref _snapshot, Volatile.Read(ref other._snapshot));
    }

    public Vst3EffectInstance[]? Chain(string key) =>
        Volatile.Read(ref _snapshot).Chains.GetValueOrDefault(key);
}
