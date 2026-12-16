using System.Numerics;
using System.Runtime.InteropServices;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Native Phase 5 HLSL layer descriptor. Each stage is a normal source
/// clip, a pre-rasterised title/still, or a source-free adjustment stage.
/// A nested sequence which cannot be isolated faithfully in the native DAG
/// is prepared by the established FFmpeg backend (explicit hybrid mode).
/// </summary>
internal sealed record GpuCompositeLayer(RenderClip Clip,
    double TrackOpacity, IReadOnlyList<ClipMask> Masks,
    ColorGrade BasicGrade, bool Grayscale, bool IsAdjustment = false,
    IReadOnlyList<int[]>? MaskPlans = null, ClipMask? CornerPin = null,
    bool OrderedEffects = false, bool ExactClock = false,
    GpuDeliveryGeometry? DeliveryGeometry = null,int SourceWidth=0,int SourceHeight=0,
    IReadOnlyDictionary<string,GpuOrderedEffect>? GradeLuts=null, int MotionRole = 0, double MotionWindowStart = 0, double MotionWindowDuration = 0);

// All rectangles are origin.xy / size.zw, normalized to their enclosing
// raster. Dedicated source textures contain only the visible fitted image.
internal sealed record GpuDeliveryGeometry(Vector4 Canvas, Vector4 Layer, int RasterWidth, int RasterHeight)
{
    internal static GpuDeliveryGeometry Create(SequenceSettings sequence, int outputWidth,
        int outputHeight, int sourceWidth, int sourceHeight, CanvasFit fit)
    {
        if (!SequenceSettings.IsValid(sequence) || outputWidth < 2 || outputHeight < 2 ||
            sourceWidth is < 2 or > 8192 || sourceHeight is < 2 or > 8192 || !Enum.IsDefined(fit))
            throw new NotSupportedException("Invalid native delivery geometry.");
        var (cw, ch) = sequence.FitWithin(outputWidth, outputHeight);
        // Positive av_rescale_rnd(..., AV_ROUND_NEAR_INF), including the
        // force_divisible_by factor in the denominator before rounding.
        static int Rescale(int value, int numerator, int denominator, int divisible)
        {
            long d = (long)denominator * divisible;
            return checked((int)(((long)value * numerator + d / 2) / d * divisible));
        }
        static Vector4 Rect(int w, int h, int innerW, int innerH) =>
            new((w - innerW) / 2 / (float)w, (h - innerH) / 2 / (float)h,
                innerW / (float)w, innerH / (float)h);
        int divisible = fit == CanvasFit.Fill ? 2 : 1;
        int fromHeight = Rescale(ch, sourceWidth, sourceHeight, divisible);
        int fromWidth = Rescale(cw, sourceHeight, sourceWidth, divisible);
        int lw = fit == CanvasFit.Stretch ? cw : fit == CanvasFit.Fill
            ? Math.Max(cw, fromHeight) : Math.Min(cw, fromHeight);
        int lh = fit == CanvasFit.Stretch ? ch : fit == CanvasFit.Fill
            ? Math.Max(ch, fromWidth) : Math.Min(ch, fromWidth);
        // A pathological source aspect must not cause a huge software proof
        // allocation or a zero-width image on the native path.
        if (lw is < 2 or > 8192 || lh is < 2 or > 8192 || (long)lw * lh > 33_554_432)
            throw new NotSupportedException("Native fitted layer exceeds bounded geometry.");
        // The export-only decoder/WIC path directly produces this raster
        // without first fitting it into the output box. Fill never upscales
        // a letterboxed intermediate; zoom/pan can still reveal the source.
        return new(Rect(outputWidth, outputHeight, cw, ch), Rect(cw, ch, lw, lh), lw, lh);
    }
}

/// <summary>
/// Explicit blittable native ABI: 65376 bytes. The first 22 float4s are the
/// shader header, followed by mask geometry and independent ordered effect descriptors.
/// </summary>
[System.Runtime.CompilerServices.InlineArray(3640)]
internal struct GpuMaskBank
{
    private Vector4 _element0;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct GpuOrderedEffect
{
    public Vector4 Value, First, Second, Flags;
}
[System.Runtime.CompilerServices.InlineArray(StackEffectRules.MaxPerClip)]
internal struct GpuOrderedEffects
{
    private GpuOrderedEffect _element0;
}

[System.Runtime.CompilerServices.InlineArray(8)]
internal struct GpuFlowPrefixSlots { private int _element0; }
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct GpuFlowPrefixValue { public Vector4 Value, Second; }
[System.Runtime.CompilerServices.InlineArray(144)]
internal struct GpuFlowPrefixBank { private GpuFlowPrefixValue _element0; }

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct GpuLayerConstants
{
    public Vector4 Transform, Colour, Colour2, Mask, Transition, MaskControl;
    public Vector4 AdvancedColour, SpatialEffects, Additional, Operation;
    public Vector4 Polygon0, Polygon1, Polygon2, Polygon3;
    public Vector4 Polygon4, Polygon5, Polygon6, Polygon7;
    public Vector4 Effect0, Effect1, Effect2, Effect3;
    public GpuMaskBank MaskBank;
    public GpuOrderedEffects OrderedStack;
    // Dedicated source reconstruction parameters, independent of the effect stack.
    public Vector4 FlowTiming, FlowControl, FlowSamples0, FlowSamples1, FlowAltSamples0, FlowAltSamples1;
    // Eight animated upstream descriptors × eighteen endpoint samples. A zero
    // slot entry denotes no override; otherwise the index is one-based.
    public GpuFlowPrefixSlots FlowPrefixSlots;
    public GpuFlowPrefixBank FlowPrefixValues;
    public const int AbiBytes = 65376;
    public const int MaskVertexBudget = 128;
}

internal sealed class GpuCompositePlan
{
    public const int MaximumVideoSources = 4;
    public const int MaximumStages = 12;
    public IReadOnlyList<GpuCompositeLayer> Layers { get; }
    public IReadOnlyList<string> SourcePaths { get; }
    public string VideoOutputNode { get; }
    internal RenderExecutionGraph Graph { get; }
    /// <summary>True only when the entire complex timeline was explicitly
    /// pre-rendered to SDR before GPU playback. Not live native effect parity.</summary>
    public bool PreparedByFfmpeg { get; }
    internal bool ExactFramePlayback { get; }
    public VideoColourSpace NativeHdrProfile { get; }
    internal bool HasResidentMotion => Layers.Any(l => l.MotionRole != 0);
    private readonly Vector2 _positionSpace;
    private int _liveLayerCount=-1;

    private GpuCompositePlan(IReadOnlyList<GpuCompositeLayer> layers,
        RenderExecutionGraph graph, bool preparedByFfmpeg, VideoColourSpace nativeHdrProfile,
        bool exactFramePlayback, Vector2 positionSpace)
    {
        _positionSpace = positionSpace;
        Layers = Array.AsReadOnly(layers.ToArray());
        SourcePaths = Array.AsReadOnly(layers.Select(NativeMotionResidentPlan.Binding).ToArray());
        Graph = graph;
        VideoOutputNode = graph.VideoOutput ?? throw new InvalidOperationException("Typed graph video output is absent.");
        PreparedByFfmpeg = preparedByFfmpeg;
        ExactFramePlayback = exactFramePlayback;
        NativeHdrProfile = nativeHdrProfile;
    }

    internal static bool SupportsHdrSource(MediaColourInfo? info) =>
        info is { FullRange: false, Rgb: false, Override: SourceColourOverride.Auto } &&
        (info.Detected == SourceColourOverride.Rec709 && info.BitDepth == 8 ||
         info.Detected is SourceColourOverride.Rec2020Pq or SourceColourOverride.Rec2020Hlg &&
            info.BitDepth == 10);

