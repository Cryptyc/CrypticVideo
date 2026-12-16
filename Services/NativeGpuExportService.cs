using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Bounded parity proof witnesses reported by actual native rendering.</summary>
internal sealed class FlowParityWitnesses
{
    internal const int EventBytes=24,StageBytes=872,WireBytes=StageBytes*GpuCompositePlan.MaximumStages;
    private readonly record struct Event(uint Kind,long Lower,long Upper);
    private sealed class Stage
    {
        internal readonly long[] First=Enumerable.Repeat(-1L,6).ToArray(),Last=Enumerable.Repeat(-1L,6).ToArray();
        internal uint Previous;
        internal HashSet<Event> Events=new();
    }
    private readonly Stage[] _stages=Enumerable.Range(0,GpuCompositePlan.MaximumStages).Select(_=>new Stage()).ToArray();
    private readonly SortedSet<long> _mandatory=new();
    private long _index=-1;
    // Compatibility helper for simple condition tests; real wire packets include exact PTS identities.
    internal void Observe(long index,byte flags)
    {
        var wire=new byte[WireBytes];wire[0]=flags;Observe(index,wire);
    }
    internal void Observe(long index,ReadOnlySpan<byte> packet)
    {
        if(index!=_index+1 || packet.Length!=WireBytes)throw new InvalidDataException("Invalid optical flow witness sequence.");
        for(int stageIndex=0;stageIndex<_stages.Length;stageIndex++)
        {
            var data=packet.Slice(stageIndex*StageBytes,StageBytes);
            uint flags=System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data);
            uint count=System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            if((flags&~63u)!=0 || count>36)throw new InvalidDataException("Invalid optical flow witness stage.");
            var events=new HashSet<Event>();
            for(int k=0;k<count;k++)
            {
                var e=data.Slice(8+k*EventBytes,EventBytes);
                long lower=System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(e);
                long upper=System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(e[8..]);
                uint kind=System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(e[16..]);
                if(kind is not (2 or 4 or 32) || (flags&kind)==0 ||
                    !double.IsFinite(BitConverter.Int64BitsToDouble(lower)) ||
                    !double.IsFinite(BitConverter.Int64BitsToDouble(upper)))
                    throw new InvalidDataException("Invalid optical flow event.");
                events.Add(new(kind,lower,upper));
            }
            var stage=_stages[stageIndex];
            for(int bit=0;bit<6;bit++)if((flags&(1u<<bit))!=0)
            {
                if(stage.First[bit]<0)stage.First[bit]=index;
                stage.Last[bit]=index;
            }
            if(((stage.Previous^flags)&(2|4|32))!=0 || !stage.Events.SetEquals(events))
            {
                if(index>0)_mandatory.Add(index-1);
                _mandatory.Add(index);
            }
            stage.Previous=flags;stage.Events=events;
        }
        _index=index;
        if(_mandatory.Count>NativeGpuExportService.MaximumParitySamples)
            throw new NotSupportedException("Rendered optical flow boundaries exceed parity budget.");
    }
    internal long[] Merge(IEnumerable<long> structural,long count)
    {
        if(_index!=count-1)throw new InvalidDataException("Incomplete optical flow witness stream.");
        var all=new SortedSet<long>(structural);
        foreach(long f in _stages.SelectMany(s=>s.First.Concat(s.Last)).Concat(_mandatory))if(f>=0 && f<count)all.Add(f);
        if(all.Count>NativeGpuExportService.MaximumParitySamples)
            throw new NotSupportedException("Rendered optical flow witnesses exceed parity budget.");
        return all.ToArray();
    }
}

/// <summary>Experimental Windows native delivery. Only a tiny cut classifier
/// result is read back for optical-flow proof; decoded video stays on GPU.
/// FFmpeg remains the authoritative muxer and independent parity reference.</summary>
internal static class NativeGpuExportService
{
    internal const string OptInVariable = "CRYPTICVIDEO_EXPERIMENTAL_NATIVE_GPU_EXPORT";
    internal const int MaximumParitySamples = 32;
    private const long InMemoryParityLimit=64L*1024*1024;
    internal const string HdrOptInVariable = "CRYPTICVIDEO_EXPERIMENTAL_NATIVE_HDR_EXPORT";
    private static readonly SemaphoreSlim NativeSession = new(1, 1);

    internal static bool Enabled => string.Equals(
        Environment.GetEnvironmentVariable(OptInVariable), "1", StringComparison.Ordinal);

    // Deliberately narrower than the viewer. In particular don't flatten
    // a 10-bit source into the preview's BGRA8 texture or change the meaning
    // of an explicitly chosen encoder / professional delivery.
    internal static bool SupportsSettings(RenderSequence sequence, ExportSettings settings,
        bool background)
    {
        var working = sequence.ColourSettings?.WorkingSpace ?? VideoColourSpace.Rec709;
        var hdr = VideoColourManagement.Hdr(working);
        if (hdr && (!string.Equals(Environment.GetEnvironmentVariable(HdrOptInVariable), "1", StringComparison.Ordinal) ||
            settings.Codec != ExportVideoCodec.Hevc || settings.OutputColour != working)) return false;
        try
        {
            if (NativeMotionResidentPlan.Enabled && NativeMotionResidentPlan.HasGroups(sequence))
                sequence = NativeMotionResidentPlan.Admission(sequence, settings.Width, settings.Height);
            else
            {
                sequence = NativeMotionCompositionPlan.Flatten(sequence, allowHdrSingleLayer: hdr);
                if (hdr) sequence = NativeHdrNestedPlan.Flatten(sequence);
            }
        }
        catch (NotSupportedException) { return false; }
        if (background || !Enum.IsDefined(settings.AudioLayout) || settings.Format != ProfessionalExportFormat.Mp4 ||
            settings.Mode is not (ExportEncoderMode.Automatic or ExportEncoderMode.HardwareOnly) ||
            settings.Codec is not (ExportVideoCodec.H264 or ExportVideoCodec.Hevc or ExportVideoCodec.Av1) ||
            settings.OutputColour != working || settings.SdrPreview ||
            settings.TwoPass || settings.SubtitleFile is not null || settings.SubtitleSrtText is not null ||
            settings.CaptionDelivery != SubtitleDeliveryMode.BurnIn ||
            settings.Width is < 128 or > 3840 || settings.Height is < 128 or > 2160 ||
            (settings.Width & 1) != 0 || (settings.Height & 1) != 0 ||
            !SequenceSettings.IsValid(sequence.Settings) ||
            !sequence.FrameRate.IsValid ||
            sequence.Clips.Any(c => c.NestedSequence is not null || c.PreviewVideoPath is not null ||
                (!c.IsAudio && !c.IsAdjustmentLayer &&
                    (hdr ? (c.IsStillImage ? !GpuCompositePlan.SupportsHdrStill(c) : !GpuCompositePlan.SupportsHdrSource(c.ColourInfo)) :
                    c.ColourInfo is { } colour && (colour.BitDepth != 8 ||
                        colour.Profile != working ||
                        (!c.IsStillImage && (colour.FullRange || colour.Rgb)))))))
            return false;

        return HasExactVideoEdits(sequence) &&
            sequence.Clips.Where(c => !c.IsAudio).All(c =>
                c.SoftwareEffectStack is null &&
                Math.Abs(c.SoftwareEffectTimeOffset) <= 1e-8 &&
                // The HLSL evaluator applies fade constants even for
                // None, whereas the production graph ignores them.
                (c.VideoTransition != VideoTransitionKind.None ||
                    (c.VideoFadeIn == 0 && c.VideoFadeOut == 0)));
    }

