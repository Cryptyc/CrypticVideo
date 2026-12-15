# PR 9 — Unified native HDR rendering

## Implementation

- Main viewer and detached confidence monitor share a native RGB10 HWND/DXGI presenter and delivery-canvas graph. The main viewer takes video deadlines from the existing mixed-audio clock; detached monitoring and paused scrubbing use the playhead. Frame-generation changes invalidate scopes and pending presentations. HDR sessions drain before removal; incompatible editor overlays and GPU modes return to the ordinary preview.
- Native monitor and native Main10 export use the same per-source geometry, FP16 intermediate composition and transfer-encoded Rec.2020 working space. Explicitly tagged limited-range Rec.709 8-bit, PQ 10-bit and HLG 10-bit video can be admitted together. A source-specific conversion precedes compositing; matching profiles bypass conversion. The worker protocol carries source transfer IDs, nominal HDR peak and SDR white. Old native libraries cannot silently accept the new contract.
- PQ stays PQ and HLG stays HLG in the chosen output working space. HLG display output uses the BT.2100 reference inverse OETF and OOTF, with zero reference black and configured nominal peak. The separate display-adaptive shoulder is not applied to export or the pre-display GPU scopes.
- Native delivery-compatible geometry, transforms, opacity, supported transitions, grayscale preset and clip visibility masks are implemented in HDR. The independent 10-bit YUV export validation remains mandatory, including frame count, cadence, transfer, primaries, range and content light metadata where applicable.
- HDR historical scrub caching uses strict decoded-frame identities, FP16 intermediates and RGB10 final textures, with existing VRAM budgeting and eviction.
- Opt-in HDR render-in-place creates video-only Main10 inspection tiles at HD/4K quality for eligible static original-source video. Native export metadata and pixel parity must pass before atomic publication. The separate manifest codec and policy identity prevent HDR data entering the SDR preview path. Cache output and staging are bounded; source fingerprints and file leases protect reuse.
- The embedded HDR viewer selects verified ready tiles by requested frame-aligned interval and uses the original live HDR graph for uncovered intervals, keeping mixed audio live. A bounded combined plan keeps one HDR compositor and HWND swapchain across cached/live intervals. Cached stages suppress all live stages; their exact entry frames are primed offscreen. Inactive HDR decoders remain resident except under device memory pressure. Larger graphs fall back to live or ordinary colour-managed preview. Editing, source/cache invalidation or renderer failure withdraws the cache session. The intermediate is lossy and is never substituted into final delivery.

- HDR ordered effects normalize sources into the working transfer before FP16 processing. Supported basic grades, selected effect-stack operations, adjustment layers and SDR PNG overlays are admitted only on offline parity-gated paths. Live HDR rejects unqualified mixed transfers/effects/masks/adjustments/stills until Windows pixel parity is established. Cached video that has passed independent parity can be monitored.
- Neutral full-duration nested wrappers with identical canvas, cadence and colour settings can be lowered to the child video graph. Original audio and the independent export reference retain the nested structure.
- Independent HDR clip intermediates use straight-alpha RGBA16 native offline capture and lossless 10-bit YUVA444 FFV1 encoding, with a high-precision FFmpeg fallback. Metadata and full-resolution edit/animation-aware colour/alpha samples gate native publication; a bounded sequential reference spool avoids retaining a frame array in RAM. Preview substitution preserves the original HDR transfer.
- Viewer quality modes select 540p, 1080p or UHD at session creation. Adaptive checks timeline complexity and memory pressure; native startup allocation failure can downshift across the decoder, warm-up, swapchain and first-frame transaction. A managed FP16 scratch preflight rejects impossible offline raster requests without silently reducing delivery resolution. The detached confidence monitor exposes reference PQ (no application shoulder), DXGI-adaptive and explicit display-target modes, which do not affect export or pre-display scopes. GPU/decode timing and VRAM-budget ratio are recorded through renderer diagnostics.

