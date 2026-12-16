using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Backend-neutral, typed execution DAG for an immutable RenderSequence.
/// Nodes describe *what* must happen and in what order; backend adapters
/// decide *how* to perform each operation. There are no FFmpeg filter
/// expressions, CUDA commands or D3D11 handles in this model.
/// </summary>
internal enum RenderStream { Video, Audio }

internal enum RenderPixelFormat
{
    Unknown, Rgba8, Yuva444P10, Yuv420P8, Yuv420P10
}

internal enum RenderStage
{
    VideoCanvas, VideoInput, VideoTimeRemap, VideoInputColour, VideoFit,
    VideoEffects, VideoKey, VideoMask, VideoTransform, VideoTransition,
    VideoComposite, VideoAdjustment, VideoOutputColour, VideoOutput,
    AudioInput, AudioTimeRemap, AudioEffects, AudioPlacement,
    AudioTrackMix, AudioTrackEffects, AudioSidechainDucking, AudioMasterMix,
    AudioSilence, AudioOutput
}

internal sealed record RenderStreamFormat(
    RenderStream Stream, RenderPixelFormat PixelFormat = RenderPixelFormat.Unknown,
    VideoColourSpace? ColourSpace = null, int Width = 0, int Height = 0,
    int SampleRate = 0, int Channels = 0)
{
    public static RenderStreamFormat Video(VideoColourSpace colour,
        RenderPixelFormat pixels, int width = 0, int height = 0) =>
        new(RenderStream.Video, pixels, colour, width, height);

    public static RenderStreamFormat Audio(int channels = 2) =>
        new(RenderStream.Audio, SampleRate: 48000, Channels: channels);
}

/// <summary>Typed payloads, rather than backend-specific filter strings.</summary>
internal abstract record RenderOperation;
internal sealed record RenderSourceOperation(RenderClip Clip, int? PhysicalInput,
    bool Nested) : RenderOperation;
internal sealed record RenderClipOperation(RenderClip Clip) : RenderOperation;
/// <summary>A clip and the track opacity/blend context at this layer.</summary>
internal sealed record RenderCompositeOperation(RenderClip Clip,
    TimelineTrack? Track) : RenderOperation;
internal sealed record RenderAdjustmentOperation(RenderClip Clip,
    TimelineTrack? Track) : RenderOperation;
internal sealed record RenderSequenceOperation(RenderSequence Sequence)
    : RenderOperation;
internal sealed record RenderTrackOperation(int TrackIndex,
    TimelineTrack? VideoTrack, AudioTrackSettings? AudioTrack)
    : RenderOperation;
internal sealed record RenderOutputOperation(
    VideoColourSpace ColourSpace, bool IsNested, bool PadAudio)
    : RenderOperation;

/// <summary>Sequence-local execution parameters used even by operations
/// whose payload consists only of a clip or a track. In particular FFmpeg
/// uses the owning sequence's rational FPS and absolute automation origin.</summary>
internal sealed record RenderNodeContext(SequenceSettings Settings,
    double DurationSeconds, double AudioAutomationStart,
    ColourManagementSettings? ColourSettings, int VideoPrerollFrames = 0,
    bool TransparentComposition = false)
{
    public static RenderNodeContext From(RenderSequence sequence) =>
        new(sequence.Settings, sequence.DurationSeconds,
            sequence.AudioAutomationStart, sequence.ColourSettings, sequence.VideoPrerollFrames,
            sequence.TransparentComposition);
}

internal sealed record RenderGraphNode(string Id, RenderStage Stage,
    RenderStreamFormat Format, IReadOnlyList<string> Inputs,
    RenderOperation Operation, RenderNodeContext? Context = null);

// A contiguous, topologically ordered compiled sequence instance. Offsets
// refer to the owning graph only; never retain a chain of previous graphs.
internal sealed record RenderGraphSubtree(string Prefix, RenderSequence Sequence,
    bool VideoEnabled, bool AudioEnabled, int Start, int Count,
    int SlotStart, int SlotCount, string? Video, string? Audio);

