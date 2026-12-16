using System.Diagnostics;
using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Experimental GPU-composited opaque SDR tiles. The worker
/// reads BGRA back once per frame for lossless FFV1; the live GPU surface
/// is never captured. Unsupported sources retain the software renderer.</summary>
internal static class NativeGpuPrerender
{
    internal const string OptInVariable = "CRYPTICVIDEO_EXPERIMENTAL_GPU_PRERENDER";
    internal const string CachePolicyVersion = "gpu-preferred-png-sampled-sdr-v3-advanced-grade-abi25";
    internal const string PlaybackOptInVariable = "CRYPTICVIDEO_EXPERIMENTAL_GPU_PRERENDER_PLAYBACK";
    internal const string PlaybackPolicyVersion = "native-h264-playback-v1-advanced-grade-abi25";
    internal static bool PlaybackEnabled => Enabled &&
        string.Equals(Environment.GetEnvironmentVariable(PlaybackOptInVariable), "1", StringComparison.Ordinal);
    internal static bool Enabled => GpuWorkloadAdmission.Shared.NativeGpuAllowed &&
        NativeGpuDecoder.IsInstalled &&
        string.Equals(Environment.GetEnvironmentVariable(OptInVariable), "1", StringComparison.Ordinal);

    internal const string HdrOptInVariable = "CRYPTICVIDEO_EXPERIMENTAL_HDR_PRERENDER";
    internal const string HdrPolicyVersion = "main10-hdr-inspection-native-or-software-v3";
    // HDR cache identity remains selected even when native admission is lost;
    // the canonical software encoder is still eligible.
    internal static bool HdrEnabled => Environment.GetEnvironmentVariable(OptInVariable)=="1" && NativeGpuExportService.Enabled &&
        Environment.GetEnvironmentVariable(HdrOptInVariable) == "1" &&
        Environment.GetEnvironmentVariable(NativeGpuExportService.HdrOptInVariable) == "1";

    // Canonical HDR caching is independent of native eligibility. Preserve
    // sliced automation, nested video, and temporal pre-roll exactly.
    internal static bool CanCacheHdr(RenderSequence slice) =>
        VideoColourManagement.Hdr(slice.ColourSettings?.WorkingSpace ?? VideoColourSpace.Rec709) &&
        Math.Abs(slice.Settings.AspectRatio-16d/9d)<=.001 && slice.FrameRate.IsValid &&
        slice.DurationSeconds>0 && NativeGpuExportService.IsFrameAligned(slice.DurationSeconds,slice.FrameRate) &&
        SequenceTimecode.VideoFrameCount(slice.DurationSeconds,slice.FrameRate)<=BackgroundPreviewCache.SegmentFrames;

    private static RenderSequence VideoOnly(RenderSequence sequence) => sequence with
    {
        Clips=sequence.Clips.Where(c=>!c.IsAudio).Select(c=>c with
        {
            HasAudio=false,
            NestedSequence=c.NestedSequence is {} nested?VideoOnly(nested):null
        }).ToArray(),
        VideoHistoryOrigin=sequence.VideoHistoryOrigin is {} origin?VideoOnly(origin):null
    };

    private static bool FlowOnlyHistory(RenderSequence slice)=>GpuOpticalFlowTiming.Enabled &&
        slice.Clips.Any(GpuOpticalFlowTiming.HasShutter) && slice.Clips.All(c=>c.NestedSequence is null &&
            (c.SoftwareEffectStack??c.Effects.EffectStack)?.Any(e=>e.Enabled && e.Kind!=StackEffectKind.OpticalFlowMotionBlur &&
                (StackEffectRules.IsTemporal(e.Kind) || StackEffectRules.HasParameterKeys(e) ||
                 e.Kind is StackEffectKind.FilmGrain or StackEffectKind.AnimatedFilmGrain))!=true);

