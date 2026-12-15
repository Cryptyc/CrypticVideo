using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Leases verified, video-only Main10 tiles for a bounded complete
/// sequence. Partial coverage remains live until HDR rolling handoffs are qualified.</summary>
internal sealed class NativeHdrCachePlayback : IDisposable
{
    private readonly BackgroundPreviewCache _cache;
    private readonly BackgroundPreviewCache.Segment[] _tiles;
    private readonly long _generation, _revision;
    private readonly List<FileStream> _files = new();
    private bool _disposed;
    internal GpuCompositePlan Plan { get; private set; } = null!;
    internal bool IsCurrent => !_disposed && _cache.HdrInspectionCurrent(_generation, _revision, _tiles);

    private NativeHdrCachePlayback(BackgroundPreviewCache cache,
        BackgroundPreviewCache.Segment[] tiles, long generation, long revision)
    {
        _cache=cache; _tiles=tiles; _generation=generation; _revision=revision;
    }

    internal static async Task<NativeHdrCachePlayback?> PrepareAsync(BackgroundPreviewCache cache,
        RenderSequence original, int width, int height, CancellationToken token)
    {
        var tiles=cache.HdrInspectionTiles(original,out var generation,out var revision);
        if (tiles.Length==0) return null;
        var result=new NativeHdrCachePlayback(cache,tiles,generation,revision);
        try
        {
            foreach (var path in tiles.SelectMany(t=>t.Inputs.Select(i=>i.Path).Append(t.FilePath))
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                result._files.Add(new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1));
            }
            var media=new List<MediaAsset>();
            var clips=new List<RenderClip>();
            var batch=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            var profile=original.ColourSettings?.WorkingSpace ?? VideoColourSpace.Rec709;
            foreach(var tile in tiles)
            {
                token.ThrowIfCancellationRequested();
                if (!tile.Inputs.All(s=>s==BackgroundPreviewCache.InputStamp.Read(s.Path)) ||
                    !string.Equals(await RenderingFidelitySourceIdentity.FingerprintPathsAsync(
                        tile.Inputs.Select(s=>s.Path),true,token,batch).ConfigureAwait(false),
                        tile.ContentIdentity,StringComparison.Ordinal) || !IntermediateManifest.Verify(tile,token))
                    throw new InvalidDataException("HDR cache content verification failed.");
                var asset=await FfmpegMediaService.ProbeAsync(tile.FilePath,token).ConfigureAwait(false);
                if (!asset.HasVideo || asset.HasAudio || asset.Width!=tile.Width || asset.Height!=tile.Height ||
                    asset.VideoCodec!="hevc" || asset.PixelFormat!="yuv420p10le" ||
                    asset.ColourInfo.Profile!=profile || !GpuCompositePlan.SupportsHdrSource(asset.ColourInfo) ||
                    !double.IsFinite(asset.FramesPerSecond) || Math.Abs(asset.FramesPerSecond-tile.Fps)>.001 ||
                    !double.IsFinite(asset.DurationSeconds) ||
                    Math.Abs(asset.DurationSeconds-tile.FrameCount/tile.Fps)>1/tile.Fps)
                    throw new InvalidDataException("Unexpected HDR cache video format.");
                media.Add(asset);
                clips.Add(new RenderClip("Native HDR cached tile",tile.FilePath,2,
                    SequenceTimecode.SecondsAt(tile.StartFrame,tile.Rate),
                    SequenceTimecode.SecondsAt(tile.FrameCount,tile.Rate),0,
                    new ClipEffects(),false,false,"",Array.Empty<ClipKeyframe>(),
                    VideoTransitionKind.None,0,0,AudioTransitionKind.None,0,0,
                    ColourInfo:asset.ColourInfo));
            }
            var sequence=new RenderSequence(clips,original.DurationSeconds,original.Settings,
                Tracks:TimelineTrack.Defaults(),ColourSettings:original.ColourSettings);
            result.Plan=GpuCompositePlan.BuildHdrMonitor(sequence,media,width,height);
            token.ThrowIfCancellationRequested();
            if (!result.IsCurrent) throw new OperationCanceledException("HDR cache changed during preparation.");
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed=true;
        foreach(var file in _files) file.Dispose();
        _files.Clear();
    }
}