/// <summary>Immutable plan plus original immutable snapshot for compatibility
/// adapters. SourceInputs follow the exact FFmpeg numeric-input ordering,
/// even for muted or nested branches omitted from active output paths.</summary>
internal sealed class RenderExecutionGraph
{
    public RenderSequence Snapshot { get; }
    public RenderGraphRequest Request { get; }
    public IReadOnlyList<RenderGraphNode> Nodes { get; }
    public IReadOnlyList<RenderClip> SourceInputs { get; }
    public string? VideoOutput { get; }
    public string? AudioOutput { get; }
    private RenderGraphDelta? _delta;
    // Cold compatibility builds do not pay for delta materialization unless
    // a diagnostic consumer explicitly requests it.
    public RenderGraphDelta Delta => _delta ??= RenderGraphDelta.Cold(Nodes);
    internal IReadOnlyDictionary<string, RenderGraphSubtree> Subtrees { get; }
    internal int ReusedSubtrees { get; }

    internal RenderExecutionGraph(RenderSequence snapshot, RenderGraphRequest request,
        IReadOnlyList<RenderGraphNode> nodes, IReadOnlyList<RenderClip> inputs,
        string? videoOutput, string? audioOutput,
        RenderExecutionGraph? previous = null,
        Dictionary<string, RenderGraphSubtree>? subtrees = null, int reusedSubtrees = 0)
    {
        Snapshot = snapshot;
        Request = request;
        Nodes = Array.AsReadOnly(nodes.ToArray());
        SourceInputs = Array.AsReadOnly(inputs.ToArray());
        VideoOutput = videoOutput;
        AudioOutput = audioOutput;
        Validate();
        Subtrees = new System.Collections.ObjectModel.ReadOnlyDictionary<string, RenderGraphSubtree>(
            subtrees ?? new Dictionary<string, RenderGraphSubtree>(StringComparer.Ordinal));
        ReusedSubtrees = reusedSubtrees;
        if (previous is not null) _delta = RenderGraphDelta.Between(previous, this);
    }

    public RenderGraphNode Find(string id) =>
        Nodes.First(node => node.Id == id);

