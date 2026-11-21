# GPU-native rendering — Phase 5: advanced feature parity

## Architecture

Phase 5 extends the opt-in Phase 4 D3D11/HLSL compositor and introduces **two explicitly different execution modes**. This distinction matters for colour and feature correctness.

| Preview mode | Where advanced operations execute | GPU role |
| --- | --- | --- |
| **GPU FX: On** | HLSL for supported SDR effects, graphics, adjustment nodes and advanced transitions | Hardware decode, compositing and presentation |
| **Advanced: Prepare GPU** | Existing **full FFmpeg filter graph** renders nested/HDR/complex output to a bounded SDR preview | Persistent D3D11VA decoding, HLSL presentation of the prepared result |
| **GPU FX: Off**, unsupported or failed native operation | Existing FFmpeg renderer, unchanged | None required |

The second mode is deliberately labelled **hybrid**. It is not native recursive GPU rendering or an FP16 HDR compositor. It preserves existing edit semantics, nested group isolation and composited HDR tone mapping through the production FFmpeg renderer, then plays the SDR result through GPU textures. Prepared H.264 is lossy and must not be used as an HDR/master export.

## Native features

The Phase 2 typed RenderExecutionGraph supplies layer and adjustment operation ordering. The Phase 5 native plan lowers these operations into bounded GPU shader parameters.

- **Nested sequences:** Use explicit hybrid preparation for full nested group isolation, child effects and HDR. Native nested subgraph isolation is not yet implemented.
- **Adjustment layers:** Native source-free stages process the accumulated video image. Track opacity, clip opacity, adjustment-strength automation and one alpha mask determine effect strength. No decoder is opened for this stage.
- **HDR:** Raw Rec.2020 PQ/HLG input is rejected from the SDR D3D11VA shader pipeline to prevent mislabelled colour. The hybrid path uses existing FFmpeg 10-bit working-space compositing and SDR tone mapping before GPU playback. HDR output/master export is unchanged.
- **Complex effects:** Up to four ordered supported colour effects including grayscale, sepia, exposure, contrast, saturation, gamma and vibrance, with amount keyframes. Single blur/sharpen spatial pass supported, constrained to the first stack position. Temperature/tint use an approximate SDR shader implementation. LUTs, curves and advanced effects still require FFmpeg preparation.
- **Masks:** Rectangle, ellipse and one polygon of up to 16 animated vertices; centre tracking, inversion and feathering are passed in shader uniforms. Effects-only/multiple masks still use FFmpeg.
- **Motion graphics:** Existing Skia text/shape/title renderer creates transparent PNG artwork. Windows WIC decodes and uploads the artwork **once** into a static GPU shader-readable texture. Transform, opacity, masks and transitions then run per frame in HLSL. This is GPU compositing, not GPU font rasterisation.
- **Advanced transitions:** Iris open/close, clockwise sweep, slide in all four directions, zoom in/out and left/right whip alongside existing dissolve and directional wipes. Existing sequence-time easing inputs are used for animation. Fade-through-black and complicated overlap/pre-roll cases retain FFmpeg preparation.

### Memory, lifetime and ABI

- Up to **12 HLSL stages**, of which at most **four** are persistent D3D11VA video decoders.
- Exactly **three** DXGI keyed-mutex BGRA8 output textures shared with Avalonia, plus two bounded ping-pong intermediate targets.
- Static PNG artwork is loaded once per source. GPU conversion of NV12/P010 video remains on GPU.
- Decoder inputs are acquired **before** shader submission and returned only after an event-query GPU completion fence. Output passes through the key 0 → key 1 → key 0 compositor/Avalonia handshake.
- C#, C++ and HLSL now share a strictly laid-out **352-byte shader constant block** (22 float4s). Native compositor ABI is bumped to **5**, with managed loading rejecting stale DLLs.

### Hybrid preparation

The hybrid preparation service captures a RenderSequence snapshot and fingerprints the complete graph plus source-file timestamps and sizes. It then uses the existing transactional, cancellable software FFmpeg render path to create a **960×540 Rec.709 SDR / 20 Mbps H.264** preview file. The native decoder displays this file only after checking that the project, sequence and revision remain the same. Edits, closing/replacing a project or switching sequences cancel preparation.

