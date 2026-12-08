# PR4 — Expanded video effects

The ordered stack now includes 19 new effects; all are available through the effect browser and clip inspector. Static source effects use the same builder and parameter bounds; time-dependent effects belong to timeline clips. Drop Shadow is also available on title graphics, where the generated PNG already has transparency. It runs before clip keying/masks/transforms and does not generate a shadow from later-stage keying or masks. A fully opaque image has no alpha silhouette to cast a shadow.

## Backend and timing contracts

- Primary amount is keyframeable using the existing endpoint blend. Additional scalar parameters are static, validated and serialized with each immutable effect. Null secondary values retain defaults for older projects.
- Generated RGB equations explicitly select 8-bit or 10-bit planar RGB from the working space. This is display/code-value processing, not a scene-linear physical lens model. Pixel-based spatial settings use the existing fitted 960-wide preview reference canvas, scaled to the actual render size; adaptive lower-resolution preview still has less sampling detail.
- Motion Trails requires four preceding frames; Temporal Shutter Blur requires two. Consecutive temporal effects add their required history. The preview slice retains the original immutable snapshot and adds only necessary earlier frames to video inputs, discarding them at the output. Nested sequences resolve their own history. Audio keeps the requested visible window. Ordinary media and nested sequences in time-dependent projects use a stable resampling clock and bounded neighbouring-frame decode padding. Complex speed remapping and non-frame-aligned edit boundaries retain the existing renderer's limitations.
- Animated grain uses a deterministic function of pixel coordinates and clip-local time. It does not depend on decoder RNG history or frame numbers. Static grain does not animate.
- Native HLSL ABI 8 adds Vignette and Lens Flare, and single static first-pass Directional Motion Blur, Chromatic Aberration, Radial Blur and Wave Displacement. The latter require a neutral base grade, no legacy preset, identity spatial transform, no other spatial pass, and only supported subsequent analytic filters. All new native effects reject non-neutral legacy colour stacks and non-original/10-bit inputs. Nonlinear animated spatial effects and other unsupported orders remain on FFmpeg. Old ABI 7 native compositor DLLs must be rebuilt; they are rejected instead of silently ignoring the new opcodes.
- Expensive software effects contribute greater weight to the adaptive preview resolution/window policy. A per-render estimated temporal history memory budget rejects excessive graphs before launching FFmpeg. No performance speedup is claimed until benchmarked on Windows.

## Validation commands

```powershell
dotnet run --project tests/PlaybackEffectsChecks -p:BundleFFmpeg=false
dotnet run --project tests/PlaybackEffectsChecks -p:BundleFFmpeg=false -- --expanded-effects-smoke "C:\path\to\ffmpeg.exe"
dotnet build -p:BuildNativeGpuDecoder=true
```

The opt-in FFmpeg test runs synthetic frames through the actual generated filters, verifies non-neutral default effects (shadow tested with transparency), duplicate animated graph labels, temporal/animated-grain seek parity and export/preview parity through the production sequence graph. Use the pinned Windows FFmpeg executable and rebuilt GPU bridge. Run the existing native compositor smoke and rendering-fidelity diagnostics against supported and rejected effect stacks. Also validate 4K, nested clips, adjustment layers, masks, proxy switching, and source settings edits.

## Outstanding boundaries

- True optical-flow/velocity-vector motion blur is not implemented. Temporal Shutter Blur is causal temporal averaging, not motion-vector integration.
- The remaining complex/temporal effects do not have dedicated native shaders. The current native compositor intentionally supports one spatial sampling stage rather than arbitrary ordered GPU multipass effects.
- Secondary-parameter animation, scene-linear physical optics, shadows generated after keying/masking, and GPU performance/pixel-parity measurements require additional work.
- Local FFmpeg 7.1.5 tests used equivalent filter expressions: 56 applicable default effect/format cases plus six frame-hash seek parity checks. The .NET harness, pinned Windows FFmpeg 9.0.2, HLSL compilation and hardware parity were not executable in this environment.