    /// <summary>
    /// Validate in topological order. Every edge must reference an earlier
    /// node and carry the same media stream; output nodes must be terminal.
    /// This catches source/output leakage across video and audio graphs.
    /// </summary>
    public void Validate()
    {
        var seen = new Dictionary<string, RenderGraphNode>(StringComparer.Ordinal);
        foreach (var node in Nodes)
        {
            if (string.IsNullOrWhiteSpace(node.Id) || !seen.TryAdd(node.Id, node))
                throw new InvalidOperationException(
                    "Render graph contains a duplicate or empty node ID.");
            var expectedStream = node.Stage switch
            {
                RenderStage.AudioInput or RenderStage.AudioTimeRemap or
                RenderStage.AudioEffects or RenderStage.AudioPlacement or
                RenderStage.AudioTrackMix or RenderStage.AudioTrackEffects or
                RenderStage.AudioSidechainDucking or RenderStage.AudioMasterMix or
                RenderStage.AudioSilence or RenderStage.AudioOutput =>
                    RenderStream.Audio,
                _ => RenderStream.Video
            };
            if (node.Format.Stream != expectedStream)
                throw new InvalidOperationException(
                    "Render graph node stream disagrees with its typed stage: " + node.Id);
            if (node.Inputs.Count != node.Inputs.Distinct(StringComparer.Ordinal).Count())
                throw new InvalidOperationException(
                    "Render graph contains duplicate node dependencies: " + node.Id);
            foreach (var dependency in node.Inputs)
            {
                if (!seen.TryGetValue(dependency, out var upstream))
                    throw new InvalidOperationException(
                        "Render graph input is missing or forward-referenced: " + dependency);
                if (upstream.Format.Stream != node.Format.Stream)
                    throw new InvalidOperationException(
                        "Render graph connected audio and video ports: " + node.Id);
            }
            var sourceStage = node.Stage is RenderStage.VideoInput or RenderStage.AudioInput;
            var count = node.Inputs.Count;
            var arityValid = node.Stage switch
            {
                RenderStage.VideoCanvas or RenderStage.AudioSilence => count == 0,
                RenderStage.VideoComposite or RenderStage.AudioSidechainDucking =>
                    count == 2,
                RenderStage.AudioTrackMix or RenderStage.AudioMasterMix => count > 0,
                RenderStage.VideoInput or RenderStage.AudioInput =>
                    count is 0 or 1,
                _ => count == 1
            };
            if (!arityValid)
                throw new InvalidOperationException(
                    "Render graph operation has invalid dependency count: " + node.Id);
            var payloadValid = node.Stage switch
            {
                RenderStage.VideoCanvas or RenderStage.AudioSilence or
                RenderStage.AudioMasterMix =>
                    node.Operation is RenderSequenceOperation,
                RenderStage.VideoInput or RenderStage.AudioInput =>
                    node.Operation is RenderSourceOperation,
                RenderStage.VideoAdjustment =>
                    node.Operation is RenderAdjustmentOperation,
                RenderStage.VideoComposite =>
                    node.Operation is RenderCompositeOperation,
                RenderStage.AudioTrackMix or RenderStage.AudioTrackEffects or
                RenderStage.AudioSidechainDucking =>
                    node.Operation is RenderTrackOperation,
                RenderStage.VideoOutputColour or RenderStage.VideoOutput or
                RenderStage.AudioOutput =>
                    node.Operation is RenderOutputOperation,
                _ => node.Operation is RenderClipOperation
            };
            if (!payloadValid)
                throw new InvalidOperationException(
                    "Render graph operation has incorrect typed metadata: " + node.Id);
            if (sourceStage)
            {
                var source = (RenderSourceOperation)node.Operation;
                if (!source.Nested &&
                    (source.PhysicalInput is not int slot ||
                     slot < 0 || slot >= SourceInputs.Count ||
                     !ReferenceEquals(SourceInputs[slot], source.Clip)))
                    throw new InvalidOperationException(
                        "Render graph physical source index is out of bounds.");
                if ((source.Nested && count != 1) ||
                    (!source.Nested && count != 0))
                    throw new InvalidOperationException(
                        "Nested/physical input dependencies are inconsistent.");
            }
        }
        if (VideoOutput is not null &&
            (!seen.TryGetValue(VideoOutput, out var video) ||
             video.Stage != RenderStage.VideoOutput ||
             video.Format.Stream != RenderStream.Video))
            throw new InvalidOperationException("Render graph video output is invalid.");
        if (AudioOutput is not null &&
            (!seen.TryGetValue(AudioOutput, out var audio) ||
             audio.Stage != RenderStage.AudioOutput ||
             audio.Format.Stream != RenderStream.Audio))
            throw new InvalidOperationException("Render graph audio output is invalid.");
        if (Request.IncludeVideo != (VideoOutput is not null))
            throw new InvalidOperationException("Render graph video output was not produced.");
        if (Request.IncludeAudio && Request.PadAudio && AudioOutput is null)
            throw new InvalidOperationException("Padded render graph lacks an audio output.");
    }
}

internal sealed record RenderGraphRequest(
    int Width, int Height, VideoColourSpace OutputColour,
    bool SdrPreview = false, bool IncludeVideo = true,
    bool IncludeAudio = true, bool PadAudio = false,
    AudioDeliveryLayout AudioLayout = AudioDeliveryLayout.Stereo)
{
    public static RenderGraphRequest From(ExportSettings settings,
        bool includeVideo, bool includeAudio, bool padAudio) =>
        new(settings.Width, settings.Height, settings.OutputColour,
            settings.SdrPreview, includeVideo, includeAudio, padAudio, settings.AudioLayout);
}