    internal static bool HasExactVideoEdits(RenderSequence sequence) =>
        sequence.FrameRate.IsValid && sequence.DurationSeconds>0 &&
        IsFrameAligned(sequence.DurationSeconds,sequence.FrameRate) &&
        sequence.Clips.Where(c=>!c.IsAudio).All(c=>
            IsFrameAligned(c.Start,sequence.FrameRate) && c.Duration>0 &&
            IsFrameAligned(c.Duration,sequence.FrameRate) &&
            (c.IsStillImage || c.IsAdjustmentLayer || (GpuOpticalFlowTiming.Enabled && GpuOpticalFlowTiming.WantsFlow(c)) || IsFrameAligned(c.SourceIn,sequence.FrameRate)));

    internal static bool HasExactVideoCadence(MediaAsset asset, SequenceFrameRate rate) =>
        asset.HasVideo && asset.RotationDegrees==0 && asset.VariableFrameCadence==false &&
        double.IsFinite(asset.FramesPerSecond) && double.IsFinite(asset.NominalFramesPerSecond) &&
        Math.Abs(asset.FramesPerSecond-rate.Value)<=.001 &&
        Math.Abs(asset.NominalFramesPerSecond-rate.Value)<=.001;

    internal static bool IsFrameAligned(double seconds, SequenceFrameRate rate)
    {
        var frames = seconds * rate.Value;
        return double.IsFinite(frames) && frames >= 0 &&
            frames <= int.MaxValue && Math.Abs(frames - Math.Round(frames)) <= 1e-5;
    }

    internal static bool ShouldTry(RenderSequence sequence, ExportSettings settings, bool background) =>
        Enabled && GpuWorkloadAdmission.Shared.NativeGpuAllowed &&
        NativeGpuDecoder.IsInstalled && SupportsSettings(sequence, settings, background);

    internal static long FrameCount(RenderSequence sequence) =>
        SequenceTimecode.FrameAt(sequence.DurationSeconds, sequence.FrameRate);

