using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Prepared opaque native cache plan and its read leases.
/// All original media and cache tiles remain immutable while the GPU
/// compositor owns the plan. Audio stays on the original sequence.</summary>
internal interface INativePreviewSchedule
{
    NativeCachePlayback.Span? SpanAtFrame(long frame);
}

internal sealed class NativeCachePlayback : IDisposable, INativePreviewSchedule
{
    private readonly List<FileStream> _files = new();
    private readonly BackgroundPreviewCache _cache;
    private readonly long _generation, _contentRevision;
    private readonly BackgroundPreviewCache.Segment[] _tiles;
    internal sealed record Span(int First, int End, GpuCompositePlan? Plan, bool Cached);
    private Span[] _spans = Array.Empty<Span>();
    private SequenceFrameRate _rate = SequenceFrameRate.Fps30;
    internal GpuCompositePlan Plan { get; private set; } = null!;
    internal IReadOnlyList<Span> Spans => _spans;

    internal bool UsesSoftwareFallback => _spans.Any(s => s.Plan is null);

    NativeCachePlayback.Span? INativePreviewSchedule.SpanAtFrame(long frame)=>SpanAtFrame(frame);

    internal Span? SpanAtFrame(long frame)
    {
        int lo = 0, hi = _spans.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2;
            var span = _spans[mid];
            if (frame < span.First) hi = mid - 1;
            else if (frame >= span.End) lo = mid + 1;
            else return span;
        }
        return null;
    }

    internal GpuCompositePlan? PlanAt(double time)
    {
        var frame = SequenceTimecode.FrameAt(Math.Max(0, time), _rate);
        return SpanAtFrame(frame)?.Plan;
    }
    internal (GpuCompositePlan Plan, double Boundary)? UpcomingBoundary(double time)
    {
        var frame = SequenceTimecode.FrameAt(Math.Max(0, time), _rate);
        var next = _spans.FirstOrDefault(s => s.First > frame && s.Plan is not null);
        return next is not null && next.First - frame <= Math.Ceiling(_rate.Value * 2)
            ? (next.Plan!, SequenceTimecode.SecondsAt(next.First, _rate)) : null;
    }
    internal GpuCompositePlan? UpcomingPlan(double time) => UpcomingBoundary(time)?.Plan;
    internal bool IsCurrent => _cache.NativePlaybackCurrent(_generation, _contentRevision, _tiles);

    private NativeCachePlayback(BackgroundPreviewCache cache, long generation,
        long contentRevision, BackgroundPreviewCache.Segment[] tiles)
    {
        _cache = cache;
        _generation = generation;
        _contentRevision = contentRevision;
        _tiles = tiles;
    }

    internal static async Task<NativeCachePlayback> PrepareAsync(BackgroundPreviewCache cache,
        RenderSequence original, CancellationToken token,
        IReadOnlyList<MediaAsset>? originalMedia = null, double playhead = 0)
    {
        var tiles = cache.NativePlaybackTiles(original, out var generation, out var revision);
        var result = new NativeCachePlayback(cache, generation, revision, tiles);
        var ranges = cache.ManualRanges.ToArray();
        result._rate = original.FrameRate;
        try
        {
            foreach (var path in tiles.SelectMany(s => s.Inputs.Select(i => i.Path)
                .Append(s.FilePath)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                result._files.Add(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1));
            }
            var batch = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var media = new List<MediaAsset>();
            var clips = new List<RenderClip>();
            foreach (var tile in tiles)
            {
                token.ThrowIfCancellationRequested();
                if (!tile.Inputs.All(stamp => stamp == BackgroundPreviewCache.InputStamp.Read(stamp.Path)) ||
                    !string.Equals(await RenderingFidelitySourceIdentity.FingerprintPathsAsync(
                        tile.Inputs.Select(s => s.Path), true, token, batch).ConfigureAwait(false),
                        tile.ContentIdentity, StringComparison.Ordinal))
                    throw new IOException("A source changed after rendering. Revalidate the pre-render.");
                if (!IntermediateManifest.Verify(tile, token))
                    throw new InvalidDataException("Native cache payload failed content verification.");
                var asset = await FfmpegMediaService.ProbeAsync(tile.FilePath, token).ConfigureAwait(false);
                if (!asset.HasVideo || asset.HasAudio || asset.Width != 960 || asset.Height != 540 ||
                    asset.VideoCodec != "h264" || asset.PixelFormat != "yuv420p" ||
                    asset.ColourInfo.Profile != VideoColourSpace.Rec709 ||
                    asset.ColourInfo.FullRange || asset.ColourInfo.Rgb ||
                    !double.IsFinite(asset.FramesPerSecond) ||
                    Math.Abs(asset.FramesPerSecond - tile.Fps) > .001 ||
                    !double.IsFinite(asset.DurationSeconds) ||
                    Math.Abs(asset.DurationSeconds - tile.FrameCount / tile.Fps) > 1 / tile.Fps)
                    throw new InvalidDataException("Cached GPU playback stream has an unexpected format.");
                media.Add(asset);
                clips.Add(new RenderClip("Native cached timeline tile", tile.FilePath, 2,
                    SequenceTimecode.SecondsAt(tile.StartFrame, tile.Rate),
                    SequenceTimecode.SecondsAt(tile.FrameCount, tile.Rate), 0,
                    new ClipEffects(), false, false, "", Array.Empty<ClipKeyframe>(),
                    VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0,
                    ColourInfo: asset.ColourInfo));
            }
            // Keep full source-local clocks in live spans. Do not slice or
            // rebase effect/keyframe timing at cached/live boundaries.
            var rate = original.FrameRate;
            int total = SequenceTimecode.VideoFrameCount(original.DurationSeconds, rate);
            var visible = original.Clips.Where(c => !c.IsAudio &&
                (original.Tracks is null || c.TrackIndex < 0 ||
                 c.TrackIndex >= original.Tracks.Count || original.Tracks[c.TrackIndex].Visible)).ToArray();
            var cuts = new SortedSet<int> { 0, total };
            var cached = new List<(int First, int End, GpuCompositePlan Plan)>();
            for (int i = 0; i < tiles.Length; ++i)
            {
                var tile = tiles[i];
                var range = ranges.SingleOrDefault(r => r.ContainsTile(tile.StartFrame / BackgroundPreviewCache.SegmentFrames, rate))
                    ?? throw new OperationCanceledException("Native cache range changed.");
                int first = Math.Max(tile.StartFrame, range.FirstFrame);
                int end = Math.Min(tile.StartFrame + tile.FrameCount, range.EndFrame);
                if (first >= end) continue;
                var prepared = new RenderSequence(new[] { clips[i] }, original.DurationSeconds,
                    original.Settings, Tracks: TimelineTrack.Defaults(), ColourSettings: new ColourManagementSettings());
                cached.Add((first, end, GpuCompositePlan.Build(prepared, new[] { media[i] },
                    preparedByFfmpeg: true, exactFramePlayback: true)));
                cuts.Add(first); cuts.Add(end);
            }
            if (cached.Count == 0) throw new NotSupportedException("No requested cache frames are ready.");
            foreach (var clip in visible)
            {
                // Unaligned live edits retain their continuous-clock
                // semantics; switching uses the first frame at/after a cut.
                cuts.Add(Math.Clamp(SequenceTimecode.VideoFrameCount(clip.Start, rate), 0, total));
                cuts.Add(Math.Clamp(SequenceTimecode.VideoFrameCount(clip.Start + clip.Duration, rate), 0, total));
            }
            if (cuts.Count > 8193) throw new NotSupportedException("Rolling GPU plan exceeds 8192 edit spans.");
            var boundaries = cuts.ToArray();
            var spans = new List<Span>();
            var liveMedia = originalMedia ?? Array.Empty<MediaAsset>();
            var livePlans = new Dictionary<string, GpuCompositePlan?>();
            for (int i = 0; i + 1 < boundaries.Length; ++i)
            {
                token.ThrowIfCancellationRequested();
                int first = boundaries[i], end = boundaries[i + 1];
                var ready = cached.FirstOrDefault(c => c.First <= first && c.End >= end);
                GpuCompositePlan? plan;
                bool isCached = ready.Plan is not null;
                if (isCached) plan = ready.Plan!;
                else
                {
                    var time = SequenceTimecode.SecondsAt(first, rate);
                    var active = visible.Select((clip, index) => (clip, index))
                        .Where(c => c.clip.Start <= time + 1e-9 &&
                            c.clip.Start + c.clip.Duration > time + 1e-9).ToArray();
                    if (active.Length == 0)
                    {
                        // A cached tile is opaque black wherever the
                        // canonical timeline is empty; otherwise its sole
                        // stage is inactive. No artificial media source.
                        plan = null;
                    }
                    else
                    {
                        var key = string.Join(",", active.Select(c => c.index));
                        if (!livePlans.TryGetValue(key, out var live))
                        {
                            try
                            {
                                var liveSequence = original with
                                { Clips = active.Select(c => c.clip).ToArray() };
                                // A rolling source rebind discards history. Until
                                // history reconstruction is qualified, let the
                                // canonical software graph own clock-sensitive spans.
                                live = TemporalVideoHistory.HasClockEffects(liveSequence)
                                    ? null : GpuCompositePlan.Build(liveSequence, liveMedia);
                            }
                            catch (Exception ex) when (ex is NotSupportedException or ArgumentException or InvalidOperationException)
                            { live = null; }
                            livePlans.Add(key, live);
                        }
                        plan = live;
                    }
                }
                if (spans.Count > 0 && ReferenceEquals(spans[^1].Plan, plan) &&
                    spans[^1].Cached == isCached)
                    spans[^1] = spans[^1] with { End = end };
                else spans.Add(new(first, end, plan, isCached));
            }
            // Lock actual live video inputs too, before any native open.
            var held = result._files.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var path in spans.Where(s => s.Plan is not null).SelectMany(s => s.Plan!.SourcePaths)
                .Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                if (held.Add(Path.GetFullPath(path)))
                    result._files.Add(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1));
            }
            result._spans = spans.ToArray();
            result.Plan = result.PlanAt(playhead) ?? result._spans.First(s => s.Cached).Plan!;
            token.ThrowIfCancellationRequested();
            if (!result.IsCurrent)
                throw new OperationCanceledException("Pre-render ownership changed.");
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    public void Dispose()
    {
        foreach (var file in _files) file.Dispose();
        _files.Clear();
    }
}