/// <summary>
/// Deterministically lowers the existing RenderSequence snapshot into a
/// backend-neutral DAG. Captured clip IDs survive insertions and moves;
/// synthetic snapshots without unique IDs retain positional keys.
/// Operations remain explicit even if currently no-ops (future D3D11 passes).
/// </summary>
internal static class RenderExecutionGraphBuilder
{
    private const int MaximumDepth = 32;
    private const int MaximumNodes = 8192;

    public static RenderExecutionGraph Build(RenderSequence sequence,
        RenderGraphRequest request, RenderExecutionGraph? previous = null)
    {
        if (request.Width <= 0 || request.Height <= 0 ||
            !Enum.IsDefined(request.OutputColour) ||
            !double.IsFinite(sequence.DurationSeconds) ||
            sequence.DurationSeconds <= 0)
            throw new ArgumentException("Render graph has invalid output dimensions or timing.");

        using var timing = RendererProfiler.Measure("Typed execution graph build");
        if (request.IncludeVideo) sequence = TemporalVideoHistory.PrepareClock(sequence);
        if (previous?.Request != request) previous = null;
        if (previous is not null)
            sequence = RenderSnapshotReuse.Share(previous.Snapshot, sequence);
        return new Builder(sequence, request, previous).Build();
    }

    private sealed class Builder
    {
        private readonly RenderSequence _root;
        private readonly RenderGraphRequest _request;
        private readonly List<RenderGraphNode> _nodes = new();
        private readonly Dictionary<string, int> _sourceSlots =
            new(StringComparer.Ordinal);
        private readonly List<RenderClip> _sourceClips = new();
        private readonly HashSet<RenderSequence> _visiting =
            new(ReferenceEqualityComparer.Instance);
        private int _nextSlot;
        private readonly RenderExecutionGraph? _previous;
        private RenderNodeContext? _context;
        private readonly Dictionary<string, RenderGraphNode>? _priorNodes;
        private readonly Dictionary<string, RenderGraphSubtree> _subtrees = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (int Start, int Count)> _slots = new(StringComparer.Ordinal);
        private int _reusedSubtrees;
        private readonly Dictionary<RenderSequence, string[]> _keys = new(ReferenceEqualityComparer.Instance);

        private string[] Keys(RenderSequence sequence)
        {
            if (!_keys.TryGetValue(sequence, out var keys))
                _keys.Add(sequence, keys = RenderSnapshotReuse.Keys(sequence));
            return keys;
        }

        public Builder(RenderSequence root, RenderGraphRequest request, RenderExecutionGraph? previous)
        {
            _previous = previous;
            _priorNodes = previous?.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
            _root = root;
            _request = request;
            IndexInputs(root, "root/", 0);
        }

        public RenderExecutionGraph Build()
        {
            var (video, audio) = Visit(_root, "root/",
                _request.IncludeVideo, _request.IncludeAudio, 0);
            // This is the ordering contract used by FFmpeg's CLI inputs
            // and nested pad renumbering. A mismatch must fail loudly.
            var legacy = TimelineNestedGraph.LeafInputs(_root);
            if (legacy.Count != _sourceClips.Count ||
                legacy.Where((clip, index) =>
                    !ReferenceEquals(clip, _sourceClips[index])).Any())
                throw new InvalidOperationException(
                    "Typed source ordering differs from the FFmpeg input planner.");
            return new RenderExecutionGraph(_root, _request,
                _nodes, _sourceClips, video, audio, _previous, _subtrees, _reusedSubtrees);
        }