    // Cover the entire timeline, both sides of each edit boundary and
    // animated effect/transition points. Never silently truncate coverage
    // when the bounded validation budget cannot represent the timeline.
    internal static long[] ParityFrames(RenderSequence sequence, int outputWidth = 0, int outputHeight = 0)
    {
        var count = FrameCount(sequence);
        var rate = sequence.FrameRate;
        if (count <= 0 || !rate.IsValid) throw new ArgumentOutOfRangeException(nameof(sequence));
        var samples = new SortedSet<long>();
        var optionalMaskSamples = new List<(long Frame, long Span)>();
        var matteWitnesses=new List<(long Frame,double Score)>();
        void Add(long frame)
        {
            if (frame >= 0 && frame < count)
                samples.Add(frame);
        }
        long Frame(double time) => checked((long)Math.Round(time * rate.Value));
        void Around(double time)
        {
            if (!double.IsFinite(time) || time < 0 || time > sequence.DurationSeconds) return;
            var frame = Frame(time);
            Add(frame - 1); Add(frame); Add(frame + 1);
        }
        Add(0); Add(1); Add(count / 4); Add(count / 2);
        Add(count - 1 - count / 4); Add(count - 2); Add(count - 1);
        foreach (var clip in sequence.Clips.Where(c => !c.IsAudio &&
                     (sequence.Tracks is null || c.TrackIndex < 0 ||
                      c.TrackIndex >= sequence.Tracks.Count ||
                      sequence.Tracks[c.TrackIndex].Visible)))
        {
            Around(clip.Start); Around(clip.Start + clip.Duration);
            Add(Frame(clip.Start + clip.Duration / 2));
            if (clip.TimeRemap.Enabled && clip.TimeRemap.FrameInterpolation==TimeRemapInterpolation.OpticalFlow)
            {
                foreach(var key in clip.TimeRemap.SpeedPoints)
                {
                    double local=key.Time-clip.TimeRemap.CurveOffsetSeconds;
                    if(local>=0 && local<clip.Duration)Around(clip.Start+local);
                }
                // Sample consecutive output timestamps around the beginning,
                // middle and end. Never infer source phase from the sequence lattice.
                long start=Frame(clip.Start), length=Frame(clip.Duration);
                foreach(long anchor in new[]{0L,length/2,Math.Max(0,length-3)})
                    for(long j=anchor;j<Math.Min(length,anchor+3);j++) Add(start+j);
            }
            // FadeLead is the number of authored seconds preceding the
            // retained window. Sample the actual visible fade intersection.
            void FadeWitness(double localStart, double length)
            {
                if(length <= 0) return;
                var a = Math.Max(0, localStart);
                var b = Math.Min(clip.Duration, localStart + length);
                if(b <= a) return;
                // Preserve the ordinary delivery witness budget for
                // untrimmed fades; clipped fades additionally sample their
                // retained boundaries where the original clock differs.
                if(clip.VideoFadeLead>0 || localStart<0 || localStart+length>clip.Duration+1e-8)
                {
                    Around(clip.Start+a);
                    Around(clip.Start+b);
                }
                Around(clip.Start + (a+b)/2);
            }
            if (clip.VideoTransition != VideoTransitionKind.None)
            {
                FadeWitness(-clip.VideoFadeLead, clip.VideoFadeIn);
                FadeWitness((clip.VideoFadeOutAt ?? (clip.Duration - clip.VideoFadeOut)) -
                    clip.VideoFadeLead, clip.VideoFadeOut);
            }
            foreach (var lane in clip.Keyframes.Where(k=>k.Property!=ClipKeyframeProperty.VolumeDb).GroupBy(k=>k.Property))
            {
                var keys=lane.OrderBy(k=>k.Time).ToArray();
                foreach(var key in keys)Around(clip.Start+key.Time);
                for(var i=1;i<keys.Length;i++)
                {
                    var left=keys[i-1];var right=keys[i];
                    if(left.Easing!=KeyframeEasing.Bezier)continue;
                    var start=Math.Max(0,left.Time);var end=Math.Min(clip.Duration,right.Time);
                    if(end<=start)continue;
                    // Compare asymmetric temporal curves inside each
                    // segment; endpoints alone cannot expose overshoot
                    // or wrong time inversion.
                    foreach(var fraction in new[]{.25,.5,.75})
                        Add(Frame(clip.Start+start+(end-start)*fraction));
                    foreach(var fraction in ClipKeyframeMath.BezierExtrema(left,right))
                    {
                        var time=left.Time+(right.Time-left.Time)*fraction;
                        if(time>=start&&time<=end)Around(clip.Start+time);
                    }
                }
            }
            foreach(var effect in (clip.SoftwareEffectStack??clip.Effects.EffectStack??Array.Empty<StackEffect>()).Where(e=>e.Enabled))
            {
                // The proof must cover all effect curves, including short
                // pulses between ordinary edit/transition samples.
                for(int slot=0;slot<=2;slot++)
                {
                    if(StackEffectAutomation.Keys(effect,slot) is not { Count: > 0 } keys)continue;
                    double offset=clip.SoftwareEffectStack is null?0:clip.SoftwareEffectTimeOffset;
                    foreach(var key in keys)
                        if(key.Time-offset>=0 && key.Time-offset<=clip.Duration)
                            Around(clip.Start+key.Time-offset);
                    for(int i=1;i<keys.Count;i++)
                    {
                        double begin=Math.Max(0,keys[i-1].Time-offset);
                        double end=Math.Min(clip.Duration,keys[i].Time-offset);
                        if(end>begin)Add(Frame(clip.Start+(begin+end)*.5));
                    }
                }
                if(StackEffectRules.IsTemporal(effect.Kind))
                {
                    int history=effect.Kind==StackEffectKind.MotionTrails?4:2;
                    for(int i=0;i<=history+1;i++)
                    {
                        long at=Frame(clip.Start)+i;
                        if(at<Frame(clip.Start+clip.Duration))Add(at);
                    }
                }
            }
            // Dense tracking is piecewise linear between its saved keys.
            // Keep authored boundaries, then split at the largest residual
            // against endpoint interpolation. The tolerance is expressed in
            // delivery pixels, not a fixed percentage of the number of keys.
            foreach (var mask in clip.Effects.Masks??Array.Empty<ClipMask>())
            {
                if (!mask.Enabled) continue;
                if(mask.DenseMatte is { } matte)
                {
                    var witnesses=DenseSubjectCodec.ParityWitnesses(matte).Where(w=>
                        w.Time>=clip.MaskLocalStart && w.Time<clip.MaskLocalStart+clip.Duration).ToArray();
                    foreach(var w in witnesses)
                    {
                        double time=clip.Start+w.Time-clip.MaskLocalStart;
                        if(w.Cut)Around(time);
                        else matteWitnesses.Add((Frame(time),w.Score));
                    }
                    if(witnesses.Length>0)
                    {
                        Add(Frame(clip.Start+witnesses[0].Time-clip.MaskLocalStart));
                        Add(Frame(clip.Start+witnesses[^1].Time-clip.MaskLocalStart));
                        foreach(double fraction in new[]{.25,.5,.75})
                            Add(Frame(clip.Start+witnesses[(int)Math.Round((witnesses.Length-1)*fraction)].Time-clip.MaskLocalStart));
                    }
                    if(samples.Count>MaximumParitySamples)
                        throw new NotSupportedException("Dense matte scene cuts exceed native parity witness budget.");
                    continue;
                }
                double shutter = mask.HasMotionBlur ? mask.MotionBlurSeconds / 2 : 0;
                double first = clip.MaskLocalStart - shutter;
                double last = clip.MaskLocalStart + clip.Duration + shutter;
                int rasterBound = clip.Fit == CanvasFit.Fill ? 8192 :
                    Math.Max(Math.Max(sequence.Settings.Width, sequence.Settings.Height),
                        Math.Max(outputWidth, outputHeight));
                double tolerance = 2d / Math.Max(1,rasterBound);
                void MaskAround(double time)
                {
                    if(time < first || time > last)return;
                    var local = time - clip.MaskLocalStart;
                    Around(clip.Start + Math.Clamp(local,0,clip.Duration));
                    if(shutter>0)
                    {
                        Around(clip.Start + Math.Clamp(local-shutter,0,clip.Duration));
                        Around(clip.Start + Math.Clamp(local+shutter,0,clip.Duration));
                    }
                    if(samples.Count>MaximumParitySamples)
                        throw new NotSupportedException("Mask motion exceeds the bounded native parity budget.");
                }
                void Dense(double[] times, Func<double,double[]> pose, IEnumerable<double> required,
                    Func<double[],double[],double[],double,double>? measure = null)
                {
                    if(times.Length==0)return;
                    // Include clipped endpoints, so a trimmed dense track
                    // with no authored point exactly at its boundary is
                    // still compared against the actual interpolated pose.
                    double start = Math.Max(first,times[0]), end = Math.Min(last,times[^1]);
                    if(start>end)return;
                    var candidates = times.Where(t=>t>=start && t<=end)
                        .Append(start).Append(end).Distinct().OrderBy(t=>t).ToArray();
                    var poses = candidates.Select(pose).ToArray();
                    if(poses.Any(v=>v.Any(x=>!double.IsFinite(x)) || v.Length!=poses[0].Length))
                        throw new NotSupportedException("Invalid mask motion for native parity.");
                    var chosen = new SortedSet<int>{0,candidates.Length-1};
                    foreach(var t in required)
                    {
                        int index=Array.BinarySearch(candidates,t);
                        if(index>=0)chosen.Add(index);
                    }
                    foreach(int index in chosen)MaskAround(candidates[index]);
                    var pending = new Stack<(int Left,int Right)>();
                    var anchors=chosen.ToArray();
                    for(int i=1;i<anchors.Length;i++)pending.Push((anchors[i-1],anchors[i]));
                    while(pending.Count>0)
                    {
                        var (left,right)=pending.Pop();
                        if(right-left<2)continue;
                        double worst=tolerance;
                        int split=-1;
                        for(int i=left+1;i<right;i++)
                        {
                            double u=(candidates[i]-candidates[left])/(candidates[right]-candidates[left]);
                            double error=0;
                            if(measure is not null)error=measure(poses[left],poses[right],poses[i],u);
                            else for(int k=0;k<poses[i].Length;k++)
                                error=Math.Max(error,Math.Abs(poses[i][k]-
                                    (poses[left][k]+(poses[right][k]-poses[left][k])*u)));
                            if(!double.IsFinite(error))error=double.PositiveInfinity;
                            if(error>worst){worst=error;split=i;}
                        }
                        if(split<0)continue;
                        chosen.Add(split);
                        MaskAround(candidates[split]);
                        pending.Push((left,split)); pending.Push((split,right));
                    }
                    // A perfectly linear path is not evidence of pixel
                    // parity. Add representative interior poses when
                    // there is room, without displacing mandatory edits.
                    anchors=chosen.ToArray();
                    for(int i=1;i<anchors.Length;i++)
                    {
                        double begin=Math.Max(0,candidates[anchors[i-1]]-clip.MaskLocalStart);
                        double finish=Math.Min(clip.Duration,candidates[anchors[i]]-clip.MaskLocalStart);
                        long span=Frame(finish-begin);
                        if(span>=6)
                            optionalMaskSamples.Add((Frame(clip.Start+(begin+finish)*.5),span));
                    }
                }

                var track=mask.Track??Array.Empty<MaskTrackPoint>();
                if(track.Count<=4)
                {
                    foreach(var point in track)MaskAround(point.Time);
                }
                else
                {
                    Dense(track.Select(k=>k.Time).ToArray(),t=>{
                        var centre=mask.CenterAt(t);return new[]{centre.X,centre.Y};
                    },Array.Empty<double>());
                }
                var keys=mask.PolygonKeys??Array.Empty<MaskPolygonKey>();
                var authored=keys.Where(k=>!k.Generated).Select(k=>k.Time).ToArray();
                foreach(double time in authored)MaskAround(time);
                if(keys.Any(k=>k.Generated))
                {
                    if(mask.Application==MaskApplication.CornerPin)
                    {
                        // Compare inverse projective maps rather than just
                        // their display contours. Coefficients interpolate
                        // linearly; the projected UV error does not.
                        Dense(keys.Select(k=>k.Time).ToArray(),t=>{
                            var h=CornerPinFilter.MapAt(mask,t);
                            return new[]{h.A,h.B,h.C,h.D,h.E,h.F,h.G,h.H};
                        },authored,ProjectiveResidual);
                    }
                    else Dense(keys.Select(k=>k.Time).ToArray(),t=>
                        mask.UntrackedVerticesAt(t).SelectMany(v=>new[]{
                            v.X,v.Y,v.X+v.InX,v.Y+v.InY,v.X+v.OutX,v.Y+v.OutY,v.EdgeFeather??mask.Feather
                        }).ToArray(),authored);
                }
            }
        }
        if (samples.Count > MaximumParitySamples)
            throw new NotSupportedException("Native export cannot cover all edit boundaries within its bounded parity budget.");
        foreach(var candidate in matteWitnesses.OrderByDescending(w=>w.Score).ThenBy(w=>w.Frame))
        {
            if(samples.Count>=MaximumParitySamples)break;
            Add(candidate.Frame);
        }
        foreach(var candidate in optionalMaskSamples.OrderByDescending(s=>s.Span).ThenBy(s=>s.Frame))
        {
            if(samples.Count>=MaximumParitySamples)break;
            Add(candidate.Frame);
        }
        return samples.ToArray();
    }

