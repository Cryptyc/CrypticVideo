using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Leases verified video-only Main10 tiles. Frame-aligned requested
/// ranges select cached plans; uncovered frames select the original live plan.</summary>
internal sealed class NativeHdrCachePlayback : IDisposable
{
    private readonly BackgroundPreviewCache _cache;
    private readonly BackgroundPreviewCache.Segment[] _tiles;
    private readonly long _generation, _revision;
    private readonly List<FileStream> _files = new();
    private bool _disposed;
    private sealed record Span(int First,int End,GpuCompositePlan Plan);
    private readonly List<Span> _spans=new();
    private SequenceFrameRate _rate=SequenceFrameRate.Fps30;
    private GpuCompositePlan? _live;
    internal GpuCompositePlan Plan { get; private set; } = null!;
    internal bool IsCurrent => !_disposed && _cache.HdrInspectionCurrent(_generation, _revision, _tiles);

    private NativeHdrCachePlayback(BackgroundPreviewCache cache,
        BackgroundPreviewCache.Segment[] tiles, long generation, long revision)
    {
        _cache=cache; _tiles=tiles; _generation=generation; _revision=revision;
    }

    internal static async Task<NativeHdrCachePlayback?> PrepareAsync(BackgroundPreviewCache cache,
        RenderSequence original, int width, int height, CancellationToken token,
        IReadOnlyList<MediaAsset> originalMedia)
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
            result._rate=original.FrameRate;
            var ranges=cache.ManualRanges.ToArray();
            var total=SequenceTimecode.VideoFrameCount(original.DurationSeconds,original.FrameRate);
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
                var clip=new RenderClip("Native HDR cached tile",tile.FilePath,2,
                    SequenceTimecode.SecondsAt(tile.StartFrame,tile.Rate),
                    SequenceTimecode.SecondsAt(tile.FrameCount,tile.Rate),0,
                    new ClipEffects(),false,false,"",Array.Empty<ClipKeyframe>(),
                    VideoTransitionKind.None,0,0,AudioTransitionKind.None,0,0,
                    ColourInfo:asset.ColourInfo);
                var range=ranges.Single(r=>r.ContainsTile(tile.StartFrame/BackgroundPreviewCache.SegmentFrames,original.FrameRate));
                var first=Math.Max(tile.StartFrame,range.FirstFrame);
                var end=Math.Min(tile.StartFrame+tile.FrameCount,range.EndFrame);
                if(first>=end)continue;
                clip=clip with {Start=SequenceTimecode.SecondsAt(first,tile.Rate),
                    Duration=SequenceTimecode.SecondsAt(end-first,tile.Rate),
                    SourceIn=SequenceTimecode.SecondsAt(first-tile.StartFrame,tile.Rate)};
                var sequence=new RenderSequence(new[]{clip},original.DurationSeconds,original.Settings,
                    Tracks:TimelineTrack.Defaults(),ColourSettings:original.ColourSettings);
                result._spans.Add(new Span(first,end,GpuCompositePlan.BuildHdrMonitor(sequence,new[]{asset},width,height)));
            }
            result._spans.Sort((a,b)=>a.First.CompareTo(b.First));
            if(result._spans.Count==0)throw new NotSupportedException("No usable HDR tile intervals.");
            var cursor=0;
            bool complete=true;
            foreach(var span in result._spans)
            {
                if(span.First!=cursor)complete=false;
                cursor=span.End;
            }
            if(!complete || cursor!=total)
                result._live=GpuCompositePlan.BuildHdrMonitor(original,originalMedia,width,height);
            // Reject excess capacity before mounting a viewer, never switch
            // swapchains at a playback deadline. Caller falls back to live.
            result.Plan=GpuCompositePlan.CombineHdrCache(result._live,result._spans.Select(s=>s.Plan).ToArray());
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
