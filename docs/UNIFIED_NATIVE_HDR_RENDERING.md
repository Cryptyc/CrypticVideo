# PR 9 — Unified native HDR rendering

## Implementation

- Main viewer and detached confidence monitor share a native RGB10 HWND/DXGI presenter and delivery-canvas graph. The main viewer takes video deadlines from the existing mixed-audio clock; detached monitoring and paused scrubbing use the playhead. Frame-generation changes invalidate scopes and pending presentations. HDR sessions drain before removal; incompatible editor overlays and GPU modes return to the ordinary preview.
- Native monitor and native Main10 export use the same per-source geometry, FP16 intermediate composition and transfer-encoded Rec.2020 working space. Explicitly tagged limited-range Rec.709 8-bit, PQ 10-bit and HLG 10-bit video can be admitted together. A source-specific conversion precedes compositing; matching profiles bypass conversion. The worker protocol carries source transfer IDs, nominal HDR peak and SDR white. Old native libraries cannot silently accept the new contract.
- PQ stays PQ and HLG stays HLG in the chosen output working space. HLG display output uses the BT.2100 reference inverse OETF and OOTF, with zero reference black and configured nominal peak. The separate display-adaptive shoulder is not applied to export or the pre-display GPU scopes.
- Native delivery-compatible geometry, transforms, opacity, supported transitions, grayscale preset and clip visibility masks are implemented in HDR. The independent 10-bit YUV export validation remains mandatory, including frame count, cadence, transfer, primaries, range and content light metadata where applicable.
- HDR historical scrub caching uses strict decoded-frame identities, FP16 intermediates and RGB10 final textures, with existing VRAM budgeting and eviction.
- Opt-in HDR render-in-place creates video-only Main10 inspection tiles at HD/4K quality for eligible static original-source video. Native export metadata and pixel parity must pass before atomic publication. The separate manifest codec and policy identity prevent HDR data entering the SDR preview path. Cache output and staging are bounded; source fingerprints and file leases protect reuse.
- The embedded HDR viewer can substitute a complete contiguous set of at most four ready HDR tiles (180 frames each), keeping original mixed audio live. Partial coverage uses the live HDR graph where eligible. Editing, source/cache invalidation or renderer failure withdraws the cache session. The intermediate is lossy and is never substituted into final delivery.

## Enable and try

1. Rebuild managed application and native Windows GPU DLL. Enable Windows HDR on a compatible monitor.
2. Choose an HDR PQ or HLG project working space and explicitly tagged original video. Use **Native HDR: Off/On** for the embedded viewer or **Native HDR monitor** for detached confidence monitoring.
3. Experimental native Main10 delivery: set `CRYPTICVIDEO_EXPERIMENTAL_NATIVE_GPU_EXPORT=1` and `CRYPTICVIDEO_EXPERIMENTAL_NATIVE_HDR_EXPORT=1`.
4. For HDR pre-render also set `CRYPTICVIDEO_EXPERIMENTAL_GPU_PRERENDER=1` and `CRYPTICVIDEO_EXPERIMENTAL_HDR_PRERENDER=1`. Enable viewer Cache, render an explicit HD/4K range, then enable the native HDR viewer. Full short-sequence coverage is required for substitution. Failed or unsupported HDR tiles are not published as HDR.

## Remaining limitations

- Embedded presentation currently renders at 1920×1080; adaptive 4K native presentation and sustained 4K60 are not established.
- Arbitrary native HDR colour grading, effect stacks, stills, adjustment layers, nested sequences, keying and unsupported blend/mask modes remain on the established colour-managed software path. This PR does not change the project to a scene-linear grading workflow.
- HDR disk intermediates are bounded lossy Main10 video-only static tiles, not alpha-preserving lossless per-clip intermediates. Partial cached/live rolling HDR handoffs remain unimplemented.
- Display-adaptive highlight handling is not calibrated reference mastering. Cross-vendor parity/performance and long-running stability remain unmeasured.

## Qualification (not executed in this environment)

- Windows managed build and native DLL build; run GPU advanced contracts and native shader compilation smoke, including PSHdrDelivery, PSDeliveryMask and HDR scopes.
- Compare equal frame IDs at identical raster geometry against independent unencoded FFmpeg references: PQ/HLG ramps, mixed SDR/PQ/HLG sources, fades/dissolves, supported transitions, masks and transforms. Validate dark patches, saturated colours and peak rolloff separately; reject unsupported/mislabeled clips.
- Check HLG black, 0.5 signal (~50.7 nits at 1000-nit peak), 0.75 (~203 nits), 1.0 (1000 nits), and invariance of pre-display scopes across display peak changes.
- Exercise audio-master play/pause, seek/reverse shuttle, dropped-frame accounting, editing during decode, project changes, viewer/monitor transitions, movement to SDR monitor, device loss, old DLLs and cancellation.
- Verify Main10 intermediate metadata, source mutation, manifest tampering, missing tiles, partial coverage, cache clearing, disk limits, cancellation, and original audio continuity.
- Test native export fallback and HDR playback/scrub latency, VRAM residency and eight-hour stability on supported NVIDIA, AMD and Intel configurations. No performance or hardware qualification claims until measured.