    // Real presentation witnesses supplement the structural parity samples.
    // A bounded packet window may begin at a preceding keyframe; only two
    // observed adjacent PTS can certify an interpolated output timestamp.
    internal static async Task<long[]> AddFlowWitnessesAsync(RenderSequence sequence,
        IReadOnlyList<MediaAsset> media,long[] structural,CancellationToken token)
    {
        if(!GpuOpticalFlowTiming.Enabled)return structural;
        var samples=new SortedSet<long>(structural);
        var rate=sequence.FrameRate;
        foreach(var clip in sequence.Clips.Where(GpuOpticalFlowTiming.WantsFlow))
        {
            token.ThrowIfCancellationRequested();
            var asset=media.FirstOrDefault(m=>string.Equals(m.FilePath,clip.SourcePath,StringComparison.OrdinalIgnoreCase));
            if(asset is null)continue;
            var info=Tool("ffprobe");
            Add(info,"-v","error","-select_streams","v:0","-show_entries","stream=start_time","-of","json",asset.FilePath);
            using var header=JsonDocument.Parse(await RunTextAsync(info,"Optical flow source origin",token,TimeSpan.FromSeconds(12)).ConfigureAwait(false));
            var streams=header.RootElement.GetProperty("streams");
            if(streams.GetArrayLength()!=1)throw new NotSupportedException("Cannot certify optical flow source clock.");
            var stream=streams[0];
            double origin=0;
            if(stream.TryGetProperty("start_time",out var startValue) &&
                double.TryParse(startValue.ToString(),NumberStyles.Float,CultureInfo.InvariantCulture,out var parsedOrigin))
                origin=parsedOrigin;
            var start=SequenceTimecode.FrameAt(clip.Start,rate);
            var length=SequenceTimecode.FrameAt(clip.Duration,rate);
            foreach(long anchor in new[]{0L,length/2,Math.Max(0,length-12)}.Distinct())
            {
                var targets=Enumerable.Range(0,(int)Math.Min(12,length-anchor)).Select(j=>
                {
                    long index=anchor+j;
                    var local=SequenceTimecode.SecondsAt(index,rate);
                    return (Index:start+index,Time:clip.TimeRemap.SourceAt(clip.SourceIn,local));
                }).ToArray();
                if(targets.Length==0)continue;
                double begin=origin+Math.Max(0,targets.Min(t=>t.Time)-1);
                var probe=Tool("ffprobe");
                Add(probe,"-v","error","-select_streams","v:0","-read_intervals",
                    begin.ToString("0.#########",CultureInfo.InvariantCulture)+"%+#2048",
                    "-show_frames","-show_entries","frame=best_effort_timestamp_time","-of","json",asset.FilePath);
                using var doc=JsonDocument.Parse(await RunTextAsync(probe,"Optical flow presentation witness",token,TimeSpan.FromSeconds(12)).ConfigureAwait(false));
                if(!doc.RootElement.TryGetProperty("frames",out var frames))continue;
                var times=frames.EnumerateArray().Select(x=>x.TryGetProperty("best_effort_timestamp_time",out var pts) &&
                    double.TryParse(pts.ToString(),NumberStyles.Float,CultureInfo.InvariantCulture,out var t)?t-origin:double.NaN).ToArray();
                if(times.Length<2 || times.Any(t=>!double.IsFinite(t)) ||
                    times.Zip(times.Skip(1),(a,b)=>b>a).Any(ok=>!ok))continue;
                foreach(var target in targets)
                {
                    int at=Array.BinarySearch(times,target.Time);
                    if(at>=0)continue;
                    int next=~at;
                    if(next==0 || next>=times.Length || target.Time-times[next-1]<=1e-6 ||
                        times[next]-target.Time<=1e-6)continue;
                    samples.Add(target.Index);
                    break;
                }
            }
        }
        if(samples.Count>MaximumParitySamples)
            throw new NotSupportedException("Optical flow presentation witnesses exceed parity budget.");
        return samples.ToArray();
    }

    private static double ProjectiveResidual(double[] a,double[] b,double[] actual,double t)
    {
        double L(int k)=>a[k]+(b[k]-a[k])*t;
        var predicted=new PlanarHomography(L(0),L(1),L(2),L(3),L(4),L(5),L(6),L(7));
        var real=new PlanarHomography(actual[0],actual[1],actual[2],actual[3],
            actual[4],actual[5],actual[6],actual[7]);
        double worst=0;
        // Measure displacement of nine points on the warped overlay,
        // avoiding a singularity outside its visible quad.
        for(int y=0;y<=2;y++)
        for(int x=0;x<=2;x++)
        {
            if(!real.TryInversePoint(x*.5,y*.5,out var r) ||
               !predicted.TryInversePoint(x*.5,y*.5,out var p))
                return double.PositiveInfinity;
            worst=Math.Max(worst,Math.Max(Math.Abs(r.X-p.X),Math.Abs(r.Y-p.Y)));
        }
        return worst;
    }

