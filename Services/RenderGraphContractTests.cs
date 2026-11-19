using System.Text;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Dependency-free Phase 2 contract checks. These compile filter *strings*;
/// they do not launch FFmpeg or load media and can be run from the existing
/// diagnostics window without CI or a separate test executable.
/// </summary>
internal static class RenderGraphContractTests
{
    private static int _cases;

    private static void Require(bool condition, string description)
    {
        if (!condition)
            throw new InvalidOperationException(
                "Typed render graph contract violation: " + description);
    }

    private static RenderClip Clip(string name, int track, bool audio,
        bool hasAudio, string link = "") =>
        new(name, name + ".mp4", track, 0, 6, 0, new ClipEffects(),
            audio, hasAudio, link, Array.Empty<ClipKeyframe>(),
            VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0);

    private static RenderSequence Sequence(params RenderClip[] clips) =>
        new(clips, 6, SequenceSettings.Default);

    private static ExportSettings Settings(VideoColourSpace profile =
        VideoColourSpace.Rec709) =>
        new("render-test.mp4", "mpeg4", 960, 540, 1000,
            OutputColour: profile);

    private static void Parity(string name, RenderSequence sequence,
        ExportSettings settings, bool video = true, bool audio = true,
        bool pad = false)
    {
        var request = RenderGraphRequest.From(settings, video, audio, pad);
        var one = RenderExecutionGraphBuilder.Build(sequence, request);
        var two = RenderExecutionGraphBuilder.Build(sequence, request);
        Require(one.Nodes.Select(x => x.Id).SequenceEqual(
            two.Nodes.Select(x => x.Id)), name + ": unstable node IDs");
        Require(one.Nodes.Count == two.Nodes.Count,
            name + ": nondeterministic graph size");
        Require(one.SourceInputs.Count == TimelineNestedGraph.LeafInputs(sequence).Count,
            name + ": physical input count differs");
        foreach (var node in one.Nodes)
        {
            Require(node.Inputs.All(id => one.Nodes.Any(n => n.Id == id)),
                name + ": dangling dependency");
            if (node.Stage is RenderStage.AudioInput or RenderStage.VideoInput &&
                node.Operation is RenderSourceOperation source && !source.Nested)
                Require(source.PhysicalInput.HasValue &&
                    ReferenceEquals(one.SourceInputs[source.PhysicalInput.Value], source.Clip),
                    name + ": wrong physical source slot");
        }
        var legacy = TimelineRenderService.BuildLegacyFilterGraph(
            sequence, settings, video, audio, pad);
        var compiled = FfmpegRenderGraphBackend.Instance.Compile(one, settings);
        var routed = TimelineRenderService.BuildFilterGraph(
            sequence, settings, video, audio, pad);
        Require(string.Equals(compiled, legacy, StringComparison.Ordinal),
            name + ": FFmpeg compatibility output differs");
        Require(string.Equals(routed, legacy, StringComparison.Ordinal),
            name + ": production routing differs");
        _cases++;
    }