        private void IndexInputs(RenderSequence sequence, string prefix, int depth)
        {
            if (depth > MaximumDepth || !_visiting.Add(sequence))
                throw new InvalidOperationException(
                    "Nested render graph cycle or excessive depth.");
            try
            {
                var start = _nextSlot;
                for (var i = 0; i < sequence.Clips.Count; i++)
                {
                    var clip = sequence.Clips[i];
                    if (clip.NestedSequence is not null)
                        IndexInputs(clip.NestedSequence, prefix + Keys(sequence)[i] + "/",
                            depth + 1);
                    else if (!clip.IsAdjustmentLayer)
                    {
                        _sourceSlots.Add(prefix + Keys(sequence)[i], _nextSlot++);
                        _sourceClips.Add(clip);
                    }
                }
                _slots.Add(prefix, (start, _nextSlot - start));
            }
            finally { _visiting.Remove(sequence); }
        }

        private RenderGraphNode Add(string id, RenderStage stage,
            RenderStreamFormat format, RenderOperation operation,
            params string[] inputs)
        {
            if (_nodes.Count >= MaximumNodes)
                throw new InvalidOperationException(
                    "Render graph exceeded its bounded node limit.");
            var node = _priorNodes is not null && _priorNodes.TryGetValue(id, out var old) &&
                old.Stage == stage && old.Format == format && old.Context == _context &&
                old.Inputs.SequenceEqual(inputs) && RenderGraphDelta.SamePayload(old.Operation, operation)
                ? old : new RenderGraphNode(id, stage, format,
                    Array.AsReadOnly(inputs), operation, _context);
            _nodes.Add(node);
            return node;
        }

        private bool TryReuseSubtree(RenderSequence sequence, string prefix,
            bool videoEnabled, bool audioEnabled, out (string? Video, string? Audio) output)
        {
            output = default;
            if (_previous is null || !_previous.Subtrees.TryGetValue(prefix, out var prior) ||
                !ReferenceEquals(sequence, prior.Sequence) ||
                prior.VideoEnabled != videoEnabled || prior.AudioEnabled != audioEnabled)
                return false;
            var slots = _slots[prefix];
            // Physical input indices are absolute, including hidden and audio
            // branches. Refuse reuse if even an unused preceding leaf shifted.
            if (slots.Start != prior.SlotStart || slots.Count != prior.SlotCount)
                return false;
            for (var i = 0; i < slots.Count; i++)
                if (!ReferenceEquals(_sourceClips[slots.Start + i],
                        _previous.SourceInputs[prior.SlotStart + i]))
                    return false;
            if (_nodes.Count + prior.Count > MaximumNodes)
                throw new InvalidOperationException("Render graph exceeded its bounded node limit.");
            var offset = _nodes.Count - prior.Start;
            for (var i = 0; i < prior.Count; i++)
                _nodes.Add(_previous.Nodes[prior.Start + i]);
            // Retain descendant descriptors for the next edit without
            // referencing the previous graph or retaining its obsolete nodes.
            foreach (var child in _previous.Subtrees.Values)
                if (child.Prefix.StartsWith(prefix, StringComparison.Ordinal))
                    _subtrees.Add(child.Prefix, child with { Start = child.Start + offset });
            _reusedSubtrees++;
            output = (prior.Video, prior.Audio);
            return true;
        }