## Enable and try

1. Rebuild managed application and native Windows GPU DLL. Enable Windows HDR on a compatible monitor.
2. Choose an HDR PQ or HLG project working space and explicitly tagged original video. Use **Native HDR: Off/On** for the embedded viewer or **Native HDR monitor** for detached confidence monitoring.
3. Experimental native Main10 delivery: set `CRYPTICVIDEO_EXPERIMENTAL_NATIVE_GPU_EXPORT=1` and `CRYPTICVIDEO_EXPERIMENTAL_NATIVE_HDR_EXPORT=1`.
4. For HDR pre-render also set `CRYPTICVIDEO_EXPERIMENTAL_GPU_PRERENDER=1` and `CRYPTICVIDEO_EXPERIMENTAL_HDR_PRERENDER=1`. Enable viewer Cache, render an explicit HD/4K range, then enable the native HDR viewer. Partial coverage uses one persistent HDR compositor for up to four nearby verified tiles. Uncovered intervals use live HDR if admitted or the ordinary colour-managed SDR decoder under the same audio clock. Native failure attempts canonical software Main10 encoding with the same metadata and independent parity gates. A separate software codec manifest identity prevents native attribution. If both fail, no HDR tile is published.

## P1 review remediation

- Canonical mixed-transfer conversion: SDR display gamma 2.4, absolute SDR white, fixed 1000-nit component-wise zscale HLG reference; separate BT.2100 display OOTF. Extended-range RGB10 clipping and unqualified effect combinations remain subject to independent offline parity, not silently enabled in the live viewer.
- HDR scheduler awaits actual native presentation outcome instead of treating queued work as displayed. Obsolete/deadline-expired frames are discarded. Scope publication is generation-aware and every local clear also clears the embedded colour workspace.
- Embedded preparation is joined on close; active independent FFV1 clip previews explicitly prevent incompatible native HDR activation. The native HWND is retained until native work drains.
- Native alpha proof samples at delivery resolution and follows the existing export boundary/effect/animation sampler. Software HDR cache fallback uses explicitly tagged Main10 and verifies exact metadata and sampled pixels before publication.

## Follow-up P1 remediation

- Offline HDR alpha and export share exact edit/cadence admission; unknown source cadence rejects native delivery. Native strict decoding remains authoritative for source timestamps.
- The audio-master scheduler propagates an absolute monotonic deadline. A synchronous native validity callback checks expiry and supersession immediately before Present, after the GPU fence. Older DLLs require a rebuild for this checked presenter.
- Embedded and detached startup use the common preview-preparation reservation. The startup transaction owns decoders, cache warm-up, swapchain and first-frame preparation; allocation failures can downshift. Explicit editor seeks/pause supersede pending frames; failed or expired presentations expire scope measurements.
- On explicit application exit, if native shutdown remains unresponsive after 15 seconds, log and terminate the editor process rather than destroy an HWND still in use. Ordinary viewer withdrawal continues to await verified native retirement. This is a last-resort shutdown policy, not successful native cleanup.
- Canonical software Main10 tile preparation retains sliced automation and nested/temporal graph data; native-ineligible graphs can now use software encoding. Software validation uses edit-aware samples or bounded distributed samples when structural coverage exceeds the native comparison budget.

## Second follow-up remediation

