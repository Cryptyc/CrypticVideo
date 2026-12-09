using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Share equal detached snapshot values by unique clip identity.
/// No process-global cache holds old projects or native resources.</summary>
internal static class RenderSnapshotReuse
{
    internal static string[] Keys(RenderSequence sequence)
    {
        var counts = sequence.Clips.Where(c => !string.IsNullOrEmpty(c.ClipId))
            .GroupBy(c => c.ClipId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        return sequence.Clips.Select((c, i) =>
            !string.IsNullOrEmpty(c.ClipId) && counts[c.ClipId] == 1
                ? "id-" + Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(c.ClipId))
                : "c" + i).ToArray();
    }

    private static bool Same<T>(IReadOnlyList<T>? a, IReadOnlyList<T>? b) =>
        a is null ? b is null : b is not null && a.SequenceEqual(b);

    private static bool Same<T>(IReadOnlyList<T>? a, IReadOnlyList<T>? b,
        Func<T,T,bool> equal)
    {
        if (a is null || b is null) return a is null && b is null;
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (!equal(a[i], b[i])) return false;
        return true;
    }

    private static bool StackEqual(StackEffect a, StackEffect b) =>
        (a with { AmountKeys = null, Parameter1Keys=null, Parameter2Keys=null }) ==
        (b with { AmountKeys = null, Parameter1Keys=null, Parameter2Keys=null }) &&
        Same(a.AmountKeys,b.AmountKeys) && Same(a.Parameter1Keys,b.Parameter1Keys) && Same(a.Parameter2Keys,b.Parameter2Keys);

    private static bool MaskEqual(ClipMask a, ClipMask b) =>
        (a with { Track = null, PolygonVertices = null, PolygonKeys = null, PolygonRingCounts = null }) ==
        (b with { Track = null, PolygonVertices = null, PolygonKeys = null, PolygonRingCounts = null }) &&
        Same(a.Track, b.Track) && Same(a.PolygonVertices, b.PolygonVertices) &&
        Same(a.PolygonRingCounts,b.PolygonRingCounts) &&
        Same(a.PolygonKeys, b.PolygonKeys, (x,y) =>
            x.Time == y.Time && x.Generated == y.Generated && x.PinTransform == y.PinTransform &&
            Same(x.Vertices, y.Vertices));

    private static bool VstEqual(Vst3EffectInstance a, Vst3EffectInstance b) =>
        (a with { Parameters = null }) == (b with { Parameters = null }) &&
        Same(a.Parameters, b.Parameters, (x,y) =>
            (x with { Keys = null }) == (y with { Keys = null }) && Same(x.Keys,y.Keys));

    internal static bool TrackEqual(AudioTrackSettings? a, AudioTrackSettings? b) =>
        a is null ? b is null : b is not null &&
        (a with { GainAutomation = null, PanAutomation = null, Vst3Effects = null, Routing = null }) ==
        (b with { GainAutomation = null, PanAutomation = null, Vst3Effects = null, Routing = null }) &&
        RouteEqual(a.Routing, b.Routing) &&
        Same(a.GainAutomation,b.GainAutomation) && Same(a.PanAutomation,b.PanAutomation) &&
        Same(a.Vst3Effects,b.Vst3Effects,VstEqual);

    private static bool RouteEqual(TrackAudioRouting? a, TrackAudioRouting? b) =>
        a is null ? b is null : b is not null &&
        (a with { AdditionalSends = null }) == (b with { AdditionalSends = null }) &&
        Same(a.AdditionalSends, b.AdditionalSends);

    private static bool BusEqual(MixerBusSettings a, MixerBusSettings b) =>
        (a with { Vst3Effects = null }) == (b with { Vst3Effects = null }) &&
        Same(a.Vst3Effects, b.Vst3Effects, VstEqual);

    private static bool BankEqual(MixerBusBank? a, MixerBusBank? b) =>
        a is null ? b is null : b is not null && a.Ids().SequenceEqual(b.Ids()) &&
        a.Ids().All(id => a.Name(id) == b.Name(id) && BusEqual(a.Get(id), b.Get(id)));