    internal static RenderSequence? HdrCandidate(RenderSequence slice)
    {
        bool flowHistory=FlowOnlyHistory(slice);
        if (!VideoColourManagement.Hdr(slice.ColourSettings?.WorkingSpace ?? VideoColourSpace.Rec709) ||
            (slice.VideoPrerollFrames != 0 && !flowHistory) || Math.Abs(slice.Settings.AspectRatio - 16d / 9d) > .001 ||
            !slice.FrameRate.IsValid || (TemporalVideoHistory.HasClockEffects(slice) && !flowHistory) ||
            !NativeGpuExportService.IsFrameAligned(slice.DurationSeconds, slice.FrameRate) ||
            slice.Clips.Count is < 1 or > GpuCompositePlan.MaximumVideoSources ||
            !slice.Clips.Any(c => c.Start == 0 && c.Duration > 0)) return null;
        // A sliced animated effect cannot be reset to the start of the tile.
        // Admit only static original video; other HDR content stays live.
        if (slice.Clips.Any(c => c.IsAudio || c.IsStillImage || c.IsAdjustmentLayer ||
            c.NestedSequence is not null || c.PreviewVideoPath is not null ||
            c.PreviewIntermediate is not null ||
            (c.TimeRemap.Enabled && (!GpuOpticalFlowTiming.Enabled || c.TimeRemap.FrameInterpolation!=TimeRemapInterpolation.OpticalFlow)) ||
            (c.StableVideoClock && !flowHistory && !GpuOpticalFlowTiming.WantsFlow(c)) || c.Keyframes.Count != 0 ||
            c.Effects.Grade is { Enabled: true, IsNeutral: false } ||
            c.Effects.EffectPreset is not (ClipEffectPreset.None or ClipEffectPreset.Grayscale) ||
            c.BlendMode != ClipBlendMode.Normal || c.CaptionText is not null ||
            c.Effects.Key is { Mode: not VideoKeyMode.Off } ||
            c.SourceEffects?.Any(e=>e.Enabled && !StackEffectRules.IsAudio(e.Kind)) == true ||
            !GpuCompositePlan.SupportsHdrSource(c.ColourInfo) ||
            c.VideoTransition != VideoTransitionKind.None || c.VideoFadeIn != 0 ||
            c.VideoFadeOut != 0 || c.VideoFadeLead > 1e-8 ||
            c.Effects.Masks?.Any(m => m.Enabled) == true ||
            (c.SoftwareEffectStack ?? c.Effects.EffectStack)?.Any(e => e.Enabled &&
                !(flowHistory && e.Kind==StackEffectKind.OpticalFlowMotionBlur)) == true ||
            !NativeGpuExportService.IsFrameAligned(c.Start, slice.FrameRate) ||
            !NativeGpuExportService.IsFrameAligned(c.Duration, slice.FrameRate) ||
            (!GpuOpticalFlowTiming.WantsFlow(c) && !NativeGpuExportService.IsFrameAligned(c.SourceIn, slice.FrameRate)))) return null;
        return slice with {
            DurationSeconds=slice.DurationSeconds+SequenceTimecode.SecondsAt(slice.VideoPrerollFrames,slice.FrameRate),
            VideoPrerollFrames=0, Clips = slice.Clips.Select(c => c with
        {
            HasAudio = false, SoftwareEffectStack = null, SoftwareEffectTimeOffset = 0,
            StableVideoClock=flowHistory?false:c.StableVideoClock
        }).ToArray() };
    }