    public static string Run()
    {
        _cases = 0;
        var plain = Clip("plain", 0, false, false);
        Parity("single source", Sequence(plain), Settings());
        Parity("video only", Sequence(plain), Settings(),
            video: true, audio: false);
        Parity("audio silence", Sequence(plain), Settings(),
            video: false, audio: true, pad: true);

        var top = Clip("top", 1, false, true, "linked");
        var linked = Clip("linked", 3, true, true, "linked");
        var other = Clip("other", 2, false, true);
        var layers = Sequence(top, linked, other, plain);
        Parity("compositing and linked audio", layers, Settings());
        Parity("compositing video only", layers, Settings(),
            video: true, audio: false);
        Parity("audio only with links", layers, Settings(),
            video: false, audio: true, pad: true);
        var links = RenderExecutionGraphBuilder.Build(layers,
            RenderGraphRequest.From(Settings(), true, true, false));
        Require(links.Nodes.Count(n => n.Stage == RenderStage.AudioInput) == 2,
            "linked embedded audio must not be decoded twice");
        Require(links.Nodes.Where(n => n.Stage == RenderStage.VideoComposite)
            .Select(n => ((RenderCompositeOperation)n.Operation).Clip.Name)
            .SequenceEqual(new[] { "other", "top", "plain" }),
            "video layers must composite from highest track index to lowest");

        var adjusted = Clip("adjustment", 1, false, false) with
        {
            IsAdjustmentLayer = true,
            SourcePath = "",
            Effects = new ClipEffects(AdjustmentStrength: .7)
        };
        var effected = plain with
        {
            Effects = new ClipEffects(EffectStack: new[]
            {
                new StackEffect("phase2-blur", StackEffectKind.Blur, 2.5)
            }),
            VideoTransition = VideoTransitionKind.Dissolve,
            VideoFadeIn = .35
        };
        var adjustedSequence = Sequence(adjusted, effected);
        Parity("adjustments and ordered effects", adjustedSequence, Settings());
        var graph = RenderExecutionGraphBuilder.Build(adjustedSequence,
            RenderGraphRequest.From(Settings(), true, false, false));
        Require(graph.Nodes.Any(n => n.Stage == RenderStage.VideoAdjustment),
            "adjustment-layer node is missing");
        Require(graph.SourceInputs.Count == 1,
            "source-free adjustment layer consumed a decoder slot");
        Require(graph.Nodes.Select((node, index) => (node, index))
                .First(n => n.node.Stage == RenderStage.VideoAdjustment).index <
            graph.Nodes.Select((node, index) => (node, index))
                .First(n => n.node.Stage == RenderStage.VideoComposite).index,
            "adjustment layer must run at its position in the video stack");

        var child = Sequence(Clip("childV", 0, false, true),
            Clip("childA", 3, true, true));
        var nested = Clip("nested", 0, false, true) with
        {
            SourcePath = "",
            NestedSequence = child
        };
        Parity("nested video/audio", Sequence(nested), Settings());
        Parity("nested video only", Sequence(nested), Settings(),
            video: true, audio: false);
        Parity("nested audio only", Sequence(nested), Settings(),
            video: false, audio: true, pad: true);
        var nestedGraph = RenderExecutionGraphBuilder.Build(Sequence(nested),
            RenderGraphRequest.From(Settings(), true, true, false));
        Require(nestedGraph.SourceInputs.Count == 2 &&
            nestedGraph.Nodes.Any(n => n is
            { Stage: RenderStage.VideoInput,
                Operation: RenderSourceOperation { Nested: true } }),
            "nested subgraph did not preserve leaf input ordering");
        Parity("two references to same child", Sequence(nested,
            nested with { Name = "nested-again", TrackIndex = 1 }), Settings());

        var muted = Sequence(top, linked, plain) with
        {
            AudioTracks = new[]
            {
                new AudioTrackSettings(),
                new AudioTrackSettings(),
                new AudioTrackSettings(),
                new AudioTrackSettings(Mute: true)
            }
        };
        Parity("muted audio", muted, Settings());
        Parity("HDR working and SDR output",
            Sequence(plain) with
            {
                ColourSettings = new ColourManagementSettings(
                    WorkingSpace: VideoColourSpace.Rec2020Pq)
            },
            Settings(VideoColourSpace.Rec709));

        var invalid = false;
        try
        {
            _ = new RenderExecutionGraph(Sequence(plain),
                RenderGraphRequest.From(Settings(), true, false, false),
                new[]
                {
                    new RenderGraphNode("broken", RenderStage.VideoOutput,
                        RenderStreamFormat.Video(VideoColourSpace.Rec709,
                            RenderPixelFormat.Yuv420P8),
                        new[] { "not-created" },
                        new RenderOutputOperation(VideoColourSpace.Rec709, false, false))
                },
                new[] { plain }, "broken", null);
        }
        catch (InvalidOperationException) { invalid = true; }
        Require(invalid, "forward/missing dependencies must be rejected");
        _cases++;

        return "Typed render graph checks passed: " + _cases +
            " scenarios (source ordering, layers, adjustment FX, linked/muted " +
            "audio, nested sequences, HDR, FFmpeg string parity, invalid DAG).";
    }

    /// <summary>Redacted, backend-neutral structure for bug reports and
    /// forthcoming D3D11 backend analysis. Never serialise source paths,
    /// effect-bearing clip records or private project metadata.</summary>
    public static string ToJson(RenderExecutionGraph graph) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            SchemaVersion = 1,
            Backend = "FFmpeg compatibility",
            graph.Request,
            PhysicalInputCount = graph.SourceInputs.Count,
            graph.VideoOutput,
            graph.AudioOutput,
            Nodes = graph.Nodes.Select(n => new
            {
                n.Id,
                Stage = n.Stage.ToString(),
                n.Format,
                n.Inputs,
                Operation = n.Operation.GetType().Name
            }).ToArray()
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });

    public static string Summarize(RenderExecutionGraph graph)
    {
        var text = new StringBuilder();
        text.AppendLine("Typed execution graph — FFmpeg compatibility backend");
        text.AppendLine($"Nodes: {graph.Nodes.Count} · Physical sources: " +
            graph.SourceInputs.Count);
        text.AppendLine($"Video output: {graph.VideoOutput ?? "none"}");
        text.AppendLine($"Audio output: {graph.AudioOutput ?? "none"}");
        text.AppendLine("Stage counts:");
        foreach (var group in graph.Nodes.GroupBy(n => n.Stage).OrderBy(g => g.Key))
            text.AppendLine($"  {group.Key,-28} {group.Count(),4}");
        text.AppendLine();
        text.AppendLine("Execution order (upstream dependencies first):");
        // IDs and node stages are safe for diagnostics; deliberately do
        // not expose private file paths from source operations.
        foreach (var node in graph.Nodes.Take(125))
            text.AppendLine($"  {node.Id} [{node.Stage}] <- " +
                string.Join(", ", node.Inputs));
        if (graph.Nodes.Count > 125)
            text.AppendLine("  ... output truncated to 125 nodes");
        return text.ToString();
    }
}
