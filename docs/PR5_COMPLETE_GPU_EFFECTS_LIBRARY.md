# PR5 — GPU effects library

## Current implementation (ABI 19)
The native SDR compositor implements the 29 existing video effect kinds with explicit admission and fallback. The ordered path accepts the model's full 32 enabled effects, and independent descriptors support effect/visibility masks alongside secondary keyframes and basic animated Colour Look. The native wire is 60,640 bytes: the original shader header and mask bank offsets are unchanged; 32 64-byte descriptors follow them. The native DLL and export worker must be rebuilt together.

Ordered passes execute on reusable BGRA8 scratch textures, two for ordinary effects, three for diffusion/mosaic and four for endpoint appearance blending. Temporal effects use two FP16 accumulation surfaces and an optional four-frame exact-timestamp raw-frame LRU. Each pool has a 128 MiB cap; projected device budget checks, reserved required-target headroom, bounded shader work and pressure/pause/idle eviction avoid unbounded resource usage. The LRU publishes only after fencing the decoded copy; cold misses reconstruct prior frames at exact PTS. A sequential stream with cache capacity can avoid backward seeks after warmup. Current support is one first-pass temporal video effect per timeline, aligned edits and matching source cadence.

Secondary automation uses at most eight endpoint appearances and retains trim endpoints, hold/easing, persistence, undo snapshots, copy and graph invalidation. Native parity sample selection includes effect keys, interval midpoints and temporal startup. Ordinary timelines remain independent of the optional ordered shader's compilation.

## Kernel fidelity
- Mosaic reduces all block pixels with compact separable passes and preserves original alpha; 8-bit intermediate rounding remains.
- Median uses exact per-channel order statistics (3x3 sorting and full-window rank selection for larger radii); excessive workloads use FFmpeg rather than sparse approximate sampling.
- Diffusion uses normalized raster-resolution Gaussian taps with adjacent-tap pairing. FFmpeg's recursive Gaussian differs.
- Adaptive sharpen uses cross and diagonal neighbourhood extrema to derive the adaptive weights. The formulation was checked against FFmpeg vf_cas.c.
- New grain effects use a persisted version-1 integer hash, identical in integer arithmetic to the software expression. Existing version-0 sine grain remains on FFmpeg to preserve authored appearances. Byte quantization and cell-size boundary rounding require device parity validation.
- Basic grading, lens distortion and other colour/spatial kernels remain approximations pending production parity measurements.

## Explicit fallback boundaries
Original fitted 16:9 SDR sources, basic grades, supported affine transforms and bounded GPU work only. Complex LUT/curve/wheel looks, rotation/corner-pin combinations, source effects, temporal adjustments or nested/serial history, mismatched cadence, legacy sine grain, HDR and workloads exceeding safe limits retain FFmpeg fallback. True optical-flow motion-vector blur, node compositing and OpenFX are not implemented here.

## Validation
Independent local FFmpeg raw-frame tests matched integer grain, full-block mosaic arithmetic and clamped median (radii 1 and 2) against CPU oracles. These are algorithm checks, not GPU output tests. Managed tests cover full descriptor capacity, independent masked animated look and graph invalidation. Native smoke includes slot 31 animation, grain pixel oracle, temporal exact-30fps cached/cold/backward seek equivalence, trim and ordered kernels. Windows integration supplies a tagged CFR fixture. Run PlaybackEffectsChecks, ShaderCompileSmoke, CompositorSmokeTest and RenderingFidelityV2 at 540p, 1080p and 4K; also measure playback/decode and device memory. Windows build, HLSL compilation, GPU tests and performance/pixel-parity measurements were not run here. Keep draft until those gates pass.