        private (string? Video, string? Audio) Visit(RenderSequence sequence,
            string prefix, bool videoEnabled, bool audioEnabled, int depth)
        {
            if (depth > MaximumDepth || !_visiting.Add(sequence))
                throw new InvalidOperationException(
                    "Nested render graph cycle or excessive depth.");
            try
            {
                if (TryReuseSubtree(sequence, prefix, videoEnabled, audioEnabled, out var reused))
                    return reused;
                var nodeStart = _nodes.Count;
                var working = sequence.ColourSettings?.WorkingSpace ??
                    VideoColourSpace.Rec709;
                var (canvasWidth, canvasHeight) = sequence.Settings.FitWithin(
                    _request.Width, _request.Height);
                var intermediateFormat = RenderStreamFormat.Video(working,
                    VideoColourManagement.Hdr(working)
                        ? RenderPixelFormat.Yuva444P10 : RenderPixelFormat.Rgba8,
                    canvasWidth, canvasHeight);
                var audioFormat = RenderStreamFormat.Audio();
                var masterFormat = RenderStreamFormat.Audio(prefix == "root/" &&
                    _request.AudioLayout == AudioDeliveryLayout.Surround51 &&
                    sequence.RoutingTap is null && !sequence.RoutingTrackTap.HasValue ? 6 : 2);
                var child = new Dictionary<int, (string? Video, string? Audio)>();
                var audioIndices = AudioUses(sequence).ToHashSet();
                // Emit nested children before parent consumers. A nested
                // sequence remains an isolated render/composition subtree.
                for (var i = 0; i < sequence.Clips.Count; i++)
                {
                    var clip = sequence.Clips[i];
                    if (clip.NestedSequence is null) continue;
                    var neededVideo = videoEnabled && !clip.IsAudio &&
                        IsVisible(sequence, clip);
                    var neededAudio = audioEnabled && audioIndices.Contains(i);
                    if (neededVideo || neededAudio)
                        child[i] = Visit(clip.NestedSequence,
                            prefix + Keys(sequence)[i] + "/", neededVideo, neededAudio, depth + 1);
                }

                // Children have already emitted all their nodes. Rebind the
                // local context before emitting any parent operations.
                _context = RenderNodeContext.From(sequence);
                string? videoOut = null;
                if (videoEnabled)
                {
                    var baseNode = Add(prefix + "canvas", RenderStage.VideoCanvas,
                        intermediateFormat,
                        new RenderSequenceOperation(sequence));
                    var previous = baseNode.Id;
                    // Exact compositing order from BuildPlainFilterGraph.
                    var ordered = sequence.Clips.Select((clip, i) => (clip, i))
                        .Where(item => !item.clip.IsAudio &&
                            IsVisible(sequence, item.clip))
                        .OrderByDescending(item => item.clip.TrackIndex)
                        .ThenBy(item => item.clip.IsAdjustmentLayer ? 1 : 0)
                        .ThenBy(item => item.clip.Start)
                        .ThenBy(item => item.i);
                    foreach (var (clip, index) in ordered)
                    {
                        var key = prefix + Keys(sequence)[index] + "/";
                        if (clip.IsAdjustmentLayer)
                        {
                            var adjustmentTrack = sequence.Tracks is { } defs &&
                                clip.TrackIndex >= 0 && clip.TrackIndex < defs.Count
                                ? defs[clip.TrackIndex] : null;
                            previous = Add(key + "adjust", RenderStage.VideoAdjustment,
                                intermediateFormat,
                                new RenderAdjustmentOperation(clip, adjustmentTrack),
                                previous).Id;
                            continue;
                        }
                        var nested = clip.NestedSequence is not null;
                        var sourceFormat = nested
                            ? _nodes.First(node => node.Id == child[index].Video).Format
                            : RenderStreamFormat.Video(
                                clip.ColourInfo?.Profile ?? VideoColourSpace.Rec709,
                                RenderPixelFormat.Unknown);
                        var input = Add(key + "video", RenderStage.VideoInput,
                            sourceFormat,
                            new RenderSourceOperation(clip,
                                nested ? null : _sourceSlots[prefix + Keys(sequence)[index]],
                                nested),
                            nested ? Required(child[index].Video, "nested video") :
                                Array.Empty<string>());
                        var current = input.Id;
                        current = Add(key + "time", RenderStage.VideoTimeRemap,
                            input.Format, new RenderClipOperation(clip), current).Id;
                        current = Add(key + "colour", RenderStage.VideoInputColour,
                            intermediateFormat, new RenderClipOperation(clip), current).Id;
                        current = Add(key + "fit", RenderStage.VideoFit,
                            intermediateFormat, new RenderClipOperation(clip), current).Id;
                        // Effects-mask application is part of this operation;
                        // effects, keying and visibility masks remain ordered.
                        current = Add(key + "effects", RenderStage.VideoEffects,
                            intermediateFormat, new RenderClipOperation(clip), current).Id;
                        current = Add(key + "key", RenderStage.VideoKey,
                            intermediateFormat, new RenderClipOperation(clip), current).Id;
                        current = Add(key + "mask", RenderStage.VideoMask,
                            intermediateFormat, new RenderClipOperation(clip), current).Id;
                        current = Add(key + "transform", RenderStage.VideoTransform,
                            intermediateFormat, new RenderClipOperation(clip), current).Id;
                        current = Add(key + "transition", RenderStage.VideoTransition,
                            intermediateFormat, new RenderClipOperation(clip), current).Id;
                        var track = sequence.Tracks is { } tracks &&
                            clip.TrackIndex >= 0 && clip.TrackIndex < tracks.Count
                            ? tracks[clip.TrackIndex] : null;
                        previous = Add(key + "overlay", RenderStage.VideoComposite,
                            intermediateFormat,
                            new RenderCompositeOperation(clip, track),
                            previous, current).Id;
                    }
                    var nestedOutput = prefix != "root/";
                    var outputProfile = nestedOutput ? working :
                        _request.SdrPreview ? VideoColourSpace.Rec709 :
                            _request.OutputColour;
                    var colourFormat = RenderStreamFormat.Video(outputProfile,
                        VideoColourManagement.Hdr(outputProfile)
                            ? RenderPixelFormat.Yuv420P10 : sequence.TransparentComposition
                                ? RenderPixelFormat.Rgba8 : RenderPixelFormat.Yuv420P8,
                        nestedOutput ? canvasWidth : _request.Width,
                        nestedOutput ? canvasHeight : _request.Height);
                    previous = Add(prefix + "colour-out", RenderStage.VideoOutputColour,
                        colourFormat, new RenderOutputOperation(
                            outputProfile, nestedOutput, false), previous).Id;
                    videoOut = Add(prefix + "vout", RenderStage.VideoOutput,
                        colourFormat, new RenderOutputOperation(
                            outputProfile, nestedOutput, false), previous).Id;
                }

                string? audioOut = null;
                if (audioEnabled)
                {
                    var strips = sequence.AudioTracks;
                    AudioTrackSettings Strip(int index) =>
                        strips is { } tracks && index >= 0 && index < tracks.Count
                            ? tracks[index] : new AudioTrackSettings();
                    var groups = new SortedDictionary<int, List<string>>();
                    // Follow immutable clip order; HashSet iteration order
                    // is not a portable stream-order contract.
                    for (var index = 0; index < sequence.Clips.Count; index++)
                    {
                        if (!audioIndices.Contains(index)) continue;
                        var clip = sequence.Clips[index];
                        var key = prefix + Keys(sequence)[index] + "/";
                        var nested = clip.NestedSequence is not null;
                        var current = Add(key + "audio", RenderStage.AudioInput,
                            audioFormat, new RenderSourceOperation(clip,
                                nested ? null : _sourceSlots[prefix + Keys(sequence)[index]],
                                nested),
                            nested ? Required(child[index].Audio, "nested audio") :
                                Array.Empty<string>()).Id;
                        current = Add(key + "audio-time", RenderStage.AudioTimeRemap,
                            audioFormat, new RenderClipOperation(clip), current).Id;
                        current = Add(key + "audio-fx", RenderStage.AudioEffects,
                            audioFormat, new RenderClipOperation(clip), current).Id;
                        current = Add(key + "audio-place", RenderStage.AudioPlacement,
                            audioFormat, new RenderClipOperation(clip), current).Id;
                        if (!groups.TryGetValue(clip.TrackIndex, out var members))
                        {
                            members = new List<string>();
                            groups.Add(clip.TrackIndex, members);
                        }
                        members.Add(current);
                    }
                    var buses = new SortedDictionary<int, string>();
                    foreach (var group in groups)
                    {
                        var mix = Add(prefix + "track" + group.Key + "/mix",
                            RenderStage.AudioTrackMix, audioFormat,
                            new RenderTrackOperation(group.Key, null, Strip(group.Key)),
                            group.Value.ToArray());
                        buses.Add(group.Key, Add(prefix + "track" + group.Key + "/fx",
                            RenderStage.AudioTrackEffects, audioFormat,
                            new RenderTrackOperation(group.Key, null, Strip(group.Key)),
                            mix.Id).Id);
                    }
                    // Preserve existing sidechain choice: first enabled
                    // music bus, last other audible audio bus.
                    var audioStart = sequence.Tracks?.Count(t =>
                        t.Kind == TimelineTrackKind.Video) ?? 3;
                    var duck = Enumerable.Range(audioStart,
                            Math.Max(0, (strips?.Count ?? 5) - audioStart))
                        .FirstOrDefault(i => Strip(i).DuckingEnabled &&
                            buses.ContainsKey(i), -1);
                    if (duck >= 0)
                    {
                        var detector = Enumerable.Range(audioStart,
                                Math.Max(0, (strips?.Count ?? 5) - audioStart))
                            .Where(i => i != duck && buses.ContainsKey(i))
                            .LastOrDefault(-1);
                        if (detector >= 0)
                            buses[duck] = Add(prefix + "duck" + duck,
                                RenderStage.AudioSidechainDucking, audioFormat,
                                new RenderTrackOperation(duck, null, Strip(duck)),
                                buses[duck], buses[detector]).Id;
                    }
                    if (buses.Count > 0 || _request.PadAudio ||
                        TimelineRenderService.HasAudio(sequence))
                    {
                        var mixed = buses.Count == 0
                            ? Add(prefix + "silence", RenderStage.AudioSilence,
                                masterFormat, new RenderSequenceOperation(sequence)).Id
                            : Add(prefix + "master", RenderStage.AudioMasterMix,
                                masterFormat, new RenderSequenceOperation(sequence),
                                buses.Values.ToArray()).Id;
                        audioOut = Add(prefix + "aout", RenderStage.AudioOutput,
                            masterFormat, new RenderOutputOperation(working,
                                prefix != "root/", _request.PadAudio),
                            mixed).Id;
                    }
                }
                var slots = _slots[prefix];
                _subtrees.Add(prefix, new RenderGraphSubtree(prefix, sequence, videoEnabled,
                    audioEnabled, nodeStart, _nodes.Count - nodeStart,
                    slots.Start, slots.Count, videoOut, audioOut));
                return (videoOut, audioOut);
            }
            finally { _visiting.Remove(sequence); }
        }