Preparing is an explicit opt-in operation. Full-timeline preparation is limited to **five-minute sequences** and the local cached file budget is **2 GiB**. Old cache entries may be pruned after seven days; entries currently opened by Windows decoders are skipped when locked. Cache folder:

    %LOCALAPPDATA%\CrypticVideo\GpuAdvancedPreview\

No scheduled/background processing or project schema changes are introduced.

## Windows build

Default build remains unchanged, with no native C++ dependency:

    dotnet build

Optional native C++/D3D11VA/HLSL bridge, requiring Windows x64, the VS 2026 (or 2022) C++ workload with its bundled CMake, and the pinned FFmpeg 9.0.2 shared SDK:

    dotnet build -p:BuildNativeGpuDecoder=true

Optional actual-hardware smoke tests (Phase 3 decoder plus Phase 5 compositing/adjustment/polygon shaders):

    .\scripts\Build-GpuDecoder.ps1 -TargetDirectory .\bin\Debug\net10.0 -SmokeTest -SmokeVideo C:\Videos\sdr1080p.mp4

The compositor smoke test exercises two native decoder sources, keyed-mutex texture sharing and a source-free adjustment shader using a polygon mask and multiple ordered effects. For graphics, an optional title PNG may be supplied as the smoke test's second source argument.

## Manual acceptance checklist

1. Run the default app without the native DLL and verify all existing playback, effects, titles, HDR projects and exports remain functional.
2. Compile the optional bridge; run both native hardware smoke tests on supported Intel/AMD/NVIDIA hardware.
3. Add a title shape over footage, use GPU FX and compare transparency, transform keyframes and opacity to FFmpeg. Check a non-caption title PNG is uploaded once, not per frame.
4. Add a source-free adjustment layer with exposure/contrast, animated adjustment strength and a tracked mask. Confirm correct ordering and only the existing composite is affected.
5. Test a polygon mask with animated contour keys and tracking, including inversion/feather. Verify no corrupted vertex data or unbounded allocation.
6. Add colour effects in an ordered stack, including animated amounts, and one blur or sharpen. Compare GPU/FFmpeg reference frames and validate unsupported stack combinations fail closed.
7. Test iris, clockwise, slide, zoom and whip transitions on clip entrance/exit with easing. Seek into the middle of an active transition.
8. Test a nested sequence containing titles, masks and adjustments; use **Advanced: Prepare GPU**. Confirm correct nested isolation, then native SDR playback.
9. Test Rec.2020 PQ/HLG footage. Native live mode must reject raw HDR; hybrid mode must use the production FFmpeg tone map and clearly state its SDR output.
10. Cancel preparation, edit a title, replace source files and switch sequences while preparing. Never activate an obsolete cached frame.
11. Reprepare an identical snapshot and confirm cache reuse. Change an effect and confirm cache invalidation. Verify the five-minute preparation limit.
12. Resize, reset GPU, simulate device loss and alternate Phase 1/3/5 GPU preview modes; software preview must remain immediately available.
13. Open **Options → GPU Rendering Diagnostics & Benchmarks**, select **Check GPU FX support** and confirm advanced graph/ABI contract checks run without a GPU.
14. Compare export and preview against saved FFmpeg frames. Shader blur, feather, grading and blend modes are **not guaranteed pixel-identical**, so visually validate before colour-critical work.
15. Confirm ProRes, DNxHR, MP4 and HDR master exports remain the established FFmpeg output path.

## Important limitations

The live-native subset does **not yet** implement isolated nested GPU render subgraphs, an HDR FP16/scRGB compositor or native HDR output, arbitrary plugin effects or perfect FFmpeg pixel parity. Hybrid preparation can preserve the full advanced pipeline but incurs preparation time, SDR tone mapping and H.264 compression. The existing FFmpeg preview worker still runs underneath for fallback, scopes and audio-master timing; lower overall CPU usage is not claimed.

**Windows MSVC/.NET compilation, D3D11 driver execution, HLSL compilation, memory tests and rendered-frame comparison must be performed locally.** This repository change adds no CI/workflow or default build checks.
