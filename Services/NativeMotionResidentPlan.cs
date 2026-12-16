using CrypticVideo.Models;

namespace CrypticVideo.Services;

// Explicit render-only group boundaries. Marker paths are part of the native
// open contract, never project paths or file lease keys. Old DLLs reject
// them as invalid filenames, instead of silently flattening a composition.
internal static class NativeMotionResidentPlan
{
    internal const string OptInVariable = "CRYPTICVIDEO_EXPERIMENTAL_RESIDENT_MOTION";
    internal const string ChildPrefix = "cv-motion-child|";
    internal const string ParentPrefix = "cv-motion-parent|";
    internal static bool Enabled => Environment.GetEnvironmentVariable(OptInVariable) == "1";
    internal static bool HasGroups(RenderSequence s) =>
        s.Clips.Any(c => c.NestedSequence?.TransparentComposition == true);
    internal static bool IsMarker(string path) => path.StartsWith(ChildPrefix, StringComparison.Ordinal) ||
        path.StartsWith(ParentPrefix, StringComparison.Ordinal);
    internal static string Binding(GpuCompositeLayer layer) => layer.MotionRole switch
    {
        1 => ChildPrefix + layer.Clip.SourcePath,
        2 => ParentPrefix + layer.Clip.SourcePath,
        _ => layer.IsAdjustment ? "" : layer.Clip.SourcePath
    };

