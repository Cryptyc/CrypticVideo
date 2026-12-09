# PR5 — GPU effects library

ABI 16 extends the ordered SDR D3D11 raster path to 27 non-temporal effect kinds. New in this revision: deterministic static/animated film grain, lens distortion, spatial noise reduction, pixelation, edge detection, tilt-shift, adaptive sharpen and basic Colour Look. Basic colour filters and blur/sharpen can now participate in ordered expanded stacks. Visibility masks are applied after the GPU raster passes, except Colour Look uses the unused polygon constant slots and must remain unmasked. Effect masks and corner-pin combinations remain on the software path.

GPU kernels are bounded and keep intermediate data on device. Two reusable BGRA8 surfaces suffice for ordinary passes, three for separable diffusion, tilt-shift and blur. The 128 MiB scratch cap and pressure/idle/pause trim continue to apply. No extra allocations per effect instance are retained. Animated grain phase is computed from the clip-local clock, never decoder history.

## Fidelity limitations
These implementations are approximations, not validated pixel parity: GPU grain uses a deterministic integer hash rather than FFmpeg's sine hash, median uses nine sparse RGB samples, mosaic averages 16 samples, lens distortion works in RGB, and adaptive sharpening is contrast-limited cross sharpening rather than FFmpeg CAS. Gaussian diffusion and basic colour look also differ numerically from software. Native execution remains limited to original neutral SDR fitted 16:9 sources, four stack entries, identity spatial transforms, and static nonlinear amounts. Complex LUT/curve/wheel looks, effects masks, corner pin, non-neutral legacy grades, source effects and HDR are rejected. Native Colour Look supports basic enabled grades only. No changes to node compositing or OpenFX.

Motion Trails and Temporal Shutter Blur still require deterministic pre-roll and per-stage history; the production FFmpeg path remains the reference. Secondary-parameter animation and optical-flow blur remain outstanding. Do not silently substitute a history-dependent approximation when seeking. No Windows GPU performance/pixel parity claim.

## Validation
Run PlaybackEffectsChecks for managed ABI, effect opcodes, deterministic clock, look constants, mask admission and temporal fallback. Rebuild ABI 16 native DLL and execute ShaderCompileSmoke, CompositorSmokeTest and fidelity V2 at 540p, 1080p and 4K. Check shader compilation and actual device execution before merging. Windows tests not executed in this environment.