    // PNG originals are allowed only at SDR precision; never quantize a
    // high-bit-depth image to WIC BGRA8 and call it native HDR.
    internal static bool SupportsHdrStill(RenderClip clip)
    {
        if(!clip.IsStillImage || clip.ColourInfo is { Profile: not VideoColourSpace.Rec709 } ||
            clip.ColourInfo is { BitDepth: > 8 } ||
            clip.ColourInfo is { Override: not SourceColourOverride.Auto } ||
            !clip.SourcePath.EndsWith(".png",StringComparison.OrdinalIgnoreCase))return false;
        try
        {
            using var input=File.OpenRead(clip.SourcePath);
            Span<byte> header=stackalloc byte[25];
            input.ReadExactly(header);
            return header[..8].SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}) &&
                header.Slice(12,4).SequenceEqual("IHDR"u8) &&
                header[24] is 1 or 2 or 4 or 8;
        }
        catch(IOException){return false;}
        catch(UnauthorizedAccessException){return false;}
    }

    internal int[] HdrSourceProfiles() => Layers.Select(layer =>
        layer.IsAdjustment ? (int)NativeHdrProfile : layer.Clip.IsStillImage ? 0 :
        (int)(layer.Clip.ColourInfo?.Profile ?? throw new InvalidOperationException("Missing HDR source metadata."))).ToArray();

    // These kernels operate on the declared Rec.2020 signal rather than an
    // SDR proxy. Temporal and complex look/LUT operations remain excluded
    // until independent high-precision equivalence is established.
    private static bool HdrEffect(StackEffect effect) =>
        !UsesEndpointAnimation(effect) && effect.Kind is
        StackEffectKind.Grayscale or StackEffectKind.Sepia or StackEffectKind.Exposure or
        StackEffectKind.Contrast or StackEffectKind.Saturation or StackEffectKind.Gamma or
        StackEffectKind.Blur or StackEffectKind.Sharpen or StackEffectKind.ColourLook or
        StackEffectKind.DirectionalMotionBlur or StackEffectKind.RadialBlur or StackEffectKind.Pixelation;

    // Monitoring and delivery use identical source-raster geometry and
    // transfer-encoded composition. Only the final output consumer differs.
    internal static GpuCompositePlan BuildHdrMonitor(RenderSequence sequence,
        IReadOnlyList<MediaAsset> media, int width, int height)
    {
        var resident = NativeMotionResidentPlan.Enabled && NativeMotionResidentPlan.HasGroups(sequence);
        if (resident && !NativeMotionHdrQualification.Enabled)
            throw new NotSupportedException("Resident HDR confidence monitoring requires explicit runtime qualification.");
        if (!resident) sequence=NativeHdrNestedPlan.Flatten(sequence);
        if (!sequence.FrameRate.IsValid || sequence.Clips.Where(c => !c.IsAudio).Any(c =>
            !NativeGpuExportService.IsFrameAligned(c.Start, sequence.FrameRate) ||
            !NativeGpuExportService.IsFrameAligned(c.Duration, sequence.FrameRate) ||
            (!c.IsStillImage && !c.IsAdjustmentLayer && !GpuOpticalFlowTiming.WantsFlow(c) &&
                !NativeGpuExportService.IsFrameAligned(c.SourceIn, sequence.FrameRate))))
            throw new NotSupportedException("Unified HDR requires frame-aligned video edits.");
        var plan=Build(sequence, media, nativeHdr: true, exactFramePlayback: true,
            deliveryCanvas: true, deliveryWidth: width, deliveryHeight: height);
        // Offline delivery has independent pixel proof. Live monitoring does
        // not: do not silently display unqualified transfer/effect kernels.
        if (resident)
        {
            NativeMotionHdrQualification.ValidateAdmission(plan,width,height);
            return plan; // OpenHdrMonitor must prove this exact session before returning.
        }
        foreach(var layer in plan.Layers)
        {
             if(layer.IsAdjustment || layer.OrderedEffects || layer.Masks.Count!=0 ||
                layer.Clip.IsStillImage || layer.Clip.ColourInfo?.Profile!=plan.NativeHdrProfile)
                throw new NotSupportedException("Live HDR transfer/effects require independent parity qualification; use colour-managed preview or a validated HDR cache.");
        }
        return plan;
    }

    // One bounded compositor owns the HWND for the whole session. Cached
    // stages replace, rather than overlay, all live stages in their interval.
    internal static GpuCompositePlan CombineHdrCache(GpuCompositePlan? live,
        IReadOnlyList<GpuCompositePlan> cached)
    {
        if(cached.Count==0)throw new ArgumentException("No cached HDR stages.");
        if(live?.HasResidentMotion == true || cached.Any(p => p.HasResidentMotion))
            throw new NotSupportedException("Resident motion requires an independent live HDR session.");
        var basis=live??cached[0];
        var layers=(live?.Layers??Array.Empty<GpuCompositeLayer>()).Concat(cached.SelectMany(p=>p.Layers)).ToArray();
        if(cached.Any(p=>p.NativeHdrProfile!=basis.NativeHdrProfile || p._positionSpace!=basis._positionSpace ||
                p.Layers.Count!=1 || p.Graph.Snapshot.FrameRate!=basis.Graph.Snapshot.FrameRate) ||
            layers.Length>MaximumStages || layers.Count(l=>!l.IsAdjustment && !l.Clip.IsStillImage)>MaximumVideoSources ||
            layers.Sum(l=>l.DeliveryGeometry is {} g?(long)g.RasterWidth*g.RasterHeight:0)>67_108_864)
            throw new NotSupportedException("HDR cache plus live stages exceed persistent decoder/raster capacity.");
        return new GpuCompositePlan(layers,basis.Graph,false,basis.NativeHdrProfile,true,basis._positionSpace)
            { _liveLayerCount=live?.Layers.Count??0 };
    }

    internal double[] HdrCacheWarmTimes() => _liveLayerCount<0?Array.Empty<double>():
        Layers.Skip(_liveLayerCount).Select(l=>l.Clip.Start).Distinct().ToArray();

    internal GpuCompositePlan ResizeHdrMonitor(int width,int height)
    {
        if(NativeHdrProfile==VideoColourSpace.Rec709)throw new NotSupportedException("HDR resize requires native HDR.");
        if (HasResidentMotion && Math.Abs(width / (double)height - 16d / 9d) > .001)
            throw new NotSupportedException("Resident motion resize requires a matching canvas.");
        if(HasResidentMotion)
            return BuildHdrMonitor(Graph.Snapshot,Array.Empty<MediaAsset>(),width,height);
        var settings=Graph.Snapshot.Settings;
        var layers=Layers.Select(l=>l.IsAdjustment?l:l with {
            DeliveryGeometry=GpuDeliveryGeometry.Create(settings,width,height,l.SourceWidth,l.SourceHeight,l.Clip.Fit)
        }).ToArray();
        ValidateHdrScratchBudget(layers,width,height,NativeHdrProfile);
        if(layers.Sum(l=>l.DeliveryGeometry is {} g?(long)g.RasterWidth*g.RasterHeight:0)>67_108_864)
            throw new NotSupportedException("HDR resized raster capacity exceeded.");
        var fitted=settings.FitWithin(width,height);
        var position=settings.FitWithin(960,540);
        return new GpuCompositePlan(layers,Graph,PreparedByFfmpeg,NativeHdrProfile,true,
            new Vector2(position.Width,position.Width*(float)fitted.Height/fitted.Width)) { _liveLayerCount=_liveLayerCount };
    }

    public static GpuCompositePlan Build(RenderSequence sequence,
        IReadOnlyList<MediaAsset> media, bool preparedByFfmpeg = false,
        GpuCompositePlan? previous = null, bool nativeHdr = false, bool exactFramePlayback = false,
        bool deliveryCanvas = false, int deliveryWidth = 0, int deliveryHeight = 0)
    {
        using var timing = RendererProfiler.Measure("GPU native advanced graph planning");
        if (NativeMotionResidentPlan.Enabled && NativeMotionResidentPlan.HasGroups(sequence))
            return BuildResidentMotion(sequence, media, preparedByFfmpeg, nativeHdr,
                exactFramePlayback, deliveryCanvas, deliveryWidth, deliveryHeight);
        var authoritative = sequence;
        if (!nativeHdr || deliveryCanvas)
            sequence = NativeMotionCompositionPlan.Flatten(sequence, allowHdrSingleLayer: nativeHdr && deliveryCanvas);
        if(nativeHdr && deliveryCanvas) sequence=NativeHdrNestedPlan.Flatten(sequence);
        if (sequence.Clips.Any(c => c.PreviewIntermediate is not null))
            throw new NotSupportedException("Alpha-preserving FFV1 clip intermediates use software video preview.");
        if (sequence.VideoPrerollFrames != 0)
            throw new NotSupportedException("Pre-rolled video windows require the software timeline clock.");
        var working = sequence.ColourSettings?.WorkingSpace ?? VideoColourSpace.Rec709;
        if (nativeHdr && (working is not (VideoColourSpace.Rec2020Pq or VideoColourSpace.Rec2020Hlg) || preparedByFfmpeg))
            throw new NotSupportedException("Native HDR requires an original PQ or HLG sequence.");
        if (!nativeHdr && working != VideoColourSpace.Rec709)
            throw new NotSupportedException(
                "PQ/HLG/Rec.2020 requires explicit FFmpeg tone-mapped preparation " +
                "before SDR D3D11VA display; raw HDR must not be converted as Rec.709.");
        if (!deliveryCanvas && Math.Abs(sequence.Settings.AspectRatio - 16d / 9d) > .001)
            throw new NotSupportedException(
                "Native phase 5 hardware compositing currently uses a 16:9 canvas.");

        var aspect = deliveryCanvas ? sequence.Settings.AspectRatio : 16d / 9d;
        var positionSpace = sequence.Settings.FitWithin(960, 540);
        if (deliveryCanvas)
        {
            if (deliveryWidth == 0) deliveryWidth = sequence.Settings.Width;
            if (deliveryHeight == 0) deliveryHeight = sequence.Settings.Height;
            if (!SequenceSettings.IsValid(sequence.Settings) ||
                deliveryWidth is < 128 or > 3840 || deliveryHeight is < 128 or > 2160 ||
                (deliveryWidth & 1) != 0 || (deliveryHeight & 1) != 0)
                throw new NotSupportedException("Invalid native delivery canvas.");
        }
        var outputCanvas = deliveryCanvas
            ? sequence.Settings.FitWithin(deliveryWidth, deliveryHeight) : (Width: 960, Height: 540);
        bool letterboxed = deliveryCanvas &&
            (outputCanvas.Width != deliveryWidth || outputCanvas.Height != deliveryHeight);
        var graph = RenderExecutionGraphBuilder.Build(sequence,
            new RenderGraphRequest(deliveryCanvas ? positionSpace.Width : 960,
                deliveryCanvas ? positionSpace.Height : 540, working,
                IncludeVideo: true, IncludeAudio: false),
            ReferenceEquals(authoritative, sequence) && previous?.PreparedByFfmpeg == false && !preparedByFfmpeg
                ? previous.Graph : null);
        var nodes = graph.Nodes.Where(node => node.Stage is
            RenderStage.VideoComposite or RenderStage.VideoAdjustment).ToArray();
        if (nodes.Length is < 1 or > MaximumStages)
            throw new NotSupportedException(
                "The bounded HLSL compositor supports 1–12 ordered stages.");
        if (nodes.Count(n => n.Stage == RenderStage.VideoComposite &&
                n.Operation is RenderCompositeOperation { Clip.IsStillImage: false })
            > MaximumVideoSources)
            throw new NotSupportedException(
                "A native timeline supports at most four persistent D3D11VA video decoders.");

        bool clockEffects = !nativeHdr && !preparedByFfmpeg && sequence.Clips.Any(c =>
            c.Effects.EffectStack?.Any(e => e.Enabled && e.Kind!=StackEffectKind.OpticalFlowMotionBlur && (StackEffectRules.IsTemporal(e.Kind) || StackEffectRules.HasParameterKeys(e) ||
                e.Kind == StackEffectKind.AnimatedFilmGrain)) == true);
        if (sequence.Clips.Any(GpuOpticalFlowTiming.WantsFlow) &&
            sequence.Clips.Any(c => !c.IsAudio && (!NativeGpuExportService.IsFrameAligned(c.Start, sequence.FrameRate) ||
                !NativeGpuExportService.IsFrameAligned(c.Duration, sequence.FrameRate) ||
                (!GpuOpticalFlowTiming.WantsFlow(c) && !c.IsStillImage && !c.IsAdjustmentLayer &&
                 !NativeGpuExportService.IsFrameAligned(c.SourceIn, sequence.FrameRate)))))
            throw new NotSupportedException("Native optical flow requires frame-aligned timeline stages.");
        int temporalStages = 0;
        int flowStages = 0;
        var list = new List<GpuCompositeLayer>();
        foreach (var node in nodes)
        {
            var adjustment = node.Stage == RenderStage.VideoAdjustment;
            RenderClip clip;
            TimelineTrack? track;
            if (adjustment && node.Operation is RenderAdjustmentOperation adj)
            {
                clip = adj.Clip;
                track = adj.Track;
            }
            else if (!adjustment && node.Operation is RenderCompositeOperation comp)
            {
                clip = comp.Clip;
                track = comp.Track;
            }
            else throw new InvalidOperationException(
                "The typed graph supplied an unexpected HLSL operation payload.");

            var fx = clip.Effects;
            bool shutter = GpuOpticalFlowTiming.HasShutter(clip);
            bool flow = clip.TimeRemap.Enabled || shutter;
            if (flow && (!GpuOpticalFlowTiming.Enabled || (nativeHdr && !deliveryCanvas) || preparedByFfmpeg || adjustment || clip.IsStillImage ||
                (clip.TimeRemap.Enabled && clip.TimeRemap.FrameInterpolation != TimeRemapInterpolation.OpticalFlow) ||
                !ClipTimeRemap.IsValid(clip.TimeRemap) || ++flowStages > MaximumVideoSources))
                throw new NotSupportedException("Native optical flow requires original supported video stages.");
            // Native timestamp requests do not implement the phase-preserving
            // software resampling lattice. Prepared CFR media is the only
            // exception: its frames have already been selected by FFmpeg.
            if (!preparedByFfmpeg && clip.StableVideoClock && !clockEffects && !flow)
                throw new NotSupportedException("Source frame clock requires phase-preserving FFmpeg preparation.");
            if (clockEffects && !flow && (!NativeGpuExportService.IsFrameAligned(clip.Start, sequence.FrameRate) ||
                !NativeGpuExportService.IsFrameAligned(clip.Duration, sequence.FrameRate) ||
                (!clip.IsStillImage && !adjustment &&
                 !NativeGpuExportService.IsFrameAligned(clip.SourceIn, sequence.FrameRate))))
                throw new NotSupportedException("Native clock effects require frame-aligned edits and source in-points.");
            if (clip.SourceCorrection is { IsNeutral: false } ||
                clip.SourceEffects?.Any(e => e.Enabled && !StackEffectRules.IsAudio(e.Kind)) == true ||
                clip.IsAudio || clip.NestedSequence is not null ||
                clip.PreviewVideoPath is not null ||
                clip.VideoFadeLead > .001 ||
                clip.CaptionText is not null ||
                fx.Key is { Mode: not VideoKeyMode.Off } ||
                !Enum.IsDefined(clip.VideoTransition) ||
                (!adjustment &&
                    clip.VideoTransition == VideoTransitionKind.FadeThroughBlack) ||
                (adjustment && clip.VideoTransition is not
                    (VideoTransitionKind.None or VideoTransitionKind.Dissolve)) ||
                (clip.IsAdjustmentLayer && !adjustment))
                throw new NotSupportedException(
                    "This timeline contains video effects not safely executable " +
                    "by the Phase 5 HLSL backend. Use explicit FFmpeg preparation.");

            if (nativeHdr && (
                (!adjustment && (clip.IsStillImage ? !deliveryCanvas || !SupportsHdrStill(clip) :
                    !SupportsHdrSource(clip.ColourInfo) || (!deliveryCanvas && clip.ColourInfo!.Profile!=working))) ||
                (adjustment && !deliveryCanvas) || clip.BlendMode != ClipBlendMode.Normal ||
                (fx.Grade is { Enabled:true, IsNeutral:false } hdrGrade &&
                    (!deliveryCanvas || !HdrGrade(hdrGrade))) ||
                (!deliveryCanvas && fx.EffectPreset!=ClipEffectPreset.None) ||
                fx.EffectStack?.Any(e=>e.Enabled && e.Kind!=StackEffectKind.OpticalFlowMotionBlur && !StackEffectRules.IsAudio(e.Kind) &&
                    (!deliveryCanvas || !HdrEffect(e) ||
                     (e.Kind==StackEffectKind.ColourLook && (e.Grade is null || !HdrGrade(e.Grade)))))==true ||
                fx.Masks?.Any(m=>m.Enabled && (!deliveryCanvas || m.Application==MaskApplication.CornerPin))==true ||
                clip.SoftwareEffectStack is not null || Math.Abs(clip.SoftwareEffectTimeOffset)>1e-8 ||
                (!deliveryCanvas && clip.VideoTransition is not (VideoTransitionKind.None or VideoTransitionKind.Dissolve)) ||
                (clip.VideoTransition==VideoTransitionKind.None && (clip.VideoFadeIn!=0 || clip.VideoFadeOut!=0))))
                throw new NotSupportedException("Native HDR effect, source or blend mode requires colour-managed preparation.");
            if ((!nativeHdr && clip.ColourInfo is { Profile: not VideoColourSpace.Rec709 }) ||
                ((!deliveryCanvas || !clip.IsStillImage) &&
                    (clip.ColourInfo?.FullRange == true || clip.ColourInfo?.Rgb == true)))
                throw new NotSupportedException(
                    "Non-Rec.709 or full-range media needs colour-managed preparation.");

            if (clip.Keyframes.Any(k => k.Property is not
                    (ClipKeyframeProperty.Rotation or
                     ClipKeyframeProperty.Zoom or
                     ClipKeyframeProperty.PositionX or
                     ClipKeyframeProperty.PositionY or
                     ClipKeyframeProperty.AdjustmentStrength or
                     ClipKeyframeProperty.VolumeDb)))
                throw new NotSupportedException(
                    "Unsupported keyframes need the FFmpeg expression backend.");

            if (adjustment && (fx.HasVideoTransform &&
                (Math.Abs(fx.RotationDegrees) > 1e-5 ||
                 Math.Abs(fx.Zoom - 1) > 1e-5 ||
                 Math.Abs(fx.PositionX) > 1e-5 ||
                 Math.Abs(fx.PositionY) > 1e-5)))
                throw new NotSupportedException(
                    "Adjustment layers may not transform their accumulated composite.");

            var stack = fx.EffectStack?.Where(e => e.Enabled && (e.Kind!=StackEffectKind.OpticalFlowMotionBlur || GpuOpticalFlowTiming.IsActiveShutter(e))).ToArray() ??
                Array.Empty<StackEffect>();
            if (stack.Any(e => !StackEffectRules.IsValid(e, isAudio: false)))
                throw new NotSupportedException("Invalid native effect parameters.");
            int upstreamCount=0;
            if (shutter) {
                var index=Array.FindIndex(stack,GpuOpticalFlowTiming.IsActiveShutter);
                if(index<0 || stack.Count(GpuOpticalFlowTiming.IsActiveShutter)!=1 ||
                    StackEffectRules.HasParameterKeys(stack[index]))
                    throw new NotSupportedException("Native optical flow supports one bounded shutter stage.");
                upstreamCount=index;
                // A bounded per-sample bank carries animated upstream values;
                // the static descriptor topology, LUT identity and endpoint
                // ranges stay shared across the exposure.
                if(stack.Take(index).Any(e=>StackEffectRules.IsTemporal(e.Kind)) ||
                    stack.Take(index).Count(e=>StackEffectRules.HasKeys(e) || e.Kind==StackEffectKind.AnimatedFilmGrain)>8)
                    throw new NotSupportedException("Optical shutter prefix exceeds animated/temporal/alpha support.");
                stack=stack.Where(e=>e.Kind!=StackEffectKind.OpticalFlowMotionBlur).ToArray();
            }
            if (stack.Length > StackEffectRules.MaxPerClip || stack.Any(e => !NativeEffect(e.Kind)))
                throw new NotSupportedException("Native GPU supports up to 32 stack effects.");
            if(stack.Any(e=>(e.Kind is StackEffectKind.FilmGrain or StackEffectKind.AnimatedFilmGrain) && e.GrainHashVersion!=1))
                throw new NotSupportedException("Legacy sine grain retains its original software appearance.");
            int temporalCount = stack.Count(e => StackEffectRules.IsTemporal(e.Kind));
            if (temporalCount != 0 && (flow || !clockEffects || adjustment || clip.IsStillImage ||
                temporalCount != 1 || !StackEffectRules.IsTemporal(stack[0].Kind) || ++temporalStages > 1))
                throw new NotSupportedException("Native temporal effects require one first-pass video effect in the timeline.");
            // Advanced grading is experimental delivery-only until live
            // pixel/clock qualification. Do not bypass this with a preview
            // plan or admit unsupported HDR formats through the SDR shader.
            bool experimentalGrade = NativeAdvancedGrade.Enabled && deliveryCanvas && !nativeHdr && !preparedByFfmpeg;
            if (stack.Any(e => e.Kind == StackEffectKind.ColourLook &&
                (e.Grade is null || !SupportedGrade(e.Grade,experimentalGrade) || !e.Grade.Enabled ||
                    (NativeAdvancedGrade.StageCount(e.Grade)>0 && UsesEndpointAnimation(e) && !experimentalGrade))))
                throw new NotSupportedException("Native Colour Look requires supported grade stages; advanced animated looks require opt-in delivery.");
            // A complex animated look contains a group header and both
            // complete endpoint programs; count all descriptors before packing.
            int stackedSecondaries = stack.Where(e => e.Kind == StackEffectKind.ColourLook)
                .Sum(e => {
                    int stages=NativeAdvancedGrade.StageCount(e.Grade!);
                    return stages>0 && UsesEndpointAnimation(e) ? 2*(1+stages) : stages;
                });

            var activeMasks = fx.Masks?.Where(m => m.Enabled).ToArray() ??
                Array.Empty<ClipMask>();
            if (activeMasks.Length > ClipMask.MaxPerClip || activeMasks.Any(m =>
                m.LegacyFeather ||
                !ClipMask.IsValid(m, clip.FullMaskDuration) ||
                m.TessellationPlan(Math.Max(sequence.Settings.Width,sequence.Settings.Height)).Sum() > GpuLayerConstants.MaskVertexBudget))
                throw new NotSupportedException(
                    "Native mask bank exceeds its validated four-mask/128 vertices per mask budget.");
            var pins=activeMasks.Where(m=>m.Application==MaskApplication.CornerPin).ToArray();
            var masks=activeMasks.Where(m=>m.Application!=MaskApplication.CornerPin).ToArray();
            var pin=pins.FirstOrDefault();
            var grade = fx.Grade is { Enabled: true } g ? g : new ColorGrade();
            var sourceAsset = adjustment ? null : media.FirstOrDefault(m => string.Equals(m.FilePath,
                clip.SourcePath, StringComparison.OrdinalIgnoreCase));
            if (nativeHdr && !adjustment && !clip.IsStillImage &&
                (sourceAsset is not { HasVideo:true, IsMissing:false } ||
                 !SupportsHdrSource(sourceAsset.ColourInfo) ||
                 sourceAsset.ColourInfo!.Profile!=clip.ColourInfo!.Profile ||
                 sourceAsset.ColourInfo.BitDepth!=clip.ColourInfo.BitDepth))
                throw new NotSupportedException("Native HDR requires matching original source colour metadata.");
            if(nativeHdr && clip.IsStillImage && (sourceAsset is null ||
                sourceAsset.ColourInfo is { Profile:not VideoColourSpace.Rec709 } ||
                sourceAsset.ColourInfo is { BitDepth:>8 }))
                throw new NotSupportedException("Native HDR PNG requires SDR original metadata.");
            if (flow && (sourceAsset is null || !sourceAsset.HasVideo || sourceAsset.RotationDegrees!=0 ||
                (nativeHdr ? !SupportsHdrSource(sourceAsset.ColourInfo) :
                    sourceAsset.ColourInfo is not { Profile: VideoColourSpace.Rec709, BitDepth: 8, FullRange: false, Rgb: false }) ||
                !GpuOpticalFlowTiming.IsSupportedSourceRange(clip, sequence.FrameRate, sourceAsset.DurationSeconds) ||
                (shutter && !clip.TimeRemap.Enabled && fx.EffectStack?.Any(e=>GpuOpticalFlowTiming.IsActiveShutter(e) &&
                    e.AmountKeys is { Count: > 0 } && StackEffectRules.Endpoints(e,0) is { Low: <= 1e-6 })==true &&
                    (!NativeGpuExportService.HasExactVideoCadence(sourceAsset,sequence.FrameRate) ||
                    !NativeGpuExportService.IsFrameAligned(clip.SourceIn,sequence.FrameRate))))
                throw new NotSupportedException("Native optical flow requires a known source duration and valid source range.");
            GpuDeliveryGeometry? geometry = null;
            if (deliveryCanvas && !adjustment)
            {
                if (sourceAsset is null || sourceAsset.IsMissing || sourceAsset.Width <= 0 ||
                    sourceAsset.Height <= 0 || sourceAsset.RotationDegrees != 0)
                    throw new NotSupportedException("Native delivery requires known original source geometry.");
                bool differentAspect = (long)sourceAsset.Width * outputCanvas.Height !=
                    (long)sourceAsset.Height * outputCanvas.Width;
                // All HDR delivery stages use explicit source rasters, even
                // a same-aspect Fit. This selects the original signal-space
                // matrix carrier rather than the viewer's PQ conversion.
                // Same-aspect transformed SDR must also use pixel-space
                // geometry; the viewer's normalized UV rotation would skew
                // a non-square canvas and ignores integer scale rounding.
                bool pixelTransform = pin is null && temporalCount == 0 &&
                    (Math.Abs(fx.Zoom-1) > .0001 || Math.Abs(fx.RotationDegrees) > .0001 ||
                     Math.Abs(fx.PositionX) > .0001 || Math.Abs(fx.PositionY) > .0001 ||
                     clip.Keyframes.Any(k=>k.Property is ClipKeyframeProperty.Zoom or
                         ClipKeyframeProperty.Rotation or ClipKeyframeProperty.PositionX or ClipKeyframeProperty.PositionY) ||
                     clip.VideoTransition != VideoTransitionKind.None);
                if (nativeHdr || differentAspect || letterboxed || pixelTransform || (clip.Fit != CanvasFit.Fit && pin is null))
                {
                    if (pin is not null || temporalCount != 0)
                        throw new NotSupportedException("Mixed-aspect corner pin and temporal history require software rendering.");
                    geometry = GpuDeliveryGeometry.Create(sequence.Settings, deliveryWidth, deliveryHeight,
                        sourceAsset.Width, sourceAsset.Height, clip.Fit);
                }
            }
            // The first native projective path is deliberately restricted
            // to canvas-stretched, neutral overlays. The software pipeline
            // evaluates masks/effects before the warp, then transforms it;
            // applying those operations after a single GPU sampling pass
            // would silently change filtering and edge alpha.
            if(pin is not null && (pins.Length!=1 || adjustment || clip.Fit!=CanvasFit.Stretch ||
                masks.Length!=0 || stack.Length!=0 || fx.EffectPreset!=ClipEffectPreset.None ||
                !grade.IsNeutral || Math.Abs(fx.Zoom-1)>1e-6 ||
                Math.Abs(fx.RotationDegrees)>1e-6 || Math.Abs(fx.PositionX)>1e-6 ||
                Math.Abs(fx.PositionY)>1e-6 ||
                clip.Keyframes.Any(k=>k.Property is ClipKeyframeProperty.Zoom or
                    ClipKeyframeProperty.Rotation or ClipKeyframeProperty.PositionX or ClipKeyframeProperty.PositionY) ||
                clip.VideoTransition is not (VideoTransitionKind.None or VideoTransitionKind.Dissolve)))
                throw new NotSupportedException("Native corner pin requires a neutral Stretch overlay without other video masks/effects or motion transitions.");
            // The ordered raster path is initially limited to original SDR,
            // neutral grade, canvas-relative expanded effects and no masks.
            // Retain the existing masked single-pass path where supported.
            bool legacySpatialConflict =
                (stack.Any(e=>e.Kind is StackEffectKind.Blur or StackEffectKind.Sharpen) &&
                    (!grade.IsNeutral || fx.EffectPreset!=ClipEffectPreset.None)) ||
                stack.Skip(1).Any(e => e.Kind is StackEffectKind.Blur or StackEffectKind.Sharpen) ||
                stack.Count(e => e.Kind is StackEffectKind.Blur or StackEffectKind.Sharpen) > 1;
            bool expandedKind = stack.Any(e => ExpandedSpatial(e.Kind) || NewRasterEffect(e.Kind) ||
                e.Kind is StackEffectKind.Vignette or StackEffectKind.LensFlare);
            bool animatedEndpoints = stack.Any(UsesEndpointAnimation);
            var secondaryCount = NativeAdvancedGrade.StageCount(grade);
            if ((secondaryCount != 0 || stackedSecondaries != 0) &&
                (!ColorGrade.IsValid(grade) || nativeHdr || preparedByFfmpeg || !SupportedGrade(grade,experimentalGrade)))
                throw new NotSupportedException("Native secondaries require original SDR, supported upstream primary grade and bounded stack.");
            if (stack.Length + secondaryCount + stackedSecondaries > StackEffectRules.MaxPerClip)
                throw new NotSupportedException("Expanded native colour-look descriptors exceed the ordered stack budget.");
            bool shutterPrefix=shutter && (upstreamCount>0 || !grade.IsNeutral || fx.EffectPreset!=ClipEffectPreset.None);
            bool shutterEffectMask=shutter && activeMasks.Any(m=>m.Application==MaskApplication.Effects);
            if(shutter && activeMasks.Any(m=>m.Application==MaskApplication.CornerPin) ||
                shutterEffectMask && nativeHdr && clip.ColourInfo?.Profile!=working)
                throw new NotSupportedException("Optical shutter corner-pin or mixed-transfer effect masks require software rendering.");
            bool orderedEffects = shutterPrefix || shutterEffectMask || secondaryCount != 0 || stackedSecondaries != 0 || stack.Length > 4 || animatedEndpoints || stack.Any(e => NewRasterEffect(e.Kind)) ||
                (expandedKind && (!grade.IsNeutral || fx.EffectPreset != ClipEffectPreset.None)) ||
                legacySpatialConflict ||
                (stack.Length > 1 && stack.Any(e => ExpandedSpatial(e.Kind))) ||
                (stack.Any(e => e.Kind is StackEffectKind.Vignette or StackEffectKind.LensFlare) &&
                    stack.Any(e => e.Kind is not (StackEffectKind.Vignette or StackEffectKind.LensFlare)));
            // Dedicated SDR source rasters run the existing ordered stack
            // before transform, even for a single grade/preset. Masks are
            // subsequently baked on the source raster, not the canvas.
            if ((geometry is not null || nativeHdr && adjustment) &&
                (stack.Length != 0 || fx.EffectPreset != ClipEffectPreset.None || !grade.IsNeutral))
                orderedEffects = true;
            if (flow && (clip.SoftwareEffectStack is not null ||
                Math.Abs(clip.SoftwareEffectTimeOffset)>1e-8 ||
                (geometry is { } raster && (raster.RasterWidth < 8 || raster.RasterHeight < 8 ||
                    raster.RasterWidth > 4096 || raster.RasterHeight > 2160))))
                throw new NotSupportedException("Native optical flow requires bounded source rasters.");
            bool expanded = orderedEffects || expandedKind;
            if (expanded && ((!nativeHdr && clip.ColourInfo?.BitDepth > 8) || clip.SoftwareEffectStack is not null ||
                Math.Abs(clip.SoftwareEffectTimeOffset) > 1e-8))
                throw new NotSupportedException("Expanded native effects need an original SDR stack.");
            if (temporalCount != 0 && (!grade.IsNeutral || fx.EffectPreset != ClipEffectPreset.None))
                throw new NotSupportedException("Temporal history requires neutral source pixels before the first stack pass.");
            if (orderedEffects && (activeMasks.Any(m => m.Application == MaskApplication.CornerPin) ||
                (adjustment && stack.Any(e => e.Kind == StackEffectKind.DropShadow))))
                throw new NotSupportedException("Ordered GPU supports effect and visibility masks, but not corner pin or adjustment shadow.");
            if (geometry is null &&
                (stack.Any(e => ExpandedSpatial(e.Kind) || NewRasterEffect(e.Kind)) || orderedEffects))
            {
                if ((!orderedEffects && (stack.Count(e => ExpandedSpatial(e.Kind)) != 1 ||
                    !ExpandedSpatial(stack[0].Kind) ||
                    stack.Any(e => !ExpandedSpatial(e.Kind) &&
                        e.Kind is not (StackEffectKind.Vignette or StackEffectKind.LensFlare)))) ||
                    Math.Abs(fx.RotationDegrees) > 1e-6 ||
                    clip.Keyframes.Any(k => k.Property == ClipKeyframeProperty.Rotation) ||
                    (!orderedEffects && (Math.Abs(fx.Zoom - 1) > 1e-6 ||
                        Math.Abs(fx.PositionX) > 1e-6 || Math.Abs(fx.PositionY) > 1e-6 ||
                        clip.Keyframes.Any(k => k.Property is ClipKeyframeProperty.Zoom or
                            ClipKeyframeProperty.PositionX or ClipKeyframeProperty.PositionY))) ||
                    (adjustment && clip.Keyframes.Any(k => k.Property is ClipKeyframeProperty.Zoom or
                        ClipKeyframeProperty.PositionX or ClipKeyframeProperty.PositionY)) ||
                    clip.VideoTransition is not (VideoTransitionKind.None or VideoTransitionKind.Dissolve))
                    throw new NotSupportedException("Native raster effects require supported amount animation, no rotation, and supported transform/transition order.");
            }
            if (!orderedEffects && (fx.EffectPreset is ClipEffectPreset.Blur or ClipEffectPreset.Sharpen) &&
                stack.Any(e => e.Kind is StackEffectKind.Blur or StackEffectKind.Sharpen))
                throw new NotSupportedException("Combined legacy and stack spatial effects require software parity.");
            if (!SupportedGrade(grade,experimentalGrade))
                throw new NotSupportedException(
                    "Advanced LUTs, curves and three-way wheels require colour-managed software or opt-in parity-gated native delivery.");
            Dictionary<string,GpuOrderedEffect>? gradeLuts=null;
            if(experimentalGrade)
            {
                foreach(var look in stack.Where(e=>e.Kind==StackEffectKind.ColourLook).Select(e=>e.Grade!).Append(grade))
                {
                    if(!look.Enabled || string.IsNullOrEmpty(look.CubeLutPath))continue;
                    gradeLuts??=new(StringComparer.OrdinalIgnoreCase);
                    if(!gradeLuts.ContainsKey(look.CubeLutPath))
                        gradeLuts.Add(look.CubeLutPath,NativeAdvancedGrade.StageLut(look.CubeLutPath));
                }
            }

            if (adjustment && letterboxed)
                throw new NotSupportedException("Letterboxed adjustment layers require the software canvas.");
            if (!adjustment)
            {
                // Preserve the existing preview and spatial-effect admission.
                if (geometry is null && clip.IsStillImage && expanded)
                {
                    var still = media.FirstOrDefault(m => string.Equals(m.FilePath,
                        clip.SourcePath, StringComparison.OrdinalIgnoreCase));
                    if (still is null || still.Height <= 0 || still.RotationDegrees != 0 ||
                        Math.Abs(still.Width / (double)still.Height - aspect) > .005)
                        throw new NotSupportedException("Canvas-relative effects need a canvas-matched native source.");
                }
                if (geometry is null && clip.IsStillImage && masks.Length > 0)
                {
                    var stillMaskAsset = media.FirstOrDefault(m => string.Equals(m.FilePath,
                        clip.SourcePath, StringComparison.OrdinalIgnoreCase));
                    if (stillMaskAsset is not null && (stillMaskAsset.Height <= 0 ||
                        Math.Abs(stillMaskAsset.Width/(double)stillMaskAsset.Height - aspect) > .005 ||
                        stillMaskAsset.RotationDegrees != 0))
                        throw new NotSupportedException("Non-canvas still masks require fitted-raster software rendering.");
                }
                if (!File.Exists(clip.SourcePath) ||
                    clip.IsStillImage && !clip.SourcePath.EndsWith(
                        ".png", StringComparison.OrdinalIgnoreCase))
                    throw new NotSupportedException(
                        "Native motion graphics require a generated PNG still or " +
                        "an available GPU-decodable video.");
                if (geometry is null && clip.Fit != CanvasFit.Fit && !(pin is not null && clip.Fit==CanvasFit.Stretch))
                    throw new NotSupportedException(
                        "Canvas fill/stretch and unusual pixel aspect ratios " +
                        "require FFmpeg preparation.");
                if (!clip.IsStillImage)
                {
                    var asset = media.FirstOrDefault(m =>
                        string.Equals(m.FilePath, clip.SourcePath,
                            StringComparison.OrdinalIgnoreCase));
                    if (!flow && !preparedByFfmpeg && asset is not null &&
                        TimelineRenderService.RequiresStableSourceClock(asset, sequence.FrameRate,
                            false, false, false, false))
                        throw new NotSupportedException("Native preview requires matching source/sequence cadence.");
                    if (!flow && clockEffects && (asset is null || asset.VariableFrameCadence == true ||
                        !asset.HasVideo || !double.IsFinite(asset.FramesPerSecond) ||
                        Math.Abs(asset.FramesPerSecond - sequence.FramesPerSecond) > .001))
                        throw new NotSupportedException("Native clock effects require matching source cadence; exact PTS is verified by the decoder.");
                    if (asset is null || asset.IsMissing ||
                        asset.Width <= 0 || asset.Height <= 0 ||
                        (geometry is null && Math.Abs(asset.Width / (double)asset.Height - aspect) > .005) ||
                        asset.RotationDegrees != 0)
                        throw new NotSupportedException(
                            "Native decoding needs available unrotated canvas-matched media.");
                }
                // GPU compositor can rasterise the existing Skia title PNG.
                // The metadata remains editable; motion is animated on GPU.
            }

            list.Add(new GpuCompositeLayer(clip, track?.Opacity ?? 1,
                masks, grade,
                fx.EffectPreset == ClipEffectPreset.Grayscale, adjustment,
                masks.Select(m=>m.TessellationPlan(Math.Max(sequence.Settings.Width,sequence.Settings.Height))).ToArray(),pin,orderedEffects,clockEffects && !flow,geometry,
                sourceAsset?.Width??0,sourceAsset?.Height??0,gradeLuts));
        }

        if(nativeHdr && deliveryCanvas) ValidateHdrScratchBudget(list,deliveryWidth,deliveryHeight,working);
        if (list.Sum(l => l.DeliveryGeometry is { } g ? (long)g.RasterWidth * g.RasterHeight : 0L) > 67_108_864)
            throw new NotSupportedException("Native delivery source raster budget exceeded.");
        RendererProfiler.Observe("Incremental graph reused nodes", graph.Delta.ReusedNodes);
        RendererProfiler.Observe("Incremental graph reused subtrees", graph.ReusedSubtrees);
        RendererProfiler.Observe("Incremental graph dirty nodes", graph.Delta.DirtyNodes.Count);
        // Native flattening is video-only execution lowering, never the
        // timeline snapshot exposed to audio/master and invalidation callers.
        if (!ReferenceEquals(authoritative, sequence))
            graph = RenderExecutionGraphBuilder.Build(authoritative, graph.Request);
        return new GpuCompositePlan(list, graph, preparedByFfmpeg, nativeHdr ? working : VideoColourSpace.Rec709, exactFramePlayback,
            deliveryCanvas ? new Vector2(positionSpace.Width,
                positionSpace.Width * (float)outputCanvas.Height / outputCanvas.Width) : new Vector2(960, 540));
    }

    private static GpuCompositePlan BuildResidentMotion(RenderSequence sequence,
        IReadOnlyList<MediaAsset> media, bool preparedByFfmpeg, bool nativeHdr,
        bool exactFramePlayback, bool deliveryCanvas, int deliveryWidth, int deliveryHeight)
    {
        if (preparedByFfmpeg || nativeHdr && !deliveryCanvas)
            throw new NotSupportedException("Resident HDR motion requires explicit delivery geometry.");
        var width = deliveryCanvas ? (deliveryWidth == 0 ? sequence.Settings.Width : deliveryWidth) : 960;
        var height = deliveryCanvas ? (deliveryHeight == 0 ? sequence.Settings.Height : deliveryHeight) : 540;
        var surrogate = NativeMotionResidentPlan.Root(sequence, width, height);
        media = NativeMotionResidentPlan.WithArtworkMedia(sequence, media);
        var root = Build(surrogate, media, nativeHdr: nativeHdr, exactFramePlayback: exactFramePlayback,
            deliveryCanvas: deliveryCanvas, deliveryWidth: width, deliveryHeight: height);
        if (root.Layers.Any(l => GpuOpticalFlowTiming.WantsFlow(l.Clip) ||
            l.Clip.Effects.EffectStack?.Any(e => e.Enabled && StackEffectRules.IsTemporal(e.Kind)) == true))
            throw new NotSupportedException("Resident group sessions do not yet admit temporal or optical flow root stages.");
        var groups = sequence.Clips.Where(c => c.NestedSequence?.TransparentComposition == true)
            .ToDictionary(c => c.ClipId, StringComparer.Ordinal);
        var layers = new List<GpuCompositeLayer>();
        foreach (var parent in root.Layers)
        {
            if (!groups.TryGetValue(parent.Clip.ClipId, out var original))
            { layers.Add(parent); continue; }
            // Child signal is SDR, even for HDR output. Only the completed
            // transparent texture is converted at the parent's source edge.
            var child = Build(original.NestedSequence!, media, exactFramePlayback: exactFramePlayback,
                deliveryCanvas: deliveryCanvas, deliveryWidth: width, deliveryHeight: height);
            if (child.Layers.Any(l => l.IsAdjustment || l.OrderedEffects ||
                l.Clip.TimeRemap.Enabled || l.Clip.Effects.EffectStack?.Any(e => e.Enabled) == true))
                throw new NotSupportedException("Unsupported resident child shader operation.");
            foreach (var layer in child.Layers)
                layers.Add(layer with { MotionRole = 1,
                    MotionWindowStart = original.Start, MotionWindowDuration = original.Duration,
                    Clip = layer.Clip with { Start = original.Start + layer.Clip.Start - original.SourceIn } });
            if (parent.DeliveryGeometry is { } raster &&
                (raster.RasterWidth != width || raster.RasterHeight != height))
                throw new NotSupportedException("Resident parent raster must match group output.");
            layers.Add(parent with { MotionRole = 2 });
        }
        if (layers.Count is < 1 or > MaximumStages ||
            layers.Sum(l => l.DeliveryGeometry is { } g ? (long)g.RasterWidth * g.RasterHeight : 0L) > 67_108_864)
            throw new NotSupportedException("Resident groups exceed the native stage/raster budget.");
        // Retain the actual snapshot for audio, clocks, invalidation and
        // diagnostics; the surrogate is only used to validate shader stages.
        var graph = RenderExecutionGraphBuilder.Build(sequence, root.Graph.Request);
        return new GpuCompositePlan(layers, graph, false, root.NativeHdrProfile,
            exactFramePlayback, root._positionSpace);
    }

    // Mirrors the native size-keyed scratch slots. Reserve the maximum
    // combination per size across the session, not just one effect pass.
    // Offline callers must fall back at the requested raster, not downscale.
    internal static void ValidateHdrScratchBudget(IReadOnlyList<GpuCompositeLayer> layers,int width,int height,VideoColourSpace working)
    {
        var bySize=new Dictionary<(int Width,int Height),(int Effects,bool Mask,bool Normalize)>();
        foreach(var layer in layers)
        {
            if(!layer.OrderedEffects && layer.Masks.Count==0)continue;
            var g=layer.DeliveryGeometry;
            var size=(g?.RasterWidth??width,g?.RasterHeight??height);
            int effects=0;
            if(layer.OrderedEffects)
            {
                effects=2;
                if(layer.Clip.Effects.EffectPreset==ClipEffectPreset.Blur)effects=3;
                foreach(var effect in layer.Clip.Effects.EffectStack??Array.Empty<StackEffect>())
                    if(effect.Enabled)
                    {
                        if(UsesEndpointAnimation(effect))effects=4;
                        else if(effect.Kind is StackEffectKind.Blur or StackEffectKind.Pixelation)
                            effects=Math.Max(effects,3);
                    }
            }
            var old=bySize.GetValueOrDefault(size);
            bySize[size]=(Math.Max(old.Effects,effects),old.Mask||layer.Masks.Count!=0,
                old.Normalize||(!layer.IsAdjustment && (layer.Clip.IsStillImage || layer.Clip.ColourInfo?.Profile!=working)));
        }
        foreach(var pair in bySize)
        {
            var (effects,mask,normalize)=pair.Value;
            long bytes=(long)pair.Key.Width*pair.Key.Height*8*(effects+(mask?1:0)+(normalize?1:0));
            if(bytes>128L*1024*1024)
                throw new NotSupportedException("HDR effect scratch exceeds 128 MiB at the requested raster; use colour-managed rendering.");
        }
    }

    private static bool ExpandedSpatial(StackEffectKind kind) =>
        kind is StackEffectKind.DirectionalMotionBlur or StackEffectKind.ChromaticAberration or
            StackEffectKind.RadialBlur or StackEffectKind.Displacement;

    private static bool NewRasterEffect(StackEffectKind kind) =>
        kind is StackEffectKind.DropShadow or StackEffectKind.Glow or StackEffectKind.Halation or
            StackEffectKind.FilmGrain or StackEffectKind.AnimatedFilmGrain or StackEffectKind.LensDistortion or
            StackEffectKind.NoiseReduction or StackEffectKind.Pixelation or StackEffectKind.EdgeDetection or
            StackEffectKind.TiltShift or StackEffectKind.AdaptiveSharpen or StackEffectKind.ColourLook or
            StackEffectKind.MotionTrails or StackEffectKind.TemporalShutterBlur;

    private static bool UsesEndpointAnimation(StackEffect effect) =>
        StackEffectRules.HasParameterKeys(effect) ||
        (effect.AmountKeys is { Count: > 0 } && !StackEffectRules.IsTemporal(effect.Kind) &&
            (ExpandedSpatial(effect.Kind) || NewRasterEffect(effect.Kind) ||
             effect.Kind is StackEffectKind.Blur or StackEffectKind.Sharpen or
                 StackEffectKind.Exposure or StackEffectKind.Gamma or StackEffectKind.Contrast or
                 StackEffectKind.Saturation or StackEffectKind.Vibrance));

    private static bool NativeEffect(StackEffectKind kind) => NewRasterEffect(kind) || ExpandedSpatial(kind) ||
        kind is StackEffectKind.Grayscale or StackEffectKind.Sepia or StackEffectKind.Exposure or
            StackEffectKind.Contrast or StackEffectKind.Saturation or StackEffectKind.Gamma or
            StackEffectKind.Vibrance or StackEffectKind.Blur or StackEffectKind.Sharpen or
            StackEffectKind.Vignette or StackEffectKind.LensFlare;

    internal static GpuOrderedEffect NativeSecondaryDescriptor(SecondaryColourCorrection q) => new()
    {
        Value = new Vector4(32, (float)q.LightnessShift, (float)(q.Hue % 360), (float)q.HueWidth),
        First = new Vector4((float)q.HueFeather, (float)q.SaturationMin, (float)q.SaturationMax, (float)q.RangeFeather),
        Second = new Vector4((float)q.LightnessMin, (float)q.LightnessMax, (float)q.HueShift, (float)q.SaturationScale)
    };

    private static bool HdrGrade(ColorGrade grade) => SimpleGrade(grade) &&
        !SecondaryColourSlots.Active(grade).Any() &&
        Math.Abs(grade.Temperature)<1e-6 && Math.Abs(grade.Tint)<1e-6 && Math.Abs(grade.Vibrance)<1e-6;

    private static bool SupportedGrade(ColorGrade grade,bool experimental) => SimpleGrade(grade) ||
        (experimental && ColorGrade.IsValid(grade) &&
            Math.Abs(grade.Shadows)<1e-6 && Math.Abs(grade.Highlights)<1e-6);

    private static bool SimpleGrade(ColorGrade grade) =>
        !grade.Enabled || (
            (grade.Curves?.IsNeutral ?? true) &&
            (grade.Wheels?.IsNeutral ?? true) &&
            string.IsNullOrEmpty(grade.CubeLutPath) &&
            Math.Abs(grade.Shadows) < 1e-6 &&
            Math.Abs(grade.Highlights) < 1e-6);

    /// <summary>
    /// Fixed-size ABI 10 uniforms per HLSL operation, including animated
    /// masks, shader effects and transitions. The native side receives no
    /// mutable project state or backend filter strings.
    /// </summary>
    public (double[] Times, GpuLayerConstants[] Layers) Evaluate(double timelineTime) =>
        EvaluateCore(timelineTime, null, null);

    // Export has already rejected unaligned clip edits. Use integer frame
    // boundaries rather than comparing two independently rounded doubles.
    internal (double[] Times, GpuLayerConstants[] Layers) EvaluateExport(
        long index, SequenceFrameRate rate) =>
        EvaluateCore(SequenceTimecode.SecondsAt(index, rate), index, rate);

    private (double[] Times, GpuLayerConstants[] Layers) EvaluateCore(
        double timelineTime, long? exportIndex, SequenceFrameRate? exportRate)
    {
        if (exportIndex is null && timelineTime >= 0 && (ExactFramePlayback || Layers.Any(l => l.ExactClock || GpuOpticalFlowTiming.WantsFlow(l.Clip))))
        {
            var frameRate = Graph.Snapshot.FrameRate;
            exportIndex = SequenceTimecode.FrameAt(timelineTime,frameRate);
            exportRate = frameRate;
        }
        bool cachedActive=_liveLayerCount>=0 && exportIndex is { } ci && exportRate is { } cr &&
            Layers.Skip(_liveLayerCount).Any(l=>ci>=SequenceTimecode.FrameAt(l.Clip.Start,cr) &&
                ci<SequenceTimecode.FrameAt(l.Clip.Start+l.Clip.Duration,cr));
        var times = new double[Layers.Count];
        var output = new GpuLayerConstants[Layers.Count];
        var densePlanes=new List<GpuDenseMaskFrame.Plane>();
        for (var i = 0; i < Layers.Count; i++)
        {
            var l = Layers[i];
            var clip = l.Clip;
            var fx = clip.Effects;
            var local = timelineTime - clip.Start;
            var active = local >= 0 && local < clip.Duration;
            var sourceTime = clip.SourceIn + local;
            if (exportIndex is { } frame && exportRate is { } rate)
            {
                var localFrame = frame - (long)Math.Round(clip.Start * rate.Value);
                var length = (long)Math.Round(clip.Duration * rate.Value);
                active = localFrame >= 0 && localFrame < length;
                if (active)
                {
                    local = SequenceTimecode.SecondsAt(localFrame, rate);
                    if (!l.IsAdjustment && !clip.IsStillImage)
                        sourceTime = SequenceTimecode.SecondsAt(
                            (long)Math.Round(clip.SourceIn * rate.Value) + localFrame, rate);
                }
            }
            if (l.MotionRole == 1)
            {
                if (exportIndex is { } groupFrame && exportRate is { } groupRate)
                {
                    var startFrame = (long)Math.Round(l.MotionWindowStart * groupRate.Value);
                    var endFrame = (long)Math.Round((l.MotionWindowStart + l.MotionWindowDuration) * groupRate.Value);
                    active &= groupFrame >= startFrame && groupFrame < endFrame;
                }
                else active &= timelineTime >= l.MotionWindowStart &&
                    timelineTime < l.MotionWindowStart + l.MotionWindowDuration;
            }
            if(cachedActive && i<_liveLayerCount)active=false;
            times[i] = active
                ? l.IsAdjustment || clip.IsStillImage ? 0 : sourceTime
                : -1;
            if (!active) continue;

            float Key(ClipKeyframeProperty p) =>
                (float)ClipKeyframeMath.Evaluate(fx, clip.Keyframes, p, local);
            var mask = l.Masks.FirstOrDefault();
            var maskTime = local + clip.MaskLocalStart;
            var center = mask?.CenterAt(maskTime);
            var incoming = clip.VideoFadeIn > 0
                ? Math.Clamp(local / clip.VideoFadeIn, 0, 1) : 1d;
            var outStart = clip.VideoFadeOutAt ??
                (clip.Duration - clip.VideoFadeOut);
            var outgoing = clip.VideoFadeOut > 0
                ? Math.Clamp((outStart + clip.VideoFadeOut - local) /
                    clip.VideoFadeOut, 0, 1) : 1d;
            var transition = clip.VideoTransition switch
            {
                VideoTransitionKind.None => 0,
                VideoTransitionKind.Dissolve => 1,
                VideoTransitionKind.WipeLeft => 2,
                VideoTransitionKind.WipeRight => 3,
                VideoTransitionKind.WipeUp => 4,
                VideoTransitionKind.WipeDown => 5,
                VideoTransitionKind.WipeDiagonal => 6,
                VideoTransitionKind.WipeDiagonalReverse => 7,
                VideoTransitionKind.IrisOpen => 8,
                VideoTransitionKind.IrisClose => 9,
                VideoTransitionKind.Clockwise => 10,
                VideoTransitionKind.SlideLeft => 11,
                VideoTransitionKind.SlideRight => 12,
                VideoTransitionKind.SlideUp => 13,
                VideoTransitionKind.SlideDown => 14,
                VideoTransitionKind.ZoomIn => 15,
                VideoTransitionKind.ZoomOut => 16,
                VideoTransitionKind.WhipLeft => 17,
                VideoTransitionKind.WhipRight => 18,
                _ => throw new InvalidOperationException(
                    "Unsupported transition reached GPU HLSL backend.")
            };
            var easing = clip.VideoTransitionEasing;
            if(!l.IsAdjustment || NativeHdrProfile==VideoColourSpace.Rec709)
            {
                incoming = ClipKeyframeMath.Ease(incoming, easing);
                outgoing = ClipKeyframeMath.Ease(outgoing, easing);
            }
            var strength = l.IsAdjustment ? Key(
                ClipKeyframeProperty.AdjustmentStrength) : 1;
            var opacity = fx.Opacity * l.TrackOpacity * strength;
            var grade = l.BasicGrade;

            var param = new GpuLayerConstants
            {
                Transform = new Vector4(
                    Key(ClipKeyframeProperty.PositionX) / _positionSpace.X,
                    Key(ClipKeyframeProperty.PositionY) / _positionSpace.Y,
                    Key(ClipKeyframeProperty.Zoom),
                    Key(ClipKeyframeProperty.Rotation) * MathF.PI / 180f),
                Colour = new Vector4((float)opacity, (float)grade.Exposure,
                    (float)grade.Contrast,
                    l.Grayscale && !l.OrderedEffects ? 0f : (float)grade.Saturation),
                Colour2 = new Vector4((float)grade.Gamma,
                    (float)(int)clip.BlendMode,
                    mask?.Shape switch
                    {
                        ClipMaskShape.Rectangle => 1f,
                        ClipMaskShape.Ellipse => 2f,
                        ClipMaskShape.Polygon => 3f,
                        _ => 0f
                    }, mask?.Inverted == true ? 1f : 0f),
                Mask = new Vector4((float)(center?.X ?? .5),
                    (float)(center?.Y ?? .5),
                    (float)(mask?.Width ?? 1),
                    (float)(mask?.Height ?? 1)),
                Transition = new Vector4(transition, (float)incoming,
                    (float)outgoing, (float)clip.VideoTransitionSoftness),
                MaskControl = new Vector4((float)(mask?.Feather ?? 0), 0, 0, 0),
                AdvancedColour = new Vector4((float)grade.Temperature,
                    (float)grade.Tint, (float)grade.Vibrance, l.OrderedEffects ? 1 : 0),
                SpatialEffects = new Vector4(
                    fx.EffectPreset == ClipEffectPreset.Blur ? 2 : 0,
                    fx.EffectPreset == ClipEffectPreset.Sharpen ? 1 : 0,
                    l.Grayscale ? 1 : 0,
                    fx.EffectPreset == ClipEffectPreset.Sepia ? 1 : 0),
                // 1 = temporal exact clock, 2 = exact cached source PTS without history.
                Additional = new Vector4(0, 0, 0, l.ExactClock ? 1 : ExactFramePlayback ? 2 : 0),
                Operation = new Vector4(l.IsAdjustment ? 1 : 0, 0, 0, 0)
            };
            if (GpuOpticalFlowTiming.WantsFlow(clip))
            {
                // ABI 28: independently scheduled source reconstruction; ordered effects retain all 32 slots.
                var flowRate=Graph.Snapshot.FrameRate;
                var shutter=clip.Effects.EffectStack?.FirstOrDefault(e=>e.Enabled && e.Kind==StackEffectKind.OpticalFlowMotionBlur && GpuOpticalFlowTiming.IsActiveShutter(e));
                times[i]=clip.TimeRemap.Enabled?clip.TimeRemap.SourceAt(clip.SourceIn,local):clip.SourceIn+local;
                param.Additional.W=shutter is null?4:5;
                param.FlowTiming=new Vector4(flowRate.Numerator,flowRate.Denominator,
                    (float)(shutter?.Amount??0),shutter is null?(clip.TimeRemap.Freeze?1:0):(float)Math.Clamp(local,0,2));
                if(shutter is not null)
                {
                    var basis=shutter.AmountKeys is {Count:>0}?StackEffectRules.Endpoints(shutter,0):null;
                    double low=basis?.Low??shutter.Amount,high=basis?.High??low;
                    double current=StackEffectAutomation.Evaluate(shutter,local);
                    double fraction=high-low>1e-6?Math.Clamp((current-low)/(high-low),0,1):0;
                    if(fraction>=1-1e-6){low=high;fraction=0;}
                    if(fraction<=1e-6){high=low;fraction=0;}
                    // Two endpoint appearances, exactly like the software stack's
                    // animated blend. Every exposure samples the original time map.
                    double Target(double at)=>clip.TimeRemap.SourceAt(clip.SourceIn,at);
                    double anchor=Target(local);
                    (Vector4,Vector4) Offsets(double amount)
                    {
                        var span=Math.Min(local,2*amount/flowRate.Value);
                        float At(int j)=>(float)(Target(local-span*(8-j)/8)-anchor);
                        return (new(At(0),At(1),At(2),At(3)),new(At(4),At(5),At(6),At(7)));
                    }
                    (param.FlowSamples0,param.FlowSamples1)=Offsets(low);
                    (param.FlowAltSamples0,param.FlowAltSamples1)=Offsets(high);
                    param.FlowTiming.Z=(float)low;
                    param.FlowControl=new Vector4((float)high,(float)fraction,1,clip.TimeRemap.Freeze?1:0);
                }
            }
            if (mask is { Shape: ClipMaskShape.Polygon, RingCount:1 } && (l.MaskPlans?[0].Sum() ?? mask.OutlineVertexCount) <= 16)
            {
                var vertices = mask.OutlineAt(maskTime,l.MaskPlans?[0]);
                if (vertices.Count is < 3 or > 16)
                    throw new InvalidOperationException(
                        "Animated polygon left the bounded HLSL vertex budget.");
                param.Operation.Y = vertices.Count;
                var values = new Vector4[8];
                for (var vertex = 0; vertex < vertices.Count; vertex++)
                {
                    var point = vertices[vertex];
                    var pair = vertex / 2;
                    if (vertex % 2 == 0)
                    {
                        values[pair].X = (float)point.X;
                        values[pair].Y = (float)point.Y;
                    }
                    else
                    {
                        values[pair].Z = (float)point.X;
                        values[pair].W = (float)point.Y;
                    }
                }
                param.Polygon0 = values[0];
                param.Polygon1 = values[1];
                param.Polygon2 = values[2];
                param.Polygon3 = values[3];
                param.Polygon4 = values[4];
                param.Polygon5 = values[5];
                param.Polygon6 = values[6];
                param.Polygon7 = values[7];
            }

            if(l.CornerPin is { } cornerPin)
            {
                // Operation.Y=-1 selects the inverse projective path.
                // Legacy polygon diagnostic slots are unused in this mode.
                var h=CornerPinFilter.MapAt(cornerPin,maskTime);
                param.Operation.Y=-1;
                param.Polygon0=new Vector4((float)h.A,(float)h.B,(float)h.C,(float)h.D);
                param.Polygon1=new Vector4((float)h.E,(float)h.F,(float)h.G,(float)h.H);
            }
            if (l.DeliveryGeometry is { } geometry)
            {
                // Export-only mode -2: geometry occupies the legacy polygon
                // registers; real mask geometry is in the independent bank.
                // Flags preserve constant rotation bounds and scale rounding.
                param.Operation.Y = -2;
                param.Polygon1 = new Vector4(
                    Math.Abs(fx.RotationDegrees) > .0001 ||
                        clip.Keyframes.Any(k => k.Property == ClipKeyframeProperty.Rotation) ? 1 : 0,
                    Math.Abs(fx.Zoom - 1) > .0001 ||
                        clip.Keyframes.Any(k => k.Property == ClipKeyframeProperty.Zoom) ? 1 : 0,
                    geometry.RasterWidth / geometry.Layer.Z / _positionSpace.X,
                    clip.VideoFadeIn > 1e-6 || clip.VideoFadeOut > 1e-6 ? 1 : 0);
                // The production ordinary dissolve uses FFmpeg fade's
                // linear alpha clock, not professional-transition easing.
                if (clip.VideoTransition == VideoTransitionKind.Dissolve)
                {
                    param.Transition.Y = (float)(clip.VideoFadeIn > 0
                        ? Math.Clamp(local / clip.VideoFadeIn, 0, 1) : 1);
                    param.Transition.Z = (float)(clip.VideoFadeOut > 0
                        ? Math.Clamp((outStart + clip.VideoFadeOut - local) / clip.VideoFadeOut, 0, 1) : 1);
                }
                if (ProfessionalTransitionLibrary.IsProfessional(clip.VideoTransition))
                {
                    var originalLength = clip.TransitionFullDuration > 0 ? clip.TransitionFullDuration : clip.Duration;
                    double Progress(double start, double length) => length <= 1e-6 ? 1 :
                        ClipKeyframeMath.Ease(Math.Clamp((local + clip.MaskLocalStart - start) / length, 0, 1), easing);
                    param.Transition.Y = (float)Progress(0, clip.VideoFadeIn);
                    param.Transition.Z = clip.VideoFadeOut <= 1e-6 ? 1 :
                        1 - (float)Progress(originalLength - clip.VideoFadeOut, clip.VideoFadeOut);
                    float Position(ClipKeyframeProperty property, double time, float divisor) =>
                        (float)ClipKeyframeMath.Evaluate(fx, clip.Keyframes, property,
                            time - clip.MaskLocalStart) / divisor;
                    var enter = clip.VideoFadeIn / 2;
                    var exit = originalLength - clip.VideoFadeOut / 2;
                    param.Polygon0 = new Vector4(
                        Position(ClipKeyframeProperty.PositionX, enter, _positionSpace.X),
                        Position(ClipKeyframeProperty.PositionY, enter, _positionSpace.Y),
                        Position(ClipKeyframeProperty.PositionX, exit, _positionSpace.X),
                        Position(ClipKeyframeProperty.PositionY, exit, _positionSpace.Y));
                }
                param.Polygon5 = geometry.Canvas;
                param.Polygon6 = geometry.Layer;
                param.Polygon7 = new Vector4(0, 0, 1, 1);
            }
            param.Operation.Z = l.Masks.Count;
            for (var maskIndex = 0; maskIndex < l.Masks.Count; maskIndex++)
            {
                var item = l.Masks[maskIndex];
                for (var sample=0; sample<item.ShutterSampleCount; sample++)
                {
                var offset = sample*520;
                var sampleTime = item.SampleTime(maskTime,sample);
                var position = item.CenterAt(sampleTime);
                var plan=item.Shape==ClipMaskShape.Polygon ? l.MaskPlans?[maskIndex]??item.TessellationPlan() : Array.Empty<int>();
                var outline = item.Shape == ClipMaskShape.Polygon
                    ? item.OutlineAt(sampleTime,plan) : Array.Empty<MaskVertex>();
                var nextIndices=item.Shape==ClipMaskShape.Polygon?item.OutlineNextIndices(plan):Array.Empty<int>();
                // Header: shape, combine, application, signed vertex count
                // (negative = inverted; primitive count is +/-1).
                var count = item.Shape == ClipMaskShape.Polygon ? outline.Count : 1;
                param.MaskBank[offset+maskIndex] = new Vector4((int)item.Shape+1,
                    (int)item.CombineMode,(int)item.Application,item.Inverted ? -count : count);
                // Primitives store center and dimensions; polygon uses vertex
                // entries. Feather lives in the first entry for primitives.
                param.MaskBank[offset+4+maskIndex] = new Vector4((float)position.X,(float)position.Y,
                    (float)item.Width,(float)item.Height);
                var first = offset+8+maskIndex*GpuLayerConstants.MaskVertexBudget;
                if(item.DenseMatte is { } dense)
                {
                    if(sample!=0)throw new InvalidOperationException("Dense matte shutter sampling is unsupported.");
                    param.MaskBank[first]=new Vector4(densePlanes.Count,0,0,0);
                    densePlanes.Add(new(dense,sampleTime));
                }
                else if (item.Shape == ClipMaskShape.Polygon)
                {
                    // Conservative feather-expanded bounds reject pixels
                    // that cannot contribute without evaluating every edge.
                    var padding = outline.Max(v=>v.EdgeFeather ?? item.Feather);
                    param.MaskBank[offset+4+maskIndex] = new Vector4(
                        (float)(outline.Min(v=>v.X)-padding-.00001),
                        (float)(outline.Min(v=>v.Y)-padding-.00001),
                        (float)(outline.Max(v=>v.X)+padding+.00001),
                        (float)(outline.Max(v=>v.Y)+padding+.00001));
                    for (var j=0; j<outline.Count; j++)
                        param.MaskBank[first+j] = new Vector4((float)outline[j].X,
                            (float)outline[j].Y,(float)(outline[j].EdgeFeather ?? item.Feather),nextIndices[j]+1);
                }
                else param.MaskBank[first] = new Vector4(0,0,(float)item.Feather,0);
                }
            }

            var enabled = fx.EffectStack?.Where(e => e.Enabled && e.Kind!=StackEffectKind.OpticalFlowMotionBlur).ToArray() ??
                Array.Empty<StackEffect>();
            int orderedIndex = 0;
            if (l.OrderedEffects)
                foreach (var stage in NativeAdvancedGrade.Stages(grade,1,l.GradeLuts))
                    param.OrderedStack[orderedIndex++] = stage;
            var upstream=fx.EffectStack?.Where(e=>e.Enabled && e.Kind!=StackEffectKind.OpticalFlowMotionBlur ||
                GpuOpticalFlowTiming.IsActiveShutter(e)).TakeWhile(e=>!GpuOpticalFlowTiming.IsActiveShutter(e)).Count()??0;
            bool hasPrefix=param.Additional.W==5 && (upstream>0 || !grade.IsNeutral || fx.EffectPreset!=ClipEffectPreset.None);
            int prefixDescriptors=orderedIndex,animatedPrefix=0;
            for (var j = 0; j < enabled.Length; j++)
            {
                var effect = enabled[j];
                var amount = (float)StackEffectAutomation.Evaluate(effect, local);
                var kind = effect.Kind switch
                {
                    StackEffectKind.Grayscale => 1,
                    StackEffectKind.Sepia => 2,
                    StackEffectKind.Exposure => 3,
                    StackEffectKind.Contrast => 4,
                    StackEffectKind.Saturation => 5,
                    StackEffectKind.Gamma => 6,
                    StackEffectKind.Vibrance => 7,
                    StackEffectKind.Blur => 8,
                    StackEffectKind.Sharpen => 9,
                    StackEffectKind.Vignette => 10,
                    StackEffectKind.LensFlare => 11,
                    StackEffectKind.DirectionalMotionBlur => 12,
                    StackEffectKind.ChromaticAberration => 13,
                    StackEffectKind.RadialBlur => 14,
                    StackEffectKind.Displacement => 15,
                    StackEffectKind.DropShadow => 16,
                    StackEffectKind.Glow => 17,
                    StackEffectKind.Halation => 18,
                    StackEffectKind.FilmGrain => 19,
                    StackEffectKind.AnimatedFilmGrain => 20,
                    StackEffectKind.LensDistortion => 21,
                    StackEffectKind.NoiseReduction => 22,
                    StackEffectKind.Pixelation => 23,
                    StackEffectKind.EdgeDetection => 24,
                    StackEffectKind.TiltShift => 25,
                    StackEffectKind.AdaptiveSharpen => 26,
                    StackEffectKind.ColourLook => 27,
                    StackEffectKind.MotionTrails => 28,
                    StackEffectKind.TemporalShutterBlur => 29,
                    _ => 0
                };
                // Both additional controls fit the existing effect slots.
                var effectValue = kind is >= 10 and <= 26
                    ? new Vector4(kind, amount,
                        StackEffectRules.Parameter(effect.Kind, 1) is null ? 0 :
                            (float)StackEffectRules.ParameterValue(effect, 1),
                        StackEffectRules.Parameter(effect.Kind, 2) is null ? 0 :
                            (float)StackEffectRules.ParameterValue(effect, 2))
                    : new Vector4(kind, amount, 0, 0);
                if (kind is 28 or 29)
                {
                    var historyRate = Graph.Snapshot.FrameRate;
                    var prior = kind == 28 ? 4 : 2;
                    effectValue.Z = (float)(1 / historyRate.Value);
                    effectValue.W = (float)Math.Clamp(Math.Round(local * historyRate.Value), 0, prior);
                }
                bool endpointAnimation=UsesEndpointAnimation(effect);
                if (kind == 20 && !endpointAnimation)
                    effectValue.W = (float)Math.Floor(local * StackEffectRules.ParameterValue(effect, 2) + .00001);
                var descriptor = new GpuOrderedEffect();
                if (endpointAnimation)
                {
                    // Dedicated descriptors keep mask geometry independent.
                    // Store endpoint ranges; current values are the blend coordinates.
                    (float Low,float High,float Current) Axis(int slot)
                    {
                        if(slot!=0 && StackEffectRules.Parameter(effect.Kind,slot) is null)return (0,0,0);
                        if(StackEffectAutomation.Keys(effect,slot) is not { Count: > 0 } keys)
                        {
                            float value=(float)StackEffectAutomation.BaseValue(effect,slot);
                            return (value,value,value);
                        }
                        var basis=StackEffectRules.Endpoints(effect,slot)!;
                        return ((float)basis.Low,(float)basis.High,
                            (float)StackEffectAutomation.Evaluate(effect,local,slot));
                    }
                    var primary=Axis(0);var p1=Axis(1);var p2=Axis(2);
                    var first=new Vector4(primary.Low,primary.High,p1.Low,p1.High);
                    var rateBasis=kind==20?StackEffectRules.Endpoints(effect,2):null;
                    var second=new Vector4(p2.Low,p2.High,kind==20?(float)Math.Floor(local*(rateBasis?.Low??StackEffectRules.ParameterValue(effect,2))+.00001):0,
                        kind==20?(float)Math.Floor(local*(rateBasis?.High??StackEffectRules.ParameterValue(effect,2))+.00001):0);
                    effectValue=new Vector4(kind,primary.Current,p1.Current,p2.Current);
                    descriptor.First=first;
                    descriptor.Second=second;
                    descriptor.Flags.X=1;
                }
                if (kind == 27)
                {
                    var look=effect.Grade!;
                    var first=new Vector4((float)look.Exposure,(float)look.Contrast,
                        (float)look.Saturation,(float)look.Gamma);
                    var second=new Vector4((float)look.Temperature,(float)look.Tint,
                        (float)look.Vibrance,0);
                    if(endpointAnimation)
                    {
                        // Colour Look has no secondary controls: store its
                        // two strength endpoints in the spare flag lanes.
                        descriptor.Flags.Y=descriptor.First.X;
                        descriptor.Flags.Z=descriptor.First.Y;
                    }
                    descriptor.First=first;
                    descriptor.Second=second;
                }
                descriptor.Value=effectValue;
                int descriptorIndex=orderedIndex;
                bool group=kind==27 && endpointAnimation && NativeAdvancedGrade.StageCount(effect.Grade!)>0;
                if(l.OrderedEffects)
                {
                    if(group)
                    {
                        double low=descriptor.Flags.Y,high=descriptor.Flags.Z;
                        float fraction=high>low?(float)Math.Clamp((amount-low)/(high-low),0,1):0;
                        GpuOrderedEffect[] Endpoint(double strength)
                        {
                            if(strength<=0)return Array.Empty<GpuOrderedEffect>();
                            var primary=descriptor;
                            primary.Value=new Vector4(27,(float)strength,0,0);
                            primary.Flags=Vector4.Zero;
                            return new[]{primary}.Concat(NativeAdvancedGrade.Stages(effect.Grade!,strength,l.GradeLuts)).ToArray();
                        }
                        var lo=Endpoint(low);var hi=Endpoint(high);
                        param.OrderedStack[orderedIndex++]=new GpuOrderedEffect {
                            Value=new Vector4(36,fraction,lo.Length,hi.Length) };
                        foreach(var stage in lo) param.OrderedStack[orderedIndex++]=stage;
                        foreach(var stage in hi) param.OrderedStack[orderedIndex++]=stage;
                    }
                    else
                    {
                        param.OrderedStack[orderedIndex++]=descriptor;
                        if (kind == 27 && !endpointAnimation && amount > 0)
                            foreach (var stage in NativeAdvancedGrade.Stages(effect.Grade!,amount,l.GradeLuts))
                                param.OrderedStack[orderedIndex++] = stage;
                    }
                }
                if(hasPrefix && j<upstream)
                {
                    prefixDescriptors=orderedIndex;
                    if(StackEffectRules.HasKeys(effect) || kind==20)
                    {
                        if(animatedPrefix>=8)throw new NotSupportedException("Optical flow animated prefix descriptor budget exceeded.");
                        param.FlowPrefixSlots[animatedPrefix]=descriptorIndex+1;
                        for(int sample=0;sample<18;sample++)
                        {
                            double endpointStrength=sample<9?param.FlowTiming.Z:param.FlowControl.X;
                            double span=Math.Min(local,2*endpointStrength/Graph.Snapshot.FrameRate.Value);
                            double at=local-span*(8-sample%9)/8;
                            var item=param.OrderedStack[descriptorIndex];
                            float sampledAmount=(float)StackEffectAutomation.Evaluate(effect,at);
                            if(group)
                            {
                                double low=descriptor.Flags.Y,high=descriptor.Flags.Z;
                                item.Value.Y=high>low?(float)Math.Clamp((sampledAmount-low)/(high-low),0,1):0;
                            }
                            else
                            {
                                item.Value.Y=sampledAmount;
                                if(endpointAnimation && kind!=27)
                                {
                                    if(StackEffectRules.Parameter(effect.Kind,1) is not null)
                                        item.Value.Z=(float)StackEffectAutomation.Evaluate(effect,at,1);
                                    if(StackEffectRules.Parameter(effect.Kind,2) is not null)
                                        item.Value.W=(float)StackEffectAutomation.Evaluate(effect,at,2);
                                }
                                if(kind==20)
                                {
                                    if(endpointAnimation)
                                    {
                                        item.Second.Z=(float)Math.Floor(at*item.Second.X+.00001);
                                        item.Second.W=(float)Math.Floor(at*item.Second.Y+.00001);
                                    }
                                    else item.Value.W=(float)Math.Floor(at*StackEffectRules.ParameterValue(effect,2)+.00001);
                                }
                            }
                            param.FlowPrefixValues[sample*8+animatedPrefix]=new GpuFlowPrefixValue{Value=item.Value,Second=item.Second};
                        }
                        animatedPrefix++;
                    }
                }
                switch (j)
                {
                    case 0: param.Effect0 = effectValue; break;
                    case 1: param.Effect1 = effectValue; break;
                    case 2: param.Effect2 = effectValue; break;
                    case 3: param.Effect3 = effectValue; break;
                }
            }
            // 1 denotes scheduled reconstruction without a prefix; 2+n
            // denotes the first n ordered descriptors plus preset/base grade.
            if(hasPrefix)param.FlowControl.Z=2+prefixDescriptors;
            output[i] = param;
        }
        GpuDenseMaskFrame.Attach(output,densePlanes);
        return (times, output);
    }
}