    // Hold read-only Windows sharing leases until publication so a source
    // cannot be edited, replaced or deleted between the native render and
    // FFmpeg audio/reference passes. The existing exporter remains fallback
    // for media which cannot be held stable.
    internal sealed class SourceReadLease : IDisposable
    {
        private readonly List<FileStream> _files = new();
        internal SourceReadLease(RenderSequence sequence, CancellationToken token)
        {
            try
            {
                foreach (var path in TimelineNestedGraph.LeafInputs(sequence)
                    .Select(c => Path.GetFullPath(c.SourcePath))
                    .Concat(IntermediateDependencies.EffectPaths(sequence).Where(File.Exists))
                    .Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    token.ThrowIfCancellationRequested();
                    _files.Add(new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.Read, bufferSize: 1));
                }
            }
            catch { Dispose(); throw; }
        }
        public void Dispose()
        {
            foreach (var file in _files) file.Dispose();
            _files.Clear();
        }
    }

    internal static async Task<ExportResult> RenderAsync(RenderSequence sequence,
        ExportSettings settings, IProgress<RenderProgress>? progress, CancellationToken token,
        long? maximumVideoBytes = null,long? maximumParityScratchBytes=null,
        RenderSequence? outputReference=null,long firstFrame=0)
    {
        var reference=outputReference??sequence;
        // A padded native graph is used only for a silent cache tile. Its
        // independent reference retains the canonical software preroll.
        if(firstFrame<0 || reference.FrameRate!=sequence.FrameRate ||
            FrameCount(reference)<=0 || firstFrame>FrameCount(sequence)-FrameCount(reference) ||
            (outputReference is not null && (TimelineRenderService.HasAudio(reference) ||
             firstFrame!=reference.VideoPrerollFrames || firstFrame+FrameCount(reference)!=FrameCount(sequence))) ||
            (outputReference is null && firstFrame!=0))
            throw new NotSupportedException("Invalid native delivery output window.");
        if (!ShouldTry(sequence, settings, background: false))
            throw new NotSupportedException("Native GPU export is not eligible.");
        await NativeSession.WaitAsync(token).ConfigureAwait(false);
        try
        {
            progress?.Report(new RenderProgress(0, "Checking native GPU export sources…"));
            var hdr = VideoColourManagement.Hdr(settings.OutputColour);
            var resident = NativeMotionResidentPlan.Enabled && NativeMotionResidentPlan.HasGroups(sequence);
            var videoSequence = resident ? sequence : NativeMotionCompositionPlan.Flatten(sequence, allowHdrSingleLayer: hdr);
            if (hdr && !resident) videoSequence=NativeHdrNestedPlan.Flatten(videoSequence);
            var admission = resident ? NativeMotionResidentPlan.Admission(sequence, settings.Width, settings.Height) : videoSequence;
            var samples = resident ? NativeMotionResidentPlan.ParityFrames(sequence,settings.Width,settings.Height) :
                ParityFrames(admission, settings.Width, settings.Height);
            using var sourceLease = new SourceReadLease(sequence, token);
            // Probe originals rather than using UI media/proxy metadata or
            // inventing dimensions from the sequence canvas.
            var media = new List<MediaAsset>();
            foreach (var source in admission.Clips.Where(c => !c.IsAudio &&
                         !c.IsStillImage && !c.IsAdjustmentLayer)
                     .Select(c => c.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                var asset = await FfmpegMediaService.ProbeAsync(source, token).ConfigureAwait(false);
                if (!asset.HasVideo || asset.ColourInfo is not { FullRange: false, Rgb: false } info ||
                    (hdr ? !GpuCompositePlan.SupportsHdrSource(info) :
                        info.BitDepth != 8 || info.Profile != settings.OutputColour) ||
                    (info.BitDepth==10 ? asset.PixelFormat is not ("yuv420p10le" or "p010le") :
                        asset.PixelFormat is not ("yuv420p" or "nv12")) ||
                    (!HasExactVideoCadence(asset,sequence.FrameRate) && !(GpuOpticalFlowTiming.Enabled &&
                        admission.Clips.Where(c=>!c.IsAudio && !c.IsStillImage && !c.IsAdjustmentLayer &&
                            string.Equals(c.SourcePath,source,StringComparison.OrdinalIgnoreCase)).All(GpuOpticalFlowTiming.WantsFlow))))
                    throw new NotSupportedException("Native export requires matching colour profile, bit depth, " +
                        "unrotated original video and sequence cadence. Other sources use FFmpeg.");
                media.Add(asset);
            }
            samples=await AddFlowWitnessesAsync(admission,media,samples,token).ConfigureAwait(false);
            if(outputReference is not null)
                samples=samples.Where(i=>i>=firstFrame && i<firstFrame+FrameCount(reference))
                    .Select(i=>i-firstFrame).Concat(new[]{0L,FrameCount(reference)-1}).Distinct().OrderBy(i=>i).ToArray();
            if(samples.Length>MaximumParitySamples)throw new NotSupportedException("Output window exceeds parity sample budget.");
            var scratch=ParityScratchBytes(settings.Width,settings.Height,samples.Length,hdr);
            if(maximumParityScratchBytes is {} reserved && scratch>reserved)
                throw new IOException("Native delivery exceeds the reserved parity scratch budget.");
            // WIC converts PNGs to BGRA8. Reject high-precision originals
            // even when a still's captured colour metadata was absent.
            var stillInputs = resident ? TimelineNestedGraph.LeafInputs(sequence) : admission.Clips;
            foreach (var still in stillInputs.Where(c => !c.IsAudio &&
                         c.IsStillImage && !c.IsAdjustmentLayer)
                     .Select(c => c.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                using var input = File.OpenRead(still);
                var header = new byte[25];
                input.ReadExactly(header);
                if (!header.AsSpan(0, 8).SequenceEqual(
                    new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
                    !header.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
                    header[24] is not (1 or 2 or 4 or 8))
                    throw new NotSupportedException("Native export only supports PNG stills of up to 8-bit precision.");
                var asset = await FfmpegMediaService.ProbeAsync(still, token).ConfigureAwait(false);
                if (asset.Width <= 0 || asset.Height <= 0 || asset.RotationDegrees != 0)
                    throw new NotSupportedException("Native delivery requires original PNG dimensions.");
                media.Add(asset);
            }
            if (!resident && !videoSequence.Clips.Any(c => !c.IsAudio && !c.IsStillImage && !c.IsAdjustmentLayer))
                throw new NotSupportedException("Native export requires at least one video source.");
            var plan = GpuCompositePlan.Build(sequence, media,nativeHdr:hdr, deliveryCanvas: true,
                deliveryWidth: settings.Width, deliveryHeight: settings.Height);
            if (plan.PreparedByFfmpeg ||
                !resident && !plan.Layers.Any(l => !l.IsAdjustment && !l.Clip.IsStillImage &&
                    l.Clip.Start <= 0 && l.Clip.Start + l.Clip.Duration > 0))
                throw new NotSupportedException("Native export requires original video at timeline start.");
            var destination = Path.GetFullPath(settings.Destination);
            var directory = Path.GetDirectoryName(destination)!;
            Directory.CreateDirectory(directory);
            var id = Guid.NewGuid().ToString("N");
            var video = Path.Combine(directory, $".crypticvideo-native-{id}.mp4");
            var output = Path.Combine(directory, $".crypticvideo-delivery-{id}.mp4");
            var script = Path.Combine(Path.GetTempPath(), $"crypticvideo-native-{id}.txt");
            try
            {
                var count = FrameCount(reference);
                // The isolated worker owns its scheduled CPU/disk lease;
                // never nest a managed resource lease around a child process.
                string encoderName;
                var renderedWitnesses=new FlowParityWitnesses();
                using (RendererProfiler.Measure("Native export encode phase"))
                    encoderName = await NativeExportWorker.EncodeAsync(plan, videoSequence, settings,
                        video, count, progress, token, maximumOutputBytes: maximumVideoBytes, firstFrame:firstFrame,witnesses:renderedWitnesses).ConfigureAwait(false);
                samples=renderedWitnesses.Merge(samples,count);
                if(maximumParityScratchBytes is {} actualReserved &&
                    ParityScratchBytes(settings.Width,settings.Height,samples.Length,hdr)>actualReserved)
                    throw new IOException("Rendered optical flow witnesses exceed reserved parity scratch.");
                token.ThrowIfCancellationRequested();
                progress?.Report(new RenderProgress(.88, "Mixing audio and muxing native video…"));
                using (RendererProfiler.Measure("Native export audio mux phase"))
                    await MuxAsync(reference, settings, video, output, script, token,maximumVideoBytes).ConfigureAwait(false);
                if (maximumVideoBytes is { } maximum && new FileInfo(output).Length > maximum)
                    throw new IOException("Native mux exceeded its output allowance.");
                progress?.Report(new RenderProgress(.94, "Checking native export frame count and colour…"));
                var expectedAudioSamples = await ExpectedAudioSamplesAsync(reference, settings, script, token).ConfigureAwait(false);
                await ValidateContainerAsync(reference, settings, output, count, expectedAudioSamples, token).ConfigureAwait(false);
                if (settings.OutputColour == VideoColourSpace.Rec2020Pq)
                    await ValidateHdrLightAsync(reference,output,token).ConfigureAwait(false);
                progress?.Report(new RenderProgress(.97, "Comparing decoded delivery against FFmpeg reference…"));
                using (RendererProfiler.Measure("Native export parity phase"))
                    await ValidateParityAsync(reference, settings, output, script,
                        samples, token,maximumParityScratchBytes).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (new FileInfo(output).Length <= 0)
                    throw new InvalidOperationException("Native GPU export produced an empty file.");
                File.Move(output, destination, overwrite: true);
                progress?.Report(new RenderProgress(1, "Native GPU export complete."));
                return new ExportResult(
                    encoderName,
                    UsedGpu: true, FellBack: false, CompatibilityCodec: false,
                    UsedGpuCompositing: true) { UsedNativeGpuCompositing = true };
            }
            finally
            {
                Delete(video);
                Delete(output);
                Delete(script);
            }
        }
        finally { NativeSession.Release(); }
    }

    private static ProcessStartInfo Tool(string name)
    {
        var info = new ProcessStartInfo
        {
            FileName = FfmpegMediaService.FindTool(name),
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        return info;
    }
    private static void Add(ProcessStartInfo info, params string[] args)
    {
        foreach (var arg in args) info.ArgumentList.Add(arg);
    }

    private static async Task MuxAsync(RenderSequence sequence, ExportSettings settings,
        string video, string output, string script, CancellationToken token,long? maximumBytes=null)
    {
        var info = Tool("ffmpeg");
        Add(info, "-hide_banner", "-loglevel", "error", "-nostdin");
        var hasAudio = TimelineRenderService.HasAudio(sequence);
        var videoInput = 0;
        if (hasAudio)
        {
            // Reuse EXACT production input numbering and audio-only graph
            // (including prepared VST3, nested handling and audio automation).
            await File.WriteAllTextAsync(script, TimelineRenderService.BuildFilterGraph(
                sequence, settings, includeVideo: false, includeAudio: true), token)
                .ConfigureAwait(false);
            videoInput = TimelineRenderService.AppendExportInputs(info, sequence);
        }
        Add(info, "-i", video);
        if (hasAudio)
            Add(info, "-/filter_complex", script, "-map", $"{videoInput}:v:0", "-map", "[aout]",
                "-c:a", "aac", "-b:a", settings.AudioBitrateKbps.ToString(CultureInfo.InvariantCulture) + "k",
                "-ar", "48000", "-ac", settings.AudioChannels.ToString(CultureInfo.InvariantCulture));
        else Add(info, "-map", "0:v:0", "-an");
        Add(info, "-c:v", "copy");
        if (settings.Codec == ExportVideoCodec.Hevc) Add(info, "-tag:v", "hvc1");
        if (settings.Codec == ExportVideoCodec.Av1) Add(info, "-tag:v", "av01");
        if(maximumBytes is {} limit)Add(info,"-fs",limit.ToString(CultureInfo.InvariantCulture));
        Add(info, "-t", sequence.DurationSeconds.ToString("0.######", CultureInfo.InvariantCulture),
            "-movflags", "+faststart", "-y", output);
        await RunTextAsync(info, "Native export audio mux", token, executionLimit: null)
            .ConfigureAwait(false);
    }

    private static async Task<string> RunTextAsync(ProcessStartInfo info, string name,
        CancellationToken token, TimeSpan? executionLimit)
    {
        await using var child = await ChildProcess.StartScheduledAsync(info, name, token,
            GlobalResourceManager.Priority.Normal, cpu: 2, disk: 2,
            executionLimit: executionLimit).ConfigureAwait(false);
        try
        {
            var stdout = child.Process.StandardOutput.ReadToEndAsync(child.ExecutionToken);
            await child.Process.WaitForExitAsync(child.ExecutionToken).ConfigureAwait(false);
            var result = await stdout.ConfigureAwait(false);
            var errors = await child.Errors.ConfigureAwait(false);
            child.ThrowIfStopped();
            if (child.Process.ExitCode != 0)
                throw new InvalidOperationException($"{name} failed: {errors}");
            return result;
        }
        catch (Exception) when (token.IsCancellationRequested || child.JobCancelled)
        {
            // A killed FFmpeg pipe can surface EOF or IOException rather
            // than OperationCanceledException. Never retry a canceled job.
            token.ThrowIfCancellationRequested();
            throw new OperationCanceledException("Native export resource job canceled.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !child.JobCancelled)
        {
            throw new TimeoutException($"{name} exceeded its execution budget.");
        }
    }

    // Count the actual production audio graph's PCM samples independently of
    // the AAC mux. This accounts for trims, EOF, routing, solo, linked clips,
    // prepared plug-ins, silence and graph padding without guessing from edits.
    private static async Task<long?> ExpectedAudioSamplesAsync(RenderSequence sequence,
        ExportSettings settings, string script, CancellationToken token)
    {
        if (!TimelineRenderService.HasAudio(sequence)) return null;
        await File.WriteAllTextAsync(script, TimelineRenderService.BuildFilterGraph(
            sequence, settings, includeVideo: false, includeAudio: true), token).ConfigureAwait(false);
        var info = Tool("ffmpeg");
        Add(info, "-hide_banner", "-loglevel", "error", "-nostdin");
        TimelineRenderService.AppendExportInputs(info, sequence);
        Add(info, "-/filter_complex", script, "-map", "[aout]", "-vn", "-ar", "48000",
            "-ac", settings.AudioChannels.ToString(CultureInfo.InvariantCulture),
            "-t", sequence.DurationSeconds.ToString("0.######", CultureInfo.InvariantCulture),
            "-c:a", "pcm_s16le", "-f", "s16le", "pipe:1");
        await using var child = await ChildProcess.StartScheduledAsync(info,
            "Native export independent audio extent", token, GlobalResourceManager.Priority.Normal,
            cpu: 2, disk: 2, executionLimit: TimeSpan.FromHours(24)).ConfigureAwait(false);
        long bytes = 0;
        var block = new byte[65536];
        int stride = settings.AudioChannels * sizeof(short);
        long limit = checked((long)Math.Ceiling(sequence.DurationSeconds * 48000 + 2048) * stride);
        try
        {
            int n;
            while ((n = await child.Process.StandardOutput.BaseStream.ReadAsync(block, child.ExecutionToken)
                .ConfigureAwait(false)) != 0)
            {
                bytes = checked(bytes + n);
                if (bytes > limit) throw new InvalidOperationException("Reference audio exceeds timeline bound.");
            }
            await child.Process.WaitForExitAsync(child.ExecutionToken).ConfigureAwait(false);
            child.ThrowIfStopped();
            if (child.Process.ExitCode != 0 || bytes <= 0 || bytes % stride != 0)
                throw new InvalidOperationException("Cannot establish reference audio extent: " + await child.Errors);
            return bytes / stride;
        }
        catch (Exception) when (token.IsCancellationRequested || child.JobCancelled)
        {
            token.ThrowIfCancellationRequested();
            throw new OperationCanceledException("Reference audio resource job canceled.");
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("Reference audio extent timed out.");
        }
    }

    internal static async Task ValidateContainerAsync(RenderSequence sequence, ExportSettings settings,
        string output, long count, long? expectedAudioSamples, CancellationToken token)
    {
        var info = Tool("ffprobe");
        Add(info, "-v", "error", "-show_entries",
            "stream=codec_name,codec_type,width,height,pix_fmt,profile,chroma_location,avg_frame_rate,nb_frames,start_time,duration,color_range,color_space,color_transfer,color_primaries,sample_rate,channels,channel_layout",
            "-of", "json", output);
        var json = await RunTextAsync(info, "Native delivery metadata validation", token,
            TimeSpan.FromSeconds(45)).ConfigureAwait(false);
        ValidateMetadata(json, settings, sequence.FrameRate, count,
            TimelineRenderService.HasAudio(sequence), expectedAudioSamples);
    }

    private static async Task ValidateHdrLightAsync(RenderSequence sequence,string path,CancellationToken token)
    {
        var colour=sequence.ColourSettings ?? new ColourManagementSettings();
        if (colour.ExportMaxCll==0 && colour.ExportMaxFall==0) return;
        var info=Tool("ffprobe");
        Add(info,"-v","error","-read_intervals","%+#32","-select_streams","v:0","-show_frames","-of","json",path);
        var json=await RunTextAsync(info,"HDR10 content light validation",token,TimeSpan.FromSeconds(45)).ConfigureAwait(false);
        using var doc=JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("frames",out var frames))
            foreach (var frame in frames.EnumerateArray())
                if (frame.TryGetProperty("side_data_list",out var data))
                    foreach (var item in data.EnumerateArray())
                        if (item.TryGetProperty("max_content",out var cll) && item.TryGetProperty("max_average",out var fall) &&
                            cll.ToString()==colour.ExportMaxCll.ToString(CultureInfo.InvariantCulture) &&
                            fall.ToString()==colour.ExportMaxFall.ToString(CultureInfo.InvariantCulture)) return;
        throw new InvalidOperationException("Native encoder did not preserve requested HDR10 MaxCLL/MaxFALL; falling back.");
    }

    internal static void ValidateMetadata(string json, ExportSettings settings,
        SequenceFrameRate rate, long count, bool hasAudio, long? expectedAudioSamples = null)
    {
        using var document = JsonDocument.Parse(json);
        var streams = document.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        static string Value(JsonElement element, string key) =>
            element.TryGetProperty(key, out var value) ? value.ToString() : "";
        static long Integer(JsonElement element, string key) =>
            long.TryParse(Value(element, key), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var value) ? value : -1;
        static double Real(JsonElement element, string key) =>
            double.TryParse(Value(element, key), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var value) ? value : double.NaN;
        var videos = streams.Where(s => Value(s, "codec_type") == "video").ToArray();
        var audios = streams.Where(s => Value(s, "codec_type") == "audio").ToArray();
        if (videos.Length != 1 || audios.Length != (hasAudio ? 1 : 0) ||
            streams.Length != videos.Length + audios.Length)
            throw new InvalidOperationException("Unexpected native delivery streams.");
        var v = videos[0];
        var rational = Value(v, "avg_frame_rate").Split('/');
        var correctRate = rational.Length == 2 &&
            int.TryParse(rational[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) &&
            int.TryParse(rational[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) &&
            n > 0 && d > 0 && (long)n * rate.Denominator == (long)d * rate.Numerator;
        var hdr=VideoColourManagement.Hdr(settings.OutputColour);
        var duration = Real(v, "duration");
        var start = Real(v, "start_time");
        if (Value(v, "codec_name") != ExportProfiles.CodecName(settings.Codec) ||
            Integer(v, "width") != settings.Width || Integer(v, "height") != settings.Height ||
            Value(v, "pix_fmt") != (hdr ? "yuv420p10le" : "yuv420p") ||
            (hdr && (Value(v,"profile")!="Main 10" || Value(v,"chroma_location") !=
                (settings.OutputColour==VideoColourSpace.Rec2020Hlg?"topleft":"left"))) || !correctRate || Integer(v, "nb_frames") != count ||
            !double.IsFinite(duration) || Math.Abs(duration - count / rate.Value) > .001 ||
            !double.IsFinite(start) || Math.Abs(start) > .001 ||
            Value(v, "color_range") != "tv" || Value(v, "color_space") != VideoColourManagement.MatrixTag(settings.OutputColour) ||
            Value(v, "color_transfer") != VideoColourManagement.TransferTag(settings.OutputColour) ||
            Value(v, "color_primaries") != VideoColourManagement.PrimariesTag(settings.OutputColour))
            throw new InvalidOperationException("Native delivery failed frame/timebase/colour validation.");
        var expectedAudioDuration = expectedAudioSamples is { } samples ? samples / 48000d : duration;
        if (hasAudio && (!double.IsFinite(expectedAudioDuration) || expectedAudioDuration <= 0 ||
            expectedAudioDuration > duration + .001 || Value(audios[0], "codec_name") != "aac" ||
            Integer(audios[0], "sample_rate") != 48000 ||
            Integer(audios[0], "channels") != settings.AudioChannels ||
            (settings.AudioLayout == AudioDeliveryLayout.Surround51 &&
                Value(audios[0], "channel_layout") != "5.1") ||
            !double.IsFinite(Real(audios[0], "start_time")) ||
            Math.Abs(Real(audios[0], "start_time")) > .001 ||
            !double.IsFinite(Real(audios[0], "duration")) ||
            Real(audios[0], "duration") <= 0 ||
            Math.Abs(Real(audios[0], "duration") - expectedAudioDuration) > 1024d / 48000 + .001))
            throw new InvalidOperationException("Native delivery failed audio stream validation.");
    }

    private static string Select(IReadOnlyList<long> frames, SequenceFrameRate rate,string format) =>
        "select='" + string.Join("+", frames.Select(n => "eq(n\\," +
            n.ToString(CultureInfo.InvariantCulture) + ")")) +
        "',setpts=N/(" + rate.Ffmpeg + "*TB),format=" + format;

    internal static long ParityScratchBytes(int width,int height,int samples,bool hdr)
    {
        if(width<=0 || height<=0 || samples<=0 || samples>MaximumParitySamples)
            throw new ArgumentOutOfRangeException(nameof(samples));
        long bytes=checked((long)width*height*(hdr?3:4)*samples);
        return bytes>InMemoryParityLimit?bytes:0;
    }

    internal static async Task ValidateParityAsync(RenderSequence sequence, ExportSettings settings,
        string output, string script, IReadOnlyList<long> frames, CancellationToken token,long? maximumScratchBytes=null)
    {
        var hdr=VideoColourManagement.Hdr(settings.OutputColour);
        var format=hdr?"yuv420p10le":"bgra";
        var select = Select(frames, sequence.FrameRate,format);
        // Reference is the production output graph at the requested delivery
        // resolution and YUV420p, not the 960x540 viewer or a rebased slice.
        await using var reverse=await OpticalReversePreparation.PrepareAsync(sequence,token).ConfigureAwait(false);
        sequence=reverse.Sequence;
        var graph = TimelineRenderService.BuildFilterGraph(sequence, settings,
            includeAudio: false);
        await File.WriteAllTextAsync(script,
            graph + ";[vout]" + select + "[cv_gpu_validation]", token).ConfigureAwait(false);
        var reference = Tool("ffmpeg");
        Add(reference, "-hide_banner", "-loglevel", "error", "-nostdin");
        TimelineRenderService.AppendExportInputs(reference, sequence);
        Add(reference, "-/filter_complex", script, "-map", "[cv_gpu_validation]");
        var actual = Tool("ffmpeg");
        Add(actual, "-hide_banner", "-loglevel", "error", "-nostdin", "-i", output,
            "-map", "0:v:0", "-vf", select);
        foreach (var info in new[] { reference, actual })
            Add(info, "-an", "-frames:v", frames.Count.ToString(CultureInfo.InvariantCulture),
                "-fps_mode", "passthrough", "-c:v", "rawvideo", "-threads:v", "1",
                "-pix_fmt", format, "-f", "rawvideo", "pipe:1");
        var bytes = checked(settings.Width * settings.Height * (hdr?3:4));
        // Retain exact samples without disk I/O on small deliveries.
        // Large deliveries retain the original bounded-memory scratch path;
        // the full reference graph and sample coverage remain unchanged.
        var sampleBytes = checked((long)bytes * frames.Count);
        var scratch=ParityScratchBytes(settings.Width,settings.Height,frames.Count,hdr);
        if(maximumScratchBytes is {} limit && scratch>limit)
            throw new IOException("Parity comparison exceeds reserved scratch storage.");
        if(scratch>0 && new DriveInfo(Path.GetPathRoot(Path.GetFullPath(output))!).AvailableFreeSpace<scratch+128L*1024*1024)
            throw new IOException("Insufficient free disk space for full-resolution parity comparison.");
        using Stream expected = sampleBytes <= InMemoryParityLimit
            ? new MemoryStream((int)sampleBytes)
            : new FileStream(output + ".samples", FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None, 1024 * 1024,
                FileOptions.DeleteOnClose | FileOptions.SequentialScan);
        await ReadSamplesAsync(reference, "Native export reference", frames.Count, bytes,
            (_, pixels) => expected.Write(pixels), token).ConfigureAwait(false);
        expected.Position = 0;
        var referencePixels = new byte[bytes];
        await ReadSamplesAsync(actual, "Native encoded samples", frames.Count, bytes, (index, pixels) =>
        {
            expected.ReadExactly(referencePixels);
            if (hdr)
            {
                if (!HdrScopeMath.PassesTenBitYuv420Parity(referencePixels,pixels,settings.Width,settings.Height))
                    throw new InvalidOperationException($"Native HDR delivery differs from 10-bit FFmpeg reference at frame {frames[index]}.");
                return;
            }
            var difference = RenderingFidelityService.Compare(referencePixels, pixels,
                RenderingFidelityService.Limits.Native);
            if (!difference.Passed)
                throw new InvalidOperationException(
                    $"Native encoded sample at frame {frames[index]} differs from FFmpeg " +
                    $"(mean channel error {difference.MeanAbsoluteError:F2}, " +
                    $"p95 {difference.P95ChannelError}, severe pixels {difference.SeverePixelPercent:F2}%).");
        }, token).ConfigureAwait(false);
    }

    internal static async Task ReadSamplesAsync(ProcessStartInfo info, string name, int count,
        int frameBytes, Action<int, byte[]> consume, CancellationToken token)
    {
        await using var child = await ChildProcess.StartScheduledAsync(info, name, token,
            GlobalResourceManager.Priority.Normal, cpu: 2, disk: 2,
            executionLimit: TimeSpan.FromHours(24)).ConfigureAwait(false);
        try
        {
            var pixels = new byte[frameBytes];
            for (var i = 0; i < count; i++)
            {
                await child.Process.StandardOutput.BaseStream.ReadExactlyAsync(pixels,
                    child.ExecutionToken).ConfigureAwait(false);
                child.ThrowIfStopped();
                consume(i, pixels);
            }
            var extra = new byte[1];
            if (await child.Process.StandardOutput.BaseStream.ReadAsync(extra,
                    child.ExecutionToken).ConfigureAwait(false) != 0)
                throw new InvalidOperationException("Native validation returned extra samples.");
            await child.Process.WaitForExitAsync(child.ExecutionToken).ConfigureAwait(false);
            var errors = await child.Errors.ConfigureAwait(false);
            child.ThrowIfStopped();
            if (child.Process.ExitCode != 0)
                throw new InvalidOperationException($"{name} failed: {errors}");
        }
        catch (Exception) when (token.IsCancellationRequested || child.JobCancelled)
        {
            // A killed FFmpeg pipe can surface EOF or IOException rather
            // than OperationCanceledException. Never retry a canceled job.
            token.ThrowIfCancellationRequested();
            throw new OperationCanceledException("Native export resource job canceled.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !child.JobCancelled)
        {
            throw new TimeoutException($"{name} exceeded its execution budget.");
        }
    }

    private static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (IOException ex) { DiagnosticsLog.LogIgnored("Native export cleanup", ex); }
        catch (UnauthorizedAccessException ex) { DiagnosticsLog.LogIgnored("Native export cleanup", ex); }
    }
}