    internal static RenderSequence Root(RenderSequence scene, int width, int height)
    {
        if (!HasGroups(scene)) return scene;
        if (scene.TransparentComposition || scene.VideoPrerollFrames != 0 ||
            scene.VideoHistoryOrigin is not null ||
            Math.Abs(scene.Settings.AspectRatio - 16d / 9d) > .001 ||
            width < 2 || height < 2 || width > 3840 || height > 2160 ||
            Math.Abs(width / (double)height - 16d / 9d) > .001 ||
            scene.Clips.Any(c => c.NestedSequence is { TransparentComposition: false }))
            throw new NotSupportedException("Resident motion requires a flat, matching 16:9 root canvas.");
        var groups = scene.Clips.Where(c => c.NestedSequence?.TransparentComposition == true).ToArray();
        if (groups.Length > 4 || groups.Any(c => string.IsNullOrEmpty(c.ClipId)) ||
            scene.Clips.Where(c => !string.IsNullOrEmpty(c.ClipId))
                .GroupBy(c => c.ClipId).Any(g => g.Count() != 1))
            throw new NotSupportedException("Resident motion requires distinct group identities.");
        var root = new List<RenderClip>(scene.Clips.Count);
        foreach (var parent in scene.Clips)
        {
            if (parent.NestedSequence is not { TransparentComposition: true } child)
            { root.Add(parent); continue; }
            // Keep the authored child clock. Trims/splits gate the parent
            // interval without rebasing the child's animation or masks.
            if (!Equals(scene.Settings, child.Settings) || child.VideoPrerollFrames != 0 ||
                child.VideoHistoryOrigin is not null || parent.IsAudio || parent.HasAudio ||
                parent.IsAdjustmentLayer || parent.TimeRemap.Enabled ||
                !double.IsFinite(parent.SourceIn) || parent.SourceIn < 0 ||
                !double.IsFinite(parent.Duration) || parent.Duration <= 0 ||
                parent.SourceIn + parent.Duration > child.DurationSeconds + 1e-7 ||
                !NativeGpuExportService.IsFrameAligned(parent.Start, scene.FrameRate) ||
                !NativeGpuExportService.IsFrameAligned(parent.SourceIn, scene.FrameRate) ||
                !NativeGpuExportService.IsFrameAligned(parent.Duration, scene.FrameRate) ||
                parent.Fit != CanvasFit.Fit || parent.PreviewIntermediate is not null ||
                parent.PreviewVideoPath is not null || parent.StableVideoClock ||
                (child.ColourSettings?.WorkingSpace ?? VideoColourSpace.Rec709) != VideoColourSpace.Rec709 ||
                child.Clips.Count is < 1 or > GpuCompositePlan.MaximumStages ||
                child.Clips.Any(c => !c.IsStillImage || c.IsAudio || c.HasAudio || c.IsAdjustmentLayer ||
                    c.NestedSequence is not null || c.TimeRemap.Enabled || c.SourceIn != 0 ||
                    c.Start < 0 || c.Start + c.Duration > child.DurationSeconds + 1e-7 ||
                    !NativeGpuExportService.IsFrameAligned(c.Start, child.FrameRate) ||
                    !NativeGpuExportService.IsFrameAligned(c.Duration, child.FrameRate) ||
                    c.PreviewIntermediate is not null || c.PreviewVideoPath is not null ||
                    !c.SourcePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase)))
                throw new NotSupportedException("Motion group requires the original isolated source clock.");
            // Use an existing leased PNG solely for planning and raster
            // dimensions. Native binding replaces its pixels with the group
            // target before the parent stage runs.
            root.Add(parent with { SourcePath = child.Clips[0].SourcePath, NestedSequence = null,
                IsStillImage = true, ColourInfo = null, SourceIn = 0 });
        }
        return scene with { Clips = root.ToArray() };
    }

    // Generated artwork does not belong to the media bin. Read its actual
    // immutable PNG header for live native HDR/delivery geometry rather than
    // inventing metadata or launching a probe process on the UI thread.
    internal static IReadOnlyList<MediaAsset> WithArtworkMedia(RenderSequence scene,
        IReadOnlyList<MediaAsset> media)
    {
        var result = media.ToList();
        var known = media.Select(m => m.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var leaf in scene.Clips.Where(c => c.NestedSequence?.TransparentComposition == true)
            .SelectMany(c => c.NestedSequence!.Clips))
        {
            if (!known.Add(leaf.SourcePath)) continue;
            if (!GpuCompositePlan.SupportsHdrStill(leaf))
                throw new NotSupportedException("Resident motion artwork is not an 8-bit PNG.");
            using var file = File.OpenRead(leaf.SourcePath);
            Span<byte> header = stackalloc byte[24];
            file.ReadExactly(header);
            var width = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header[16..20]);
            var height = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header[20..24]);
            if (width is < 2 or > 8192 || height is < 2 or > 8192)
                throw new NotSupportedException("Resident motion artwork exceeds the native raster bounds.");
            result.Add(new MediaAsset { FilePath = leaf.SourcePath, HasVideo = true,
                Width = width, Height = height, VideoCodec = "png", PixelFormat = "rgba",
                ColourInfo = new MediaColourInfo(Detected: SourceColourOverride.Rec709, FullRange: true, Rgb: true) });
        }
        return result;
    }

    // Sample authored children before shifting their clock; intersect
    // witnesses with the parent's half-open source interval. The root
    // still supplies parent effects, cuts and transition witnesses.
    internal static long[] ParityFrames(RenderSequence scene, int width, int height)
    {
        var root = Root(scene, width, height);
        var result = new SortedSet<long>(NativeGpuExportService.ParityFrames(root,width,height));
        var rate = scene.FrameRate;
        foreach(var parent in scene.Clips.Where(c => c.NestedSequence?.TransparentComposition == true &&
            TimelineRenderService.ConsumesVideo(scene,c)))
        {
            var child = parent.NestedSequence!;
            var begin = SequenceTimecode.FrameAt(parent.SourceIn,rate);
            var end = begin + SequenceTimecode.FrameAt(parent.Duration,rate);
            var start = SequenceTimecode.FrameAt(parent.Start,rate);
            foreach(var frame in NativeGpuExportService.ParityFrames(child,width,height))
                if(frame>=begin && frame<end) result.Add(start+frame-begin);
            // Include the clipped fade/curve/mask intervals, not just whole
            // child witnesses that happen to survive the trim.
            var visible = Admission(scene with { Clips = new[]{parent} },width,height);
            foreach(var frame in NativeGpuExportService.ParityFrames(visible,width,height))result.Add(frame);
        }
        if(result.Count>NativeGpuExportService.MaximumParitySamples)
            throw new NotSupportedException("Resident motion witnesses exceed bounded parity budget.");
        return result.ToArray();
    }

    // Independent parity sampling/probe list. The actual root and child
    // stages are constructed separately by GpuCompositePlan.
    internal static RenderSequence Admission(RenderSequence scene, int width, int height)
    {
        var root = Root(scene, width, height);
        var children = scene.Clips.Where(c => c.NestedSequence?.TransparentComposition == true)
            .SelectMany(parent => parent.NestedSequence!.Clips.Select(c =>
            {
                var start = parent.Start + c.Start - parent.SourceIn;
                var begin = Math.Max(parent.Start, start);
                var end = Math.Min(parent.Start + parent.Duration, start + c.Duration);
                var skipped = begin - start;
                return c with { Start = begin, Duration = Math.Max(0, end - begin),
                    TrackIndex = parent.TrackIndex,
                    Keyframes = c.Keyframes.Select(k => k with { Time = k.Time - skipped }).ToArray(),
                    MaskLocalStart = c.MaskLocalStart + skipped,
                    MaskTimelineDuration = c.FullMaskDuration,
                    VideoFadeLead = c.VideoFadeLead + skipped,
                    VideoFadeOutAt = c.VideoFadeOutAt ?? c.Duration - c.VideoFadeOut };
            }).Where(c => c.Duration > 1e-8));
        // Probe even fully trimmed-out child sources because the native
        // topology deliberately remains fixed over a live edit. Zero-length
        // stages are not parity witnesses; the caller probes original leaves.
        return root with { Clips = root.Clips.Concat(children).ToArray() };
    }
}