    internal static async Task<string> RenderHdrAsync(BackgroundPreviewCache.Segment segment,
        string destination, long maximum, CancellationToken token)
    {
        if (!HdrEnabled || !CanCacheHdr(segment.Slice) || segment.Width <= 960)
            throw new NotSupportedException("HDR inspection render is unavailable.");
        var canonical=VideoOnly(segment.Slice);
        var candidate=HdrCandidate(canonical);
        // The delivery service stages both encoder and mux files. Reserve
        // room for two bounded payloads and do not let cache pruning see
        // those staging files as completed tiles.
        var bitrate = Math.Clamp((int)(segment.Width * (long)segment.Height * 30 / 1000), 8000, 120000);
        var (budget,scratch)=HdrTileBudget(maximum,segment.Width,segment.Height,segment.FrameCount);
        if (budget < Math.Max(1024 * 1024, bitrate * 1000L / 8 * canonical.DurationSeconds * 2))
            throw new IOException("Insufficient staging budget for HDR intermediate.");
        var folder = Path.Combine(Path.GetDirectoryName(destination)!, ".hdr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var staged = Path.Combine(folder, "tile.mp4");
            var settings = new ExportSettings(staged, "auto", segment.Width, segment.Height, bitrate,
                Codec: ExportVideoCodec.Hevc, Mode: ExportEncoderMode.HardwareOnly,
                OutputColour: canonical.ColourSettings!.WorkingSpace);
            var codec="hevc-main10";
            try
            {
                if(candidate is null)throw new NotSupportedException("Canonical HDR graph requires software preparation.");
                await NativeGpuExportService.RenderAsync(candidate, settings, null, token,
                    maximumVideoBytes: budget,maximumParityScratchBytes:scratch,
                    outputReference:canonical, firstFrame:canonical.VideoPrerollFrames).ConfigureAwait(false);
            }
            catch(Exception ex) when(ex is NotSupportedException or InvalidOperationException or
                IOException or InvalidDataException or UnauthorizedAccessException or TimeoutException or ArgumentException or
                System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
            {
                token.ThrowIfCancellationRequested();
                DiagnosticsLog.LogIgnored("HDR tile native fallback",ex);
                if(File.Exists(staged))File.Delete(staged);
                await RenderSoftwareHdrTileAsync(canonical,settings with {Mode=ExportEncoderMode.SoftwareOnly},staged,budget,scratch,token).ConfigureAwait(false);
                codec="hevc-main10-software";
            }
            token.ThrowIfCancellationRequested();
            if (!File.Exists(staged) || new FileInfo(staged).Length > budget)
                throw new IOException("HDR intermediate exceeded its staging allowance.");
            File.Move(staged, destination);
            return codec;
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (IOException ex) { DiagnosticsLog.LogIgnored("HDR staging cleanup", ex); }
            catch (UnauthorizedAccessException ex) { DiagnosticsLog.LogIgnored("HDR staging cleanup", ex); }
        }
    }

    // A sliced snapshot can carry original software animation endpoints.
    // Never erase those for clock-sensitive content; only static effects
    // may be normalized to the native original-stack representation.
    // Software fallback stays HDR and carries a distinct manifest codec.
    // Never publish an SDR BGRA cache under an HDR identity.
    // Both native encoder and mux files may coexist with the full-resolution
    // validation spool. Reserve their worst-case aggregate before encoding.
    internal static (long Payload,long Scratch) HdrTileBudget(long maximum,int width,int height,int frames)
    {
        var scratch=NativeGpuExportService.ParityScratchBytes(width,height,
            Math.Min(frames,NativeGpuExportService.MaximumParitySamples),hdr:true);
        if(maximum<scratch+2L*1024*1024)
            throw new IOException("Insufficient HDR tile allowance for parity scratch and encoded payloads.");
        return ((maximum-scratch)/2,scratch);
    }

    private static async Task RenderSoftwareHdrTileAsync(RenderSequence sequence,ExportSettings settings,
        string destination,long budget,long scratch,CancellationToken token)
    {
        var script=destination+".filter";
        await using var reverse=await OpticalReversePreparation.PrepareAsync(sequence,token).ConfigureAwait(false);
        sequence=reverse.Sequence;
        try
        {
            await File.WriteAllTextAsync(script,TimelineRenderService.BuildFilterGraph(sequence,settings,includeAudio:false),token)
                .ConfigureAwait(false);
            var info=NewTool(FfmpegMediaService.FindTool("ffmpeg"));
            foreach(var arg in new[]{"-hide_banner","-loglevel","error","-nostdin","-filter_complex_threads","2"})
                info.ArgumentList.Add(arg);
            TimelineRenderService.AppendExportInputs(info,sequence);
            string N(long n)=>n.ToString(CultureInfo.InvariantCulture);
            var profile=settings.OutputColour;
            var hlg=profile==VideoColourSpace.Rec2020Hlg;
            foreach(var arg in new[]{"-/filter_complex",script,"-map","[vout]","-an","-c:v","libx265",
                "-preset","fast","-crf","12","-pix_fmt","yuv420p10le","-profile:v","main10",
                "-threads","2","-x265-params",hlg?
                    "pools=2:frame-threads=2:chromaloc=2:colorprim=9:transfer=18:colormatrix=9:range=limited":
                    "pools=2:frame-threads=2:chromaloc=0:colorprim=9:transfer=16:colormatrix=9:range=limited",
                "-color_range","tv","-colorspace","bt2020nc","-color_primaries","bt2020",
                "-color_trc",VideoColourManagement.TransferTag(profile),"-chroma_sample_location",hlg?"topleft":"left",
                "-frames:v",N(NativeGpuExportService.FrameCount(sequence)),"-fs",N(budget),"-f","mp4","-y",destination})
                info.ArgumentList.Add(arg);
            await using(var child=await ChildProcess.StartScheduledAsync(info,"Software HDR Main10 cache",token,
                GlobalResourceManager.Priority.Normal,cpu:2,disk:2,executionLimit:TimeSpan.FromMinutes(10)).ConfigureAwait(false))
            {
                var drain=child.Process.StandardOutput.ReadToEndAsync(child.ExecutionToken);
                await child.Process.WaitForExitAsync(child.ExecutionToken).ConfigureAwait(false);
                await drain.ConfigureAwait(false);
                child.ThrowIfStopped();
                if(child.Process.ExitCode!=0)throw new IOException("Software HDR cache failed: "+await child.Errors);
            }
            if(!File.Exists(destination) || new FileInfo(destination).Length>budget)
                throw new IOException("Software HDR tile exceeded disk allowance.");
            var count=NativeGpuExportService.FrameCount(sequence);
            await NativeGpuExportService.ValidateContainerAsync(sequence,settings,destination,count,null,token).ConfigureAwait(false);
            // This encoder consumes the canonical software graph itself,
            // not an independently lowered native graph. Check quantization
            // at distributed samples even if complex automation exceeds the
            // native parity sampler's structural budget.
            long[] samples;
            try {samples=NativeGpuExportService.ParityFrames(sequence,settings.Width,settings.Height);}
            catch(NotSupportedException)
            {
                samples=Enumerable.Range(0,Math.Min(12,checked((int)count)))
                    .Select(i=>i*(count-1)/Math.Max(1,Math.Min(12,count)-1)).Distinct().ToArray();
            }
            await NativeGpuExportService.ValidateParityAsync(sequence,settings,destination,script,
                samples,token,scratch).ConfigureAwait(false);
        }
        finally {if(File.Exists(script))File.Delete(script);}
    }

    internal static RenderSequence? Candidate(RenderSequence slice)
    {
        bool flowOnlyHistory=FlowOnlyHistory(slice);
        if ((slice.VideoPrerollFrames != 0 && !flowOnlyHistory) ||
            (slice.ColourSettings?.WorkingSpace ?? VideoColourSpace.Rec709) != VideoColourSpace.Rec709 ||
            Math.Abs(slice.Settings.AspectRatio - 16d / 9d) > .001 ||
            !slice.FrameRate.IsValid ||
            !NativeGpuExportService.IsFrameAligned(slice.DurationSeconds, slice.FrameRate) ||
            (TemporalVideoHistory.HasClockEffects(slice) && !flowOnlyHistory) ||
            !slice.Clips.Any(c => !c.IsAudio && !c.IsAdjustmentLayer && !c.IsStillImage))
            return null;
        foreach (var c in slice.Clips)
        {
            if (c.IsAudio || c.IsStillImage || c.NestedSequence is not null ||
                (c.TimeRemap.Enabled && (!GpuOpticalFlowTiming.Enabled || c.TimeRemap.FrameInterpolation!=TimeRemapInterpolation.OpticalFlow)) ||
                !string.IsNullOrEmpty(c.PreviewVideoPath) ||
                (!c.IsAdjustmentLayer && (c.SourcePath.StartsWith(@"\\", StringComparison.Ordinal) ||
                    (!GpuOpticalFlowTiming.WantsFlow(c) && !NativeGpuExportService.IsFrameAligned(c.SourceIn, slice.FrameRate)))) ||
                !NativeGpuExportService.IsFrameAligned(c.Start, slice.FrameRate) ||
                !NativeGpuExportService.IsFrameAligned(c.Duration, slice.FrameRate) ||
                c.VideoFadeLead > 1e-8 || c.VideoTransition != VideoTransitionKind.None ||
                c.VideoFadeIn != 0 || c.VideoFadeOut != 0 ||
                c.Keyframes.Count != 0 ||
                (c.SoftwareEffectStack ?? c.Effects.EffectStack)?.Any(e => e.Enabled &&
                    ((StackEffectRules.HasParameterKeys(e) && e.Kind!=StackEffectKind.OpticalFlowMotionBlur) || (StackEffectRules.IsTemporal(e.Kind) &&
                        !(flowOnlyHistory && e.Kind==StackEffectKind.OpticalFlowMotionBlur)) ||
                        e.Kind is StackEffectKind.FilmGrain or StackEffectKind.AnimatedFilmGrain)) == true ||
                c.ColourInfo is { } colour && (colour.Profile != VideoColourSpace.Rec709 ||
                    colour.BitDepth != 8 || colour.FullRange || colour.Rgb ||
                    colour.Override != SourceColourOverride.Auto))
                return null;
        }
        return slice with
        {
            // Native shutter reconstructs its own history from the padded source.
            // Worker emits only the requested output indices, not the lead frames.
            DurationSeconds=slice.DurationSeconds+SequenceTimecode.SecondsAt(slice.VideoPrerollFrames,slice.FrameRate),
            VideoPrerollFrames=0,
            Clips = slice.Clips.Select(c => c with
            {
                SoftwareEffectStack = null, SoftwareEffectTimeOffset = 0,
                StableVideoClock=flowOnlyHistory?false:c.StableVideoClock
            }).ToArray()
        };
    }

    internal static async Task<bool> TryRenderAsync(BackgroundPreviewCache.Segment segment,
        ProcessStartInfo softwareInputs, string script, string destination,
        long maximum, CancellationToken token, bool requireNative = false,
        bool transparent = false, bool gpuEncode = false)
    {
        if (transparent && gpuEncode) throw new ArgumentException("H264 cannot preserve alpha.");
        var candidate = Candidate(segment.Slice);
        if (candidate is null || !Enabled)
        {
            if (requireNative)
            {
                GpuWorkloadAdmission.Shared.RequireNativeGpu();
                throw new NotSupportedException("Native pre-render candidate is unavailable.");
            }
            return false;
        }
        try
        {
            using var sources = new NativeGpuExportService.SourceReadLease(candidate, token);
            var assets = new List<MediaAsset>();
            foreach (var path in candidate.Clips.Where(c => !c.IsAdjustmentLayer)
                .Select(c => c.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                var asset = await FfmpegMediaService.ProbeAsync(path, token).ConfigureAwait(false);
                if (!asset.HasVideo || asset.ColourInfo is not
                    { BitDepth: 8, FullRange: false, Rgb: false, Profile: VideoColourSpace.Rec709 } ||
                    asset.PixelFormat is not ("yuv420p" or "nv12") ||
                    asset.RotationDegrees != 0 ||
                    (!NativeGpuExportService.HasExactVideoCadence(asset,candidate.FrameRate) &&
                        !(GpuOpticalFlowTiming.Enabled && candidate.Clips.Where(c=>!c.IsAdjustmentLayer &&
                            string.Equals(c.SourcePath,path,StringComparison.OrdinalIgnoreCase)).All(GpuOpticalFlowTiming.WantsFlow))))
                    throw new NotSupportedException("Native pre-render requires matching unrotated 8-bit Rec.709 video.");
                assets.Add(asset);
            }
            var plan = GpuCompositePlan.Build(candidate, assets);
            var bitrate = Math.Clamp((int)(segment.Width * (long)segment.Height * 30 / 1000), 8000, 120000);
            var settings = new ExportSettings(destination, gpuEncode ? "auto" : "png",
                segment.Width, segment.Height, bitrate);
            var renderedWitnesses=new FlowParityWitnesses();
            await NativeExportWorker.EncodeAsync(plan, candidate, settings, destination,
                segment.FrameCount, null, token, maximum, transparent, gpuEncode,
                firstFrame:segment.Slice.VideoPrerollFrames,witnesses:renderedWitnesses).ConfigureAwait(false);
            if (!File.Exists(destination) || new FileInfo(destination).Length > maximum)
                throw new IOException("Native intermediate exceeded its disk allowance.");
            token.ThrowIfCancellationRequested();
            if (gpuEncode)
            {
                var encoded = await FfmpegMediaService.ProbeAsync(destination, token).ConfigureAwait(false);
                if (!encoded.HasVideo || encoded.HasAudio || encoded.Width != segment.Width ||
                    encoded.Height != segment.Height || encoded.VideoCodec != "h264" ||
                    encoded.PixelFormat != "yuv420p" ||
                    encoded.ColourInfo.Detected != SourceColourOverride.Rec709 ||
                    encoded.ColourInfo.FullRange || encoded.ColourInfo.Rgb ||
                    !double.IsFinite(encoded.FramesPerSecond) || !double.IsFinite(encoded.DurationSeconds) ||
                    Math.Abs(encoded.FramesPerSecond - segment.Fps) > .001 ||
                    Math.Abs(encoded.DurationSeconds - segment.FrameCount / segment.Fps) > 1 / segment.Fps)
                    throw new InvalidDataException("Invalid native GPU playback stream.");
            }
            else
            {
                var encoded = await FfmpegMediaService.ProbeAsync(destination, token).ConfigureAwait(false);
                if (!encoded.HasVideo || encoded.HasAudio || encoded.VideoCodec != "png" ||
                    encoded.PixelFormat != "rgba" || encoded.Width != segment.Width ||
                    encoded.Height != segment.Height)
                    throw new InvalidDataException("Invalid GPU lossless RGBA intermediate.");
            }
            await ValidateSamplesAsync(segment, softwareInputs, script, destination, token,
                requiredFrames:renderedWitnesses.Merge(SampleFrames(segment.FrameCount).Select(i=>(long)i),segment.FrameCount))
                .ConfigureAwait(false);
            RendererProfiler.Observe("Native GPU pre-render validated tiles", 1);
            return true;
        }
        catch (Exception ex) when (!requireNative && (ex is NotSupportedException or
            InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException or
            TimeoutException or ArgumentException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception))
        {
            token.ThrowIfCancellationRequested();
            // Never publish a failed or unqualified native candidate. The
            // caller renders the original software graph into a new partial.
            if (File.Exists(destination)) File.Delete(destination);
            DiagnosticsLog.LogIgnored("Native GPU pre-render fallback", ex);
            RendererProfiler.Observe("Native GPU pre-render fallback tiles", 1);
            return false;
        }
    }

    internal static async Task ValidateHdrAlphaFormatAsync(BackgroundPreviewCache.Segment segment,
        string destination,CancellationToken token)
    {
        var asset=await FfmpegMediaService.ProbeAsync(destination,token).ConfigureAwait(false);
        if(!asset.HasVideo || asset.HasAudio || asset.VideoCodec!="ffv1" ||
            asset.PixelFormat!="yuva444p10le" || asset.Width!=segment.Width || asset.Height!=segment.Height ||
            asset.ColourInfo.BitDepth!=10 || asset.ColourInfo.Profile!=segment.Slice.ColourSettings?.WorkingSpace ||
            asset.ColourInfo.FullRange || !double.IsFinite(asset.FramesPerSecond) ||
            Math.Abs(asset.FramesPerSecond-segment.Fps)>.001 ||
            !double.IsFinite(asset.DurationSeconds) ||
            Math.Abs(asset.DurationSeconds-segment.FrameCount/segment.Fps)>1/segment.Fps)
            throw new InvalidDataException("HDR intermediate lost its transfer, precision, alpha or frame duration.");
    }

    internal static async Task<bool> TryRenderHdrAlphaAsync(BackgroundPreviewCache.Segment segment,
        ProcessStartInfo softwareInputs,string script,string destination,long maximum,CancellationToken token,bool requireNative)
    {
        if(!HdrEnabled)
        {
            if(requireNative)throw new NotSupportedException("Native HDR alpha rendering is not enabled.");
            return false;
        }
        try
        {
            var candidate=segment.Slice;
            var clip=candidate.Clips.Single();
            if(clip.IsAudio || clip.IsAdjustmentLayer || clip.NestedSequence is not null ||
                clip.HasAudio || clip.PreviewIntermediate is not null ||
                !NativeGpuExportService.HasExactVideoEdits(candidate))
                throw new NotSupportedException("HDR alpha requires one original independent clip.");
            var asset=await FfmpegMediaService.ProbeAsync(clip.SourcePath,token).ConfigureAwait(false);
            if(!clip.IsStillImage && (!NativeGpuExportService.HasExactVideoCadence(asset,candidate.FrameRate) ||
                asset.PixelFormat is not ("yuv420p10le" or "p010le" or "yuv420p" or "nv12")))
                throw new NotSupportedException("HDR alpha native rendering requires exact original video cadence and supported pixels.");
            var plan=GpuCompositePlan.Build(candidate,new[]{asset},nativeHdr:true,exactFramePlayback:true,
                deliveryCanvas:true,deliveryWidth:segment.Width,deliveryHeight:segment.Height);
            var settings=new ExportSettings(destination,"ffv1",segment.Width,segment.Height,20000,
                Codec:ExportVideoCodec.Hevc,OutputColour:plan.NativeHdrProfile);
            var witnesses=new FlowParityWitnesses();
            await NativeExportWorker.EncodeAsync(plan,candidate,settings,destination,segment.FrameCount,
                null,token,maximum,transparent:true,witnesses:witnesses).ConfigureAwait(false);
            await ValidateHdrAlphaFormatAsync(segment,destination,token).ConfigureAwait(false);
            await ValidateSamplesAsync(segment,softwareInputs,script,destination,token,hdrAlpha:true,
                requiredFrames:witnesses.Merge(NativeGpuExportService.ParityFrames(segment.Slice,segment.Width,segment.Height),segment.FrameCount)).ConfigureAwait(false);
            return true;
        }
        catch(Exception ex) when(!requireNative && (ex is NotSupportedException or InvalidOperationException or
            IOException or InvalidDataException or UnauthorizedAccessException or TimeoutException or
            ArgumentException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception))
        {
            token.ThrowIfCancellationRequested();
            if(File.Exists(destination))File.Delete(destination);
            DiagnosticsLog.LogIgnored("HDR alpha native parity fallback",ex);
            return false;
        }
    }

    internal static int[] SampleFrames(int count)
    {
        if (count < 1 || count > NativeExportWorker.MaximumClipFrames)
            throw new ArgumentOutOfRangeException(nameof(count));
        return new[] { 0, count / 2, count - 1 }.Distinct().ToArray();
    }

    internal static async Task ValidateSamplesAsync(BackgroundPreviewCache.Segment segment,
        ProcessStartInfo softwareInputs, string script, string destination, CancellationToken token,bool hdrAlpha=false,IReadOnlyList<long>? requiredFrames=null, bool fullResolution=false)
    {
        var frames = requiredFrames is not null?requiredFrames.Select(i=>checked((int)i)).ToArray():hdrAlpha ? NativeGpuExportService.ParityFrames(segment.Slice,segment.Width,segment.Height)
            .Select(f=>checked((int)f)).ToArray() : SampleFrames(segment.FrameCount);
        var expression = string.Join("+", frames.Select(f =>
            "eq(n," + f.ToString(CultureInfo.InvariantCulture) + ")"));
        int width=hdrAlpha||fullResolution?segment.Width:960, height=hdrAlpha||fullResolution?segment.Height:540;
        var format=hdrAlpha?"yuva444p10le":"bgra";
        var filter = hdrAlpha?$"select='{expression}',format={format}":
            $"select='{expression}',scale={width}:{height}:flags=bilinear,format={format}";
        var sampleScript = script + ".samples";
        try
        {
            await File.WriteAllTextAsync(sampleScript, segment.Graph.TrimEnd().TrimEnd(';') +
                $";[vout]{filter}[nativecheck]", token).ConfigureAwait(false);
            var reference = NewTool(softwareInputs.FileName);
            foreach (var arg in softwareInputs.ArgumentList)
                reference.ArgumentList.Add(arg == script ? sampleScript : arg);
            reference.ArgumentList.Add("-/filter_complex");
            reference.ArgumentList.Add(sampleScript);
            reference.ArgumentList.Add("-map");
            reference.ArgumentList.Add("[nativecheck]");
            Finish(reference,format);
            var actual = NewTool(softwareInputs.FileName);
            foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin",
                "-i", destination, "-vf", filter }) actual.ArgumentList.Add(arg);
            Finish(actual,format);
            var bytes=checked(width*height*(hdrAlpha?8:4));
            if(hdrAlpha || fullResolution)
            {
                // One frame per buffer, sequential scheduled decoders. The
                // reference spool is bounded and deleted even on rejection.
                var spool=destination+".alpha-proof";
                var required=checked((long)bytes*frames.Length);
                if(required>4L*1024*1024*1024 ||
                    new DriveInfo(Path.GetPathRoot(Path.GetFullPath(destination))!).AvailableFreeSpace<required+128L*1024*1024)
                    throw new NotSupportedException("Straight-alpha parity exceeds the bounded scratch allowance.");
                using var stored=new FileStream(spool,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,
                    1024*1024,FileOptions.DeleteOnClose|FileOptions.SequentialScan);
                await NativeGpuExportService.ReadSamplesAsync(reference,"HDR alpha reference",frames.Length,bytes,
                    (_,pixels)=>stored.Write(pixels),token).ConfigureAwait(false);
                stored.Position=0;
                var expectedFrame=new byte[bytes];
                await NativeGpuExportService.ReadSamplesAsync(actual,"HDR alpha intermediate",frames.Length,bytes,(i,pixels)=>
                {
                    stored.ReadExactly(expectedFrame);
                    var pass = hdrAlpha ? HdrScopeMath.PassesTenBitAlphaParity(expectedFrame,pixels,width,height) :
                        RenderingFidelityService.Compare(expectedFrame,pixels,RenderingFidelityService.Limits.Native).Passed &&
                        AlphaMatches(expectedFrame,pixels);
                    if(!pass)
                        throw new InvalidDataException($"Native straight-alpha parity failed at frame {frames[i]}.");
                },token).ConfigureAwait(false);
                return;
            }
            var expected = await ReadSamplesAsync(reference, frames.Length, bytes, token);
            var captured = await ReadSamplesAsync(actual, frames.Length, bytes, token);
            for (int i = 0; i < frames.Length; i++)
            {
                var diff = RenderingFidelityService.Compare(expected[i], captured[i],
                    RenderingFidelityService.Limits.Native);
                if (!diff.Passed || !AlphaMatches(expected[i], captured[i]))
                    throw new InvalidDataException($"Native pre-render parity failed at tile frame {frames[i]}.");
            }
        }
        finally { if (File.Exists(sampleScript)) File.Delete(sampleScript); }
    }