- Shared immutable native/software span schedule covers exact half-open intervals, including leading/trailing/interior gaps. Up to four nearby verified Main10 tiles are selected. The native HDR compositor stays resident; the existing software producer runs only in uncovered intervals if a live HDR graph is unavailable. Dropped software deadlines also retire prior HDR picture/scope ownership. Original audio remains on the same transport clock.
- Native visibility must not use Avalonia 11.3.22 HideWithSize during a rolling gap: the pinned Win32 attachment moves its holder offscreen, invalidating DXGI output selection. The holder visibility guard preserves arranged geometry, suppresses layout-driven reveal while software owns the picture and only shows the host after a checked HDR submission. Guard installation failure withdraws mixed HDR instead of throwing during native control creation. This platform integration requires Windows validation.
- All editor transport stops and replacement starts invalidate HDR epochs; native submission also checks the authoritative player generation. UI completion distinguishes generation validity from an already-met presentation deadline.
- Tile staging reserves the worst-case full-resolution parity spool in addition to two encoded payloads; native encode/mux and software validation enforce their respective allowances. Free space is rechecked before disk-backed sample storage. Regression contracts cover interval boundaries, live fallback and budget arithmetic.

The three previous P1 findings have code-level remediation. Follow-up review also corrected hidden-HWND geometry and missed-software-frame ownership. Windows managed/native build and HDR device tests are still release gates.

## Remaining limitations

- UHD selection is session-based, not a continuously adapting frame-by-frame policy. Cached/live stage changes no longer recreate the renderer. Decoder residency is bounded to four sources and memory pressure can still cause decoder reopens; gapless playback and sustained 4K60 have not been demonstrated.
- Complex grading (LUTs, curves, wheels, temperature/tint and other unsupported controls), unsupported animated/temporal effect stacks, non-neutral nested subgraphs, arbitrary still formats and other unsupported blend/mask/key modes remain on the established colour-managed software path. This is not a scene-linear grading workflow.
- Main10 disk cache tiles remain bounded, lossy, video-only intermediates. The canonical software preparation path admits complex effects independently of native lowering. Complex partially cached graphs use the existing rolling producer for SDR fallback spans. Additional tiles outside the current bounded stage table remain software/live until a new viewer session is prepared. Lossless HDR alpha clips are separate FFV1 files; preview decoding of those files remains on the software path. Native rendering of alpha clips involves offline CPU readback, not an all-GPU encode.
- Explicit peak targets and reference PQ are display controls, not measured physical calibration. Cross-vendor parity, performance and long-running stability remain unmeasured.

## Qualification

A local synthetic FFmpeg 7.1.5 filter check confirmed that separate opaque colour and alpha placement preserves a partially transparent 10-bit test pixel and zero-alpha padding. This is not a managed application test, FFmpeg 9 qualification or Windows GPU test. Added regression contracts have not been executed here. Local FFmpeg 7.1.5 synthetic tests also confirmed 30 neutral SDR→PQ/HLG transfer samples at 100/203/300-nit white within one 10-bit code value, and Main10 PQ/HLG software encoder stream metadata with explicit VUI. Saturated reference patches distinguish component-wise zscale HLG conversion from the display OOTF. Windows FFmpeg 9/native shader parity remains required.


- Windows managed build and native DLL build; run GPU advanced contracts and native shader compilation smoke, including PSHdrDelivery, PSDeliveryMask and HDR scopes.
- Compare equal frame IDs at identical raster geometry against independent unencoded FFmpeg references: PQ/HLG ramps, mixed SDR/PQ/HLG sources, fades/dissolves, supported transitions, masks and transforms. Validate dark patches, saturated colours and peak rolloff separately; reject unsupported/mislabeled clips.
- Check HLG black, 0.5 signal (~50.7 nits at 1000-nit peak), 0.75 (~203 nits), 1.0 (1000 nits), and invariance of pre-display scopes across display peak changes.
- Exercise audio-master play/pause, seek/reverse shuttle, dropped-frame accounting, editing during decode, project changes, viewer/monitor transitions, movement to SDR monitor, device loss, old DLLs and cancellation.
- Verify Main10 intermediate metadata, source mutation, manifest tampering, missing tiles, partial coverage, cache clearing, disk limits, cancellation, and original audio continuity.
- Test native export fallback and HDR playback/scrub latency, VRAM residency and eight-hour stability on supported NVIDIA, AMD and Intel configurations. No performance or hardware qualification claims until measured.