    private static bool MasterEqual(MasterAudioSettings? a, MasterAudioSettings? b) =>
        a is null ? b is null : b is not null &&
        (a with { Vst3Effects = null, Buses = null }) == (b with { Vst3Effects = null, Buses = null }) &&
        BankEqual(a.Buses, b.Buses) && Same(a.Vst3Effects,b.Vst3Effects,VstEqual);

    // Capture detaches nested collection payloads before sharing them with
    // a later snapshot. Record equality alone cannot prove array contents.
    internal static IReadOnlyList<StackEffect>? DetachStack(IReadOnlyList<StackEffect>? stack) =>
        stack?.Select(StackEffectAutomation.Detach).ToArray();

    internal static IReadOnlyList<Vst3EffectInstance>? DetachVst(IReadOnlyList<Vst3EffectInstance>? chain) =>
        chain?.Select(x => x with { Parameters = x.Parameters?.Select(p =>
            p with { Keys = p.Keys?.ToArray() }).ToArray() }).ToArray();

    internal static AudioTrackSettings DetachTrack(AudioTrackSettings track) => track with
    {
        GainAutomation = track.GainAutomation?.ToArray(),
        PanAutomation = track.PanAutomation?.ToArray(),
        Routing = track.Routing is { } route ? route with { AdditionalSends = route.AdditionalSends?.ToArray() } : null,
        Vst3Effects = DetachVst(track.Vst3Effects)
    };

    internal static MasterAudioSettings DetachMaster(MasterAudioSettings master) =>
        master with { Vst3Effects = DetachVst(master.Vst3Effects),
            Buses = master.Buses?.Transform(b => b with { Vst3Effects = DetachVst(b.Vst3Effects) }) };

    private static bool EffectsEqual(ClipEffects a, ClipEffects b) =>
        (a with { EffectStack = null, Masks = null, DialogueCleanup = null }) ==
        (b with { EffectStack = null, Masks = null, DialogueCleanup = null }) &&
        Same(a.EffectStack, b.EffectStack, StackEqual) && Same(a.Masks, b.Masks, MaskEqual) &&
        (a.DialogueCleanup is null ? b.DialogueCleanup is null :
            b.DialogueCleanup is not null &&
            (a.DialogueCleanup with { NoiseBands = null }) ==
            (b.DialogueCleanup with { NoiseBands = null }) &&
            Same(a.DialogueCleanup.NoiseBands, b.DialogueCleanup.NoiseBands));

    private static bool RemapEqual(ClipTimeRemap? a, ClipTimeRemap? b) =>
        a is null ? b is null : b is not null &&
        (a with { Points = null }) == (b with { Points = null }) &&
        Same(a.Points, b.Points);

    private static bool ClipEqual(RenderClip a, RenderClip b) =>
        ReferenceEquals(a.NestedSequence, b.NestedSequence) &&
        (a with { Effects = b.Effects, Keyframes = b.Keyframes, Remap = b.Remap,
            Vst3Effects = b.Vst3Effects, SoftwareEffectStack = b.SoftwareEffectStack,
            SourceEffects = b.SourceEffects, NestedSequence = b.NestedSequence }) == b &&
        EffectsEqual(a.Effects, b.Effects) && Same(a.Keyframes, b.Keyframes) &&
        RemapEqual(a.Remap, b.Remap) && Same(a.Vst3Effects, b.Vst3Effects, VstEqual) &&
        Same(a.SoftwareEffectStack, b.SoftwareEffectStack, StackEqual) &&
        Same(a.SourceEffects, b.SourceEffects, StackEqual);

