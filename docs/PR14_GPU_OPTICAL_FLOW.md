# PR 14 — GPU optical flow (experimental native integration)

## Implemented
- D3D11 feature-level 11 compute engine: bidirectional 8-pixel vector grid, bounded ±24-pixel coarse low-pass search, local and subpixel refinement, photometric confidence and forward/backward consistency. GPU-only whole-pair cut classification and confidence-weighted motion-compensated synthesis. Explicit cuts choose the nearest original and bypass shutter accumulation.
- Five-sample motion-compensated shutter kernel. HDR PQ and HLG decode before spatial interpolation and temporal accumulation, then encode to the original signal transfer. SDR retains its existing signal-space interpolation. Opaque video only; no alpha reconstruction.
- Exact matching-CFR source frame scheduling from the existing integrated clip time map, including forward, reverse, variable speed and freeze timing; trim/slice phase is preserved. Both requested PTS are independently checked by the native decoder. Non-CFR, unknown duration, unsupported source range, unsupported effects, multiple retimed stages and oversized raster configurations reject native admission.
- ABI 26 carries exact rational period and phase in reserved slot 31 while retaining the 60,640-byte descriptor size. One retimed source stage may own private copies of two immutable decoded textures, fenced before releasing each keyed decoder texture. The native compositor consumes the reconstructed SRV. Cached fields are reusable only for the same certified source identity and frame pair. Source reclamation, pressure, inactive stages and rebind/close drop the relevant workspace. Scratch accounting reserves the field/output plus two frame copies.
- Native preview, delivery and render-in-place candidate integration, including supported HDR dedicated source rasters; existing export and tile pixel-parity gates remain mandatory. Parity sample selection includes retime keys and fractional interpolation phases. Native cache policies include the flow algorithm version.
- Optional GPU translation-tracking seed from existing grayscale analysis frames. A small GPU field readback supplies a confidence- and consistency-checked prediction. The existing CPU matcher verifies both directions; rejected seeds retry the original CPU search. Similarity and planar contour tracking remain unchanged.
- Tests: shader compilation, deterministic WARP vector/endpoint/midpoint/shutter/cut/invalid-input and HDR linear-light pixel oracle, managed CFR rational schedule and trim/reverse tests, native decoder-to-compositor repeat/seek/idle-trim/endpoint parity. No CI workflow added.

## Enable for experimental qualification
On Windows, rebuild the native DLL and managed app (ABI 26), then launch with:
```powershell
$env:CRYPTICVIDEO_EXPERIMENTAL_GPU_OPTICAL_FLOW = "1"
```
Choose Optical Flow in the existing Time Remap inspector. The existing native export and render-in-place opt-ins must also be enabled for those workflows. Rejected plans and parity failures retain the established FFmpeg motion interpolation route. The default (unset environment variable) preserves existing project output and CPU tracking. Native shader output is not assumed to be identical to FFmpeg minterpolate; export and cache candidates must pass the existing independent validation.

## Validation
Run the native Windows build with -SmokeTest and the existing Windows integration suite:
```powershell
.\scripts\Test-WindowsIntegration.ps1
```
The shader smoke and WARP regression are integrated into the suite. Its tagged CFR video fixture exercises the real decoder/compositor path. Also test forward/reverse ramps, trim and split, cancellation/device loss, source replacement, 540p/1080p/4K timings and peak GPU memory, PQ/HLG preview/export, and fallback parity. None of the Windows build, HLSL compilation, GPU/WARP execution or physical device tests were run in the Linux editing environment.

## Remaining merge blockers
- True VFR timestamp bracketing and source-EOF policy for fractional samples beyond the last certified CFR frame; those cases deliberately fall back. The existing software reverse/freeze filter semantics need end-to-end parity confirmation.
- User-facing standalone optical-flow motion blur effect, its complete multi-frame exposure scheduling, and equivalent software fallback. The shutter synthesis kernel is implemented and tested in the smoke suite but is not wired to a persisted effect or production timeline control.
- Full dense multiscale/pyramidal flow and wider motion range, improved occlusion confidence and nonrigid/planar GPU-assisted tracking. The current coarse/fine block grid is bounded, not dense neural optical flow.
- Windows build, shader compilation, WARP, native device and end-to-end quality/performance qualification, including verifying HDR and native export acceptance. Keep draft until these gates pass.
