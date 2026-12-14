using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Prepared opaque native cache plan and its read leases.
/// All original media and cache tiles remain immutable while the GPU
/// compositor owns the plan. Audio stays on the original sequence.</summary>
internal sealed class NativeCachePlayback : IDisposable
{
    private readonly List<FileStream> _files = new();
    private readonly BackgroundPreviewCache _cache;
    private readonly long _generation, _contentRevision;
    private readonly BackgroundPreviewCache.Segment[] _tiles;
    internal GpuCompositePlan Plan { get; private set; } = null!;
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
        RenderSequence original, CancellationToken token)
    {
        var tiles = cache.NativePlaybackTiles(original, out var generation, out var revision);
        var result = new NativeCachePlayback(cache, generation, revision, tiles);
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
            var prepared = new RenderSequence(clips, original.DurationSeconds, original.Settings,
                Tracks: TimelineTrack.Defaults(), ColourSettings: new ColourManagementSettings());
            result.Plan = GpuCompositePlan.Build(prepared, media, preparedByFfmpeg: true, exactFramePlayback: true);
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