    // Execution equivalence is deliberately separate from payload sharing:
    // the current graph always retains the fresh complete clip record.
    // Non-effect fields (source, timing, remap, colour, transitions etc.)
    // remain conservative until their full backend dependencies are split.
    private static RenderClip StageClip(RenderStage stage, RenderClip clip)
    {
        if (stage == RenderStage.VideoAdjustment) return clip;
        var fx = clip.Effects;
        var effects = stage switch
        {
            RenderStage.VideoEffects => new ClipEffects(EffectPreset: fx.EffectPreset,
                Grade: fx.Grade, EffectStack: fx.EffectStack,
                Masks: fx.Masks?.Where(m => m.Application == MaskApplication.Effects).ToArray()),
            RenderStage.VideoKey => new ClipEffects(Key: fx.Key),
            RenderStage.VideoMask => new ClipEffects(
                Masks: fx.Masks?.Where(m => m.Application == MaskApplication.Clip).ToArray()),
            RenderStage.VideoTransform or RenderStage.VideoComposite =>
                new ClipEffects(RotationDegrees: fx.RotationDegrees, Zoom: fx.Zoom,
                    PositionX: fx.PositionX, PositionY: fx.PositionY, Opacity: fx.Opacity,
                     Masks: fx.Masks?.Where(m=>m.Application==MaskApplication.CornerPin).ToArray()),
            RenderStage.AudioEffects => new ClipEffects(VolumeDb: fx.VolumeDb,
                EffectStack: fx.EffectStack?.Where(e => StackEffectRules.IsAudio(e.Kind)).ToArray(),
                DialogueCleanup: fx.DialogueCleanup),
            _ => new ClipEffects()
        };
        return clip with
        {
            Effects = effects,
            Keyframes = stage switch
            {
                RenderStage.VideoTransform or RenderStage.VideoComposite => clip.Keyframes
                    .Where(k => k.Property != ClipKeyframeProperty.VolumeDb).ToArray(),
                RenderStage.AudioEffects => clip.Keyframes
                    .Where(k => k.Property == ClipKeyframeProperty.VolumeDb).ToArray(),
                _ => Array.Empty<ClipKeyframe>()
            },
            SoftwareEffectStack = stage == RenderStage.VideoEffects ? clip.SoftwareEffectStack : null,
            Vst3Effects = stage == RenderStage.AudioEffects ? clip.Vst3Effects : null
        };
    }

    internal static bool SameStage(RenderStage stage, RenderClip a, RenderClip b) =>
        ReferenceEquals(a,b) || ClipEqual(StageClip(stage,a), StageClip(stage,b));

    internal static bool SameSequenceMetadata(RenderSequence a, RenderSequence b) =>
        (a with { Clips = b.Clips, Tracks = b.Tracks, AudioTracks = b.AudioTracks,
            MasterAudio = b.MasterAudio }) == b &&
        Same(a.Tracks, b.Tracks) && Same(a.AudioTracks, b.AudioTracks, TrackEqual) &&
        MasterEqual(a.MasterAudio,b.MasterAudio);

    internal static RenderSequence Share(RenderSequence before, RenderSequence after, int depth = 0)
    {
        if (depth > 32) throw new InvalidOperationException("Nested render graph exceeds depth limit.");
        if (ReferenceEquals(before, after)) return before;
        var keys = Keys(before);
        var old = before.Clips.Select((clip, i) => (clip, key: keys[i]))
            .Where(x => x.key.StartsWith("id-", StringComparison.Ordinal))
            .ToDictionary(x => x.key, x => x.clip, StringComparer.Ordinal);
        var nextKeys = Keys(after);
        var clips = after.Clips.Select((clip, i) =>
        {
            if (!old.TryGetValue(nextKeys[i], out var prior)) return clip;
            if (prior.NestedSequence is { } child && clip.NestedSequence is { } next)
                clip = clip with { NestedSequence = Share(child, next, depth + 1) };
            return ClipEqual(prior, clip) ? prior : clip;
        }).ToArray();
        if (SameSequenceMetadata(before, after) && clips.Length == before.Clips.Count &&
            !clips.Where((c, i) => !ReferenceEquals(c, before.Clips[i])).Any())
            return before;
        return after with { Clips = Array.AsReadOnly(clips) };
    }
}

