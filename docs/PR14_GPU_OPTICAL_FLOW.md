# PR 14 — GPU optical flow (native foundation)

## Implemented
- A reusable D3D11 feature-level 11 compute engine for opaque normalized SDR inputs. Motion is estimated on an 8-pixel grid in both directions, with a bounded ±24-pixel integer search, local refinement, photometric error and confidence. The field can be consumed on-device by future tracking kernels.
- Motion-compensated inverse warps use forward/backward consistency and confidence weighting; unreliable regions choose the nearest input. Phase 0/1 select exact endpoints. Explicit cuts select the nearest input and disable shutter accumulation. Five motion-compensated samples provide a bounded shutter integration mode.
- Persistent per-instance textures and constant buffer, no production CPU readback. Source SRVs must remain immutable until queued work finishes. The caller must own the immediate context, ensure no incompatible bindings, synchronize shared textures and account for allocations before construction.
- Output and vector SRVs are borrowed and overwritten on reuse. Failed requests invalidate the relevant published output. Inputs must be same-device, single-mip, non-MSAA and same-size SDR RGBA; output and fields are RGBA32F. Dimensions are limited to 4096×2160; RequiredBytes reports raw texture allocation, excluding driver overhead and source copies.
- Native build registration, shader compilation smoke, and WARP pixel regression executable integrated into the existing Windows integration script. No workflow changes.

## Validation
Run the normal native Windows build with -SmokeTest, then:
```powershell
.\CrypticVideo.ShaderCompileSmoke.exe <repository>\native\GpuDecoder
.\CrypticVideo.OpticalFlowSmoke.exe
```
The WARP suite tests a deterministic four-pixel translation, forward/backward fields, exact endpoints on an odd-sized raster, a midpoint pixel, five-sample shutter integration, explicit cut handling, flat regions and invalidation. Real hardware timing, compilation and GPU execution are not verified by this change.

## Remaining production integration (merge blockers)
- Exact source PTS bracketing (including VFR, trim, reverse, speed ramps, freeze and EOF), immutable decoded source-pair lifetime with keyed mutex/fence ownership and device recovery.
- Connect the engine to typed graph planning and native compositor/export/render-in-place. Include source identity, exact pair PTS and phase in cache keys; integrate allocation accounting, budget and cancellation. Preserve audio and existing FFmpeg fallback; do not claim a native path before it is selected.
- Automatic scene-cut detection, robust multi-scale/subpixel estimation, improved occlusion handling, HDR/scene-linear colour and alpha treatment. Current block field is not a production-quality dense optical flow algorithm and has limited capture range.
- Expose a real optical-flow motion blur effect with consistent software fallback and use flow to seed tracking with confidence/rejection; neither UI feature is wired by this foundation.
- Windows build, native shader and WARP smoke execution, end-to-end retime/seek/export parity, and real-device 1080p/4K profiling.

Existing projects and the Optical Flow remap option continue to use the existing FFmpeg implementation. This draft is not ready to merge.