        private static string[] Required(string? id, string name) =>
            id is not null ? new[] { id } :
                throw new InvalidOperationException(
                    "The nested sequence did not produce its " + name + " port.");

        private static bool IsVisible(RenderSequence sequence, RenderClip clip) =>
            sequence.Tracks is null || clip.TrackIndex < 0 ||
            clip.TrackIndex >= sequence.Tracks.Count ||
            sequence.Tracks[clip.TrackIndex].Visible;

        private static IEnumerable<int> AudioUses(RenderSequence sequence)
        {
            AudioTrackSettings Strip(int index) =>
                sequence.AudioTracks is { } tracks &&
                index >= 0 && index < tracks.Count
                    ? tracks[index] : new AudioTrackSettings();
            var solo = Enumerable.Range(0, sequence.AudioTracks?.Count ?? 5)
                .Any(i => Strip(i).Solo);
            for (var i = 0; i < sequence.Clips.Count; i++)
            {
                var clip = sequence.Clips[i];
                if (!clip.HasAudio || Strip(clip.TrackIndex).Mute ||
                    (solo && !Strip(clip.TrackIndex).Solo))
                    continue;
                // Linked A1/A2 clips override embedded V1/V2/V3 audio.
                if (!clip.IsAudio && !string.IsNullOrEmpty(clip.LinkGroupId) &&
                    sequence.Clips.Any(other => other.IsAudio &&
                        other.LinkGroupId == clip.LinkGroupId))
                    continue;
                yield return i;
            }
        }
    }
}
