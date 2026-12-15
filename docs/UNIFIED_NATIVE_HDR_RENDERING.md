# PR 9 — Unified native HDR rendering

## Implementation

- Main viewer and detached confidence monitor share a native RGB10 HWND/DXGI presenter and delivery-canvas graph. The main viewer takes video deadlines from the existing mixed-audio clock; detached monitoring and paused scrubbing use the playhead. Frame-generation changes invalidate scopes and pending presentations. HDR sessions drain before removal; incompatible editor overlays and GPU modes return to the ordinary preview.
- Native monitor and native Main10 export use the same per-source geometry, FP16 intermediate composition and transfer-encoded Rec.2020 working space. Explicitly tagged limited-range Rec.709 8-bit, PQ 10-bit and HLG 10-bit video can be admitted together. A source-specific conversion precedes compositing; matching profiles bypass conversion. The worker protocol carries source transfer IDs, nominal HDR peak and SDR white. Old native libraries cannot silently accept the new contract.
- PQ stays PQ and HLG stays HLG in the chosen output working space. HLG display output uses the BT.2100 reference inverse OETF and OOTF, with zero reference black and configured nominal peak. The separate display-adaptive shoulder is not applied to export or the pre-display GPU scopes.
- Native delivery-compatible geometry, transforms, opacity, supported transitions, grayscale preset and clip visibility masks are implemented in HDR. The independent 10-bit YUV export validation remains mandatory, including frame count, cadence, transfer, primaries, range and content light metadata where applicable.
- HDR historical scrub caching uses strict decoded-frame identities, FP16 intermediates and RGB10 final textures, with existing VRAM budgeting and eviction.
- Opt-in HDR render-in-place creates video-only Main10 inspection tiles at HD/4K quality for eligible static original-source video. Native export metadata and pixel parity must pass before atomic publication. The separate manifest codec and policy identity prevent HDR data entering the SDR preview path. Cache output and staging are bounded; source fingerprints and file leases protect reuse.
- The embedded HDR viewer selects verified ready tiles by requested frame-aligned interval and uses the original live HDR graph for uncovered intervals, keeping mixed audio live. Native renderer retirement and recreation are serialized; stale requests and scopes are invalidated across boundaries. Editing, source/cache invalidation or renderer failure withdraws the cache session. The intermediate is lossy and is never substituted into final delivery.

- HDR ordered effects normalize sources into the working transfer before FP16 processing. Supported basic grades, selected effect-stack operations, adjustment layers and SDR PNG overlays are admitted; independent export parity is still mandatory.
- Neutral full-duration nested wrappers with identical canvas, cadence and colour settings can be lowered to the child video graph. Original audio and the independent export reference retain the nested structure.
- Independent HDR clip intermediates use straight-alpha RGBA16 native offline capture and lossless 10-bit YUVA444 FFV1 encoding, with a high-precision FFmpeg fallback. Metadata and sampled colour/alpha parity gate native publication. Preview substitution preserves the original HDR transfer.
- Viewer quality modes select 540p, 1080p or UHD at session creation. Adaptive checks timeline complexity and memory pressure. The detached confidence monitor exposes reference PQ (no application shoulder), DXGI-adaptive and explicit display-target modes, which do not affect export or pre-display scopes. GPU/decode timing and VRAM-budget ratio are recorded through renderer diagnostics.

## Enable and try

1. Rebuild managed application and native Windows GPU DLL. Enable Windows HDR on a compatible monitor.
2. Choose an HDR PQ or HLG project working space and explicitly tagged original video. Use **Native HDR: Off/On** for the embedded viewer or **Native HDR monitor** for detached confidence monitoring.
3. Experimental native Main10 delivery: set `CRYPTICVIDEO_EXPERIMENTAL_NATIVE_GPU_EXPORT=1` and `CRYPTICVIDEO_EXPERIMENTAL_NATIVE_HDR_EXPORT=1`.
4. For HDR pre-render also set `CRYPTICVIDEO_EXPERIMENTAL_GPU_PRERENDER=1` and `CRYPTICVIDEO_EXPERIMENTAL_HDR_PRERENDER=1`. Enable viewer Cache, render an explicit HD/4K range, then enable the native HDR viewer. Partial coverage is supported when the original live HDR graph is eligible. Failed or unsupported HDR tiles are not published as HDR.

## Remaining limitations

- UHD selection is session-based, not a continuously adapting frame-by-frame policy. Cold cached/live renderer handoffs can drop frames; seamless switching and sustained 4K60 have not been demonstrated.
- Complex grading (LUTs, curves, wheels, temperature/tint and other unsupported controls), unsupported animated/temporal effect stacks, non-neutral nested subgraphs, arbitrary still formats and other unsupported blend/mask/key modes remain on the established colour-managed software path. This is not a scene-linear grading workflow.
- Main10 disk cache tiles remain bounded, lossy, static video-only intermediates. Lossless HDR alpha clips are separate FFV1 files; preview decoding of those files remains on the software path. Native rendering of alpha clips involves offline CPU readback, not an all-GPU encode.
- Explicit peak targets and reference PQ are display controls, not measured physical calibration. Cross-vendor parity, performance and long-running stability remain unmeasured.

## Qualification

A local synthetic FFmpeg 7.1.5 filter check confirmed that separate opaque colour and alpha placement preserves a partially transparent 10-bit test pixel and zero-alpha padding. This is not a managed application test, FFmpeg 9 qualification or Windows GPU test. Added regression contracts have not been executed here.


- Windows managed build and native DLL build; run GPU advanced contracts and native shader compilation smoke, including PSHdrDelivery, PSDeliveryMask and HDR scopes.
- Compare equal frame IDs at identical raster geometry against independent unencoded FFmpeg references: PQ/HLG ramps, mixed SDR/PQ/HLG sources, fades/dissolves, supported transitions, masks and transforms. Validate dark patches, saturated colours and peak rolloff separately; reject unsupported/mislabeled clips.
- Check HLG black, 0.5 signal (~50.7 nits at 1000-nit peak), 0.75 (~203 nits), 1.0 (1000 nits), and invariance of pre-display scopes across display peak changes.
- Exercise audio-master play/pause, seek/reverse shuttle, dropped-frame accounting, editing during decode, project changes, viewer/monitor transitions, movement to SDR monitor, device loss, old DLLs and cancellation.
- Verify Main10 intermediate metadata, source mutation, manifest tampering, missing tiles, partial coverage, cache clearing, disk limits, cancellation, and original audio continuity.
- Test native export fallback and HDR playback/scrub latency, VRAM residency and eight-hour stability on supported NVIDIA, AMD and Intel configurations. No performance or hardware qualification claims until measured.
