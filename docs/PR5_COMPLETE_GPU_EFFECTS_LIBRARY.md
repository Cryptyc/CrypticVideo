# PR5 — GPU effects library (first implementation)

ABI 15 adds a bounded ordered SDR raster path in the existing D3D11 compositor. The native shader stack now recognizes 18 effect kinds, including new Drop Shadow, Glow and Halation. Multiple expanded spatial and analytic effects can be evaluated in their declared order for admitted unmasked clips and adjustments. Each intermediate stays GPU-resident; no CPU image transfer or changes to the persistent decoder contract. Glow/Halation use two separable bounded Gaussian sampling passes and screen blending; red-only Halation retains the other channels. Shadow uses straight alpha and transparent out-of-bounds sampling. Gaussian sampling approximates FFmpeg gblur; visual/pixel parity is not yet established.

Two reusable BGRA8 scratch targets suffice for ordinary passes and a third for diffusion, shared across layers, with a 128 MiB bound and existing memory pressure checks. Scratch is evicted after completed fences on pressure, gaps, idle or pause trim. Source and accumulated-composite inputs remain separate from scratch targets. Preview and native export use the same compositor. Rebuild ABI 15 DLL before use.

## Boundaries
- Four stack entries maximum; original, neutral SDR fitted 16:9 inputs only for expanded effects. Ordered mode rejects masks, animated spatial amounts, non-neutral base grades and transforms. Shadow is source-layer only.
- Existing single-pass effect admission remains where appropriate. FFmpeg remains the reference and fallback.
- Not completed: remaining ten expanded effects (static/animated grain, lens distortion, spatial noise reduction, pixelation, edge detection, tilt shift, adaptive sharpen, motion trails and temporal shutter blur), Colour Look, secondary parameter automation, optical-flow blur, unrestricted stacks, perspective combinations, and HDR effects. No node compositing or OpenFX.
- No performance or parity claims until Windows shader, device, and preview/export tests pass.

## Validation
- Run PlaybackEffectsChecks for managed ABI, ordered admission and fallback contracts.
- Rebuild native decoder/compositor and run ShaderCompileSmoke against the production literal (now includes PSStack).
- Run CompositorSmokeTest and rendering fidelity V2 with static stills, videos, adjustments, order reversal, diffusion radii and transparent shadow edges at 540p, 1080p and 4K. Exercise repeated seek, pressure, pause trim, and preview/export parity. This change has not been built or run on Windows.