/// <summary>Topological dirty propagation, independent of node object reuse.
/// A reused instruction can still require execution if its upstream changed.
/// Removed nodes are reported separately for resource owners.</summary>
internal sealed record RenderGraphDelta(
    int ReusedNodes, IReadOnlyList<string> DirtyNodes, IReadOnlyList<string> RemovedNodes)
{
    internal static bool SamePayload(RenderOperation a, RenderOperation b) => (a, b) switch
    {
        (RenderSourceOperation x, RenderSourceOperation y) =>
            ReferenceEquals(x.Clip, y.Clip) && x.PhysicalInput == y.PhysicalInput && x.Nested == y.Nested,
        (RenderClipOperation x, RenderClipOperation y) => ReferenceEquals(x.Clip, y.Clip),
        (RenderCompositeOperation x, RenderCompositeOperation y) =>
            ReferenceEquals(x.Clip, y.Clip) && x.Track == y.Track,
        (RenderAdjustmentOperation x, RenderAdjustmentOperation y) =>
            ReferenceEquals(x.Clip, y.Clip) && x.Track == y.Track,
        (RenderSequenceOperation x, RenderSequenceOperation y) => ReferenceEquals(x.Sequence, y.Sequence),
        (RenderTrackOperation x, RenderTrackOperation y) => x.TrackIndex == y.TrackIndex &&
            x.VideoTrack == y.VideoTrack && RenderSnapshotReuse.TrackEqual(x.AudioTrack,y.AudioTrack),
        (RenderOutputOperation x, RenderOutputOperation y) => x == y,
        _ => false
    };

    private static bool SameStagePayload(RenderGraphNode a, RenderGraphNode b) =>
        (a.Operation, b.Operation) switch
        {
            (RenderSourceOperation x, RenderSourceOperation y) =>
                x.PhysicalInput == y.PhysicalInput && x.Nested == y.Nested &&
                RenderSnapshotReuse.SameStage(a.Stage,x.Clip,y.Clip),
            (RenderClipOperation x, RenderClipOperation y) =>
                RenderSnapshotReuse.SameStage(a.Stage,x.Clip,y.Clip),
            (RenderCompositeOperation x, RenderCompositeOperation y) =>
                x.Track == y.Track && RenderSnapshotReuse.SameStage(a.Stage,x.Clip,y.Clip),
            _ => false
        };

    private static bool SameLocal(RenderGraphNode a, RenderGraphNode b) =>
        a.Stage == b.Stage && a.Format == b.Format && a.Context == b.Context &&
        a.Inputs.SequenceEqual(b.Inputs) &&
        (SamePayload(a.Operation, b.Operation) || SameStagePayload(a,b) ||
            ((a.Stage is RenderStage.VideoCanvas or RenderStage.AudioSilence or RenderStage.AudioMasterMix) &&
                a.Operation is RenderSequenceOperation x && b.Operation is RenderSequenceOperation y &&
                RenderSnapshotReuse.SameSequenceMetadata(x.Sequence, y.Sequence)));

    internal static RenderGraphDelta Cold(IReadOnlyList<RenderGraphNode> nodes) =>
        new(0, Array.AsReadOnly(nodes.Select(n => n.Id).ToArray()), Array.Empty<string>());

    internal static RenderGraphDelta Between(RenderExecutionGraph? before, RenderExecutionGraph after)
    {
        var old = before is not null && before.Request == after.Request
            ? before.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal)
            : new Dictionary<string, RenderGraphNode>(StringComparer.Ordinal);
        var dirty = new HashSet<string>(StringComparer.Ordinal);
        var reused = 0;
        foreach (var node in after.Nodes)
        {
            if (old.Remove(node.Id, out var prior))
            {
                if (ReferenceEquals(prior, node)) reused++;
                if (!SameLocal(prior, node) || node.Inputs.Any(dirty.Contains))
                    dirty.Add(node.Id);
            }
            else dirty.Add(node.Id);
        }
        return new(reused, Array.AsReadOnly(after.Nodes.Where(n => dirty.Contains(n.Id))
            .Select(n => n.Id).ToArray()), Array.AsReadOnly(old.Keys.ToArray()));
    }
}
