using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Leases verified video-only Main10 tiles. Frame-aligned requested
/// ranges select cached plans; uncovered frames select live HDR when eligible or software otherwise.</summary>
internal sealed class NativeHdrCachePlayback : IDisposable, INativePreviewSchedule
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
    private NativeCachePlayback.Span[] _schedule=Array.Empty<NativeCachePlayback.Span>();
    internal bool UsesSoftwareFallback => _schedule.Any(s=>s.Plan is null);
    public NativeCachePlayback.Span? SpanAtFrame(long frame)=>_schedule.FirstOrDefault(s=>frame>=s.First && frame<s.End);
    internal bool Covers(double time)=>SpanAtFrame(SequenceTimecode.FrameAt(time,_rate))?.Plan is not null;
    internal GpuCompositePlan Plan { get; private set; } = null!;
    internal bool IsCurrent => !_disposed && _cache.HdrInspectionCurrent(_generation, _revision, _tiles);

    private NativeHdrCachePlayback(BackgroundPreviewCache cache,
        BackgroundPreviewCache.Segment[] tiles, long generation, long revision)
    {
        _cache=cache; _tiles=tiles; _generation=generation; _revision=revision;
    }

    internal static async Task<NativeHdrCachePlayback?> PrepareAsync(BackgroundPreviewCache cache,
        RenderSequence original, int width, int height, CancellationToken token,
        IReadOnlyList<MediaAsset> originalMedia,double playhead=0)
    {
        var tiles=cache.HdrInspectionTiles(original,out var generation,out var revision);
        if (tiles.Length==0) return null;
        // Keep the persistent stage table bounded. Prefer tiles around
        // the current editing position rather than reject all coverage.
        long current=SequenceTimecode.FrameAt(playhead,original.FrameRate);
        tiles=tiles.OrderBy(t=>Math.Max(0,Math.Max(t.StartFrame-current,current-(t.StartFrame+t.FrameCount-1))))
            .Take(GpuCompositePlan.MaximumVideoSources).OrderBy(t=>t.StartFrame).ToArray();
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
            {
                try {result._live=GpuCompositePlan.BuildHdrMonitor(original,originalMedia,width,height);}
                catch(NotSupportedException) {result._live=null;}
            }
            var cachedPlans=result._spans.Select(s=>s.Plan).ToArray();
            try {result.Plan=GpuCompositePlan.CombineHdrCache(result._live,cachedPlans);}
            catch(NotSupportedException) when(result._live is not null)
            {
                result._live=null;
                result.Plan=GpuCompositePlan.CombineHdrCache(null,cachedPlans);
            }
            // The producer uses exact half-open spans. Gaps without an
            // eligible live HDR graph are canonical colour-managed SDR.
            result._schedule=BuildSchedule(total,result._spans.Select(s=>(s.First,s.End)),
                result.Plan,result._live is not null);
            token.ThrowIfCancellationRequested();
            if (!result.IsCurrent) throw new OperationCanceledException("HDR cache changed during preparation.");
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal static NativeCachePlayback.Span[] BuildSchedule(int total,
        IEnumerable<(int First,int End)> intervals,GpuCompositePlan plan,bool hasLive)
    {
        if(total<=0)throw new ArgumentOutOfRangeException(nameof(total));
        var schedule=new List<NativeCachePlayback.Span>();
        int cursor=0;
        foreach(var span in intervals.OrderBy(s=>s.First))
        {
            if(span.First<cursor || span.End<=span.First || span.End>total)
                throw new ArgumentException("HDR cache intervals must be disjoint and bounded.");
            if(cursor<span.First)schedule.Add(new(cursor,span.First,hasLive?plan:null,false));
            schedule.Add(new(span.First,span.End,plan,true));
            cursor=span.End;
        }
        if(cursor<total)schedule.Add(new(cursor,total,hasLive?plan:null,false));
        return schedule.ToArray();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed=true;
        foreach(var file in _files) file.Dispose();
        _files.Clear();
    }
}
