namespace CrypticVideo.Services;

/// <summary>
/// Extensibility seam for the Phase 3+ Direct3D backend. A backend takes an
/// already validated, typed, ordered graph. Its own output type is its native
/// rendering instruction sequence; FFmpeg currently emits a filter script.
/// </summary>
internal interface IRenderGraphBackend<out TInstruction>
{
    string Name { get; }
    TInstruction Compile(RenderExecutionGraph graph, ExportSettings settings,
        bool hardwareDecoding = false, bool cudaCompositing = false);
}

/// <summary>
/// Compatibility backend for the existing, production FFmpeg renderer.
/// Typed graph planning and validation happen before the established filter
/// builders. Those builders remain authoritative for *filter syntax* and
/// already cover nested sequences, HDR, time remap, masks, transitions,
/// effect stacks, track ducking and zero-source adjustment layers.
///
/// Keeping the exact existing serializer here preserves binary-equivalent
/// filter scripts during the architecture migration. New backends can
/// consume typed nodes directly without touching the editor snapshot.
/// </summary>
internal sealed class FfmpegRenderGraphBackend : IRenderGraphBackend<string>
{
    public static FfmpegRenderGraphBackend Instance { get; } = new();
    public string Name => "FFmpeg compatibility";

    public string Compile(RenderExecutionGraph graph, ExportSettings settings,
        bool hardwareDecoding = false, bool cudaCompositing = false)
    {
        if (graph.Request.Width != settings.Width ||
            graph.Request.Height != settings.Height ||
            graph.Request.OutputColour != settings.OutputColour ||
            graph.Request.SdrPreview != settings.SdrPreview ||
            graph.Request.AudioLayout != settings.AudioLayout)
            throw new InvalidOperationException(
                "FFmpeg backend settings do not match the typed render graph.");

        graph.Validate();
        using var timing = RendererProfiler.Measure("FFmpeg backend graph serialization");

        // Compatibility adapter deliberately keeps the current FFmpeg
        // filter builder byte-for-byte. The typed graph's physical inputs
        // are separately checked against the nested-source planner.
        var sequence = graph.Snapshot;
        if (graph.Request.IncludeVideo)
            TemporalVideoHistory.ValidateBufferBudget(sequence, settings.Width, settings.Height);
        if (sequence.Clips.Any(c => c.NestedSequence is not null))
            return TimelineNestedGraph.Build(sequence, settings,
                graph.Request.IncludeVideo, graph.Request.IncludeAudio,
                graph.Request.PadAudio, hardwareDecoding, cudaCompositing);
        return TimelineRenderService.BuildPlainFilterGraph(sequence, settings,
            graph.Request.IncludeVideo, graph.Request.IncludeAudio,
            graph.Request.PadAudio, hardwareDecoding, cudaCompositing);
    }
}
