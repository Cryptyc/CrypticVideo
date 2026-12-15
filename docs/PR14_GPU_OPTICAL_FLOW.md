# PR 14 — GPU optical flow (experimental)

## Architecture
- ABI 31 retains the layer constants and adds a per-stage witness protocol. Rebuild application and DLL together.
- Native flow estimates bidirectional fields from certified presentation brackets, refines dense motion offline and caps interactive work. Explicit requested-pair caches cannot be reused as certified PTS brackets.
- Nine trailing shutter samples follow clip timing. Supported upstream effects and animation run at each exposure sample; downstream effects run once. Retained unblurred mask bases, last-sample alpha and mixed-transfer normalization expand native coverage.
- Supported leaf reverse clips use disk-backed chronological reconstruction and bounded FFV1 chunks, followed by lossless reverse/rejoin. Chunk planning caps retained reverse frames at 256 MiB; staging has a separate 64 GiB ceiling and free-space checks. Export, preview windows and cache reference paths use the preparation service.
- Supported high-bit-depth planar leaf retiming uses independent CPU bidirectional motion estimation, consistency-weighted warping and exact decoded PTS brackets, preserving source sample precision. This is not yet a linear-light HDR equivalent of native flow. High-bit-depth software shutter still uses temporal accumulation.
- The worker reports conditions and exact cut/EOF/gap presentation identities separately for each source stage. Export and tile validation merge mandatory boundary witnesses with structural samples, rejecting over-budget cases.
- Tracking uses an isolated worker and retirement barrier.

## Validation
Enable with `$env:CRYPTICVIDEO_EXPERIMENTAL_GPU_OPTICAL_FLOW = "1"`. Rebuild both components. Run `.\scripts\Test-WindowsIntegration.ps1 -Profile short -RequireHardware` on Windows.

Local equivalent-filter checks on Linux FFmpeg 7.1.5 (not compiled application execution):
- 30-frame 29.97 fps lossless chunk/reverse/rejoin test: all frame hashes matched.
- Four fractional-anchor VFR chunking cases (8/10-bit, 30/29.97 fps): all 17 frame hashes matched the corresponding inline reference. The 10-bit reference used frame blending, not the new CPU estimator.
- Rawvideo/framehash tee produced matching frame byte counts and monotonic microsecond presentation timestamps.
- Previous reverse, ramp and shutter equivalent-filter checks remain recorded in PR history.

Added managed CPU translation/cut/precision tests, overlapping per-stage witness tests, chunk-budget tests and Windows prepared-source VFR fixture tests. These have not been compiled or executed here.

## Remaining review gates
- Windows managed/native build, HLSL/WARP, real GPU execution, native pixel parity and measured throughput remain unverified.
- Long nested reverse and unsupported source formats/rotations need bounded preparation or a compatible fallback. Disk staging and subprocess startup latency need qualification; the staging ceiling is not a global resource reservation.
- Multiple shutters, arbitrary temporal prefixes, corner-pin/adjustment combinations and mixed-transfer effect masks still require software. High-bit-depth software shutter is not yet motion compensated; CPU retiming still requires HDR transfer-domain and chroma-cut qualification.
- Keep draft and opt-in. No CI workflow added. Do not merge before remaining correctness and hardware gates pass.