    internal static bool AlphaMatches(byte[] expected, byte[] actual)
    {
        if (expected.Length != actual.Length || expected.Length % 4 != 0) return false;
        for (int i = 3; i < expected.Length; i += 4)
            if (expected[i] != actual[i]) return false;
        return true;
    }

    private static ProcessStartInfo NewTool(string tool) => new()
    {
        FileName = tool, UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardOutput = true, RedirectStandardError = true
    };

    private static void Finish(ProcessStartInfo info,string format)
    {
        foreach (var arg in new[] { "-an", "-fps_mode", "passthrough",
            "-threads", "2", "-pix_fmt", format, "-f", "rawvideo", "pipe:1" })
            info.ArgumentList.Add(arg);
    }

    private static async Task<byte[][]> ReadSamplesAsync(ProcessStartInfo info, int count,
        int bytes, CancellationToken token)
    {
        await using var child = await ChildProcess.StartScheduledAsync(info,
            "Native pre-render parity", token, GlobalResourceManager.Priority.Normal,
            cpu: 2, disk: 2, executionLimit: TimeSpan.FromMinutes(3)).ConfigureAwait(false);
        var output = child.Process.StandardOutput.BaseStream;
        var result = new byte[count][];
        for (int i = 0; i < count; i++)
        {
            result[i] = new byte[bytes];
            await output.ReadExactlyAsync(result[i], child.ExecutionToken).ConfigureAwait(false);
        }
        var extra = new byte[1];
        if (await output.ReadAsync(extra, child.ExecutionToken).ConfigureAwait(false) != 0)
            throw new InvalidDataException("Unexpected pre-render parity frame count.");
        await child.Process.WaitForExitAsync(child.ExecutionToken).ConfigureAwait(false);
        var errors = await child.Errors.ConfigureAwait(false);
        child.ThrowIfStopped();
        if (child.Process.ExitCode != 0)
            throw new IOException("Pre-render parity decode failed: " + errors);
        return result;
    }
}
