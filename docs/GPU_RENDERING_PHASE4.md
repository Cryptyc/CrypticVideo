# GPU-native rendering — Phase 4: HLSL compositing

## Overview

Phase 4 introduces an **opt-in native multi-layer HLSL GPU compositor**
built on the Phase 3 persistent FFmpeg D3D11VA decoders and Phase 2
typed execution graph. It provides GPU rendering for a deliberately
bounded subset of SDR video timelines. The existing FFmpeg renderer is
**unchanged and remains the authoritative full-featured preview/export
backend**, with an immediate fallback behind the GPU preview surface.

### Data flow

    RenderSequence → RenderExecutionGraphBuilder (validated DAG)
        → GpuCompositePlan (1–4 ordered video layer nodes)
        → per-frame evaluated clip/track/mask/keyframe values
        → NativeGpuCompositor (managed C ABI, 96-byte per-layer constants)
        → persistent FFmpeg D3D11VA decoders (one per source)
        → NV12/P010 GPU video processor → source BGRA GPU textures
        → HLSL GPU compositing: layer 0 → layer 1 → layer 2 → layer 3
        → three-slot keyed DXGI output pool
        → Avalonia composition surface (no CPU pixel readback)

The source decoders retain their codec contexts across frames. Each
compositing call first acquires all current source textures and **then**
submits shader passes, ensuring a stalled decoder cannot release a
source buffer that a prior GPU draw is still reading. An event query
fences the GPU work before source surfaces are returned to libavcodec's
pool. Avalonia only receives completed BGRA output through its keyed
mutex \`0 → 1 → 0\` texture handshake.

## Native shader features

| Feature | Phase 4 support |
| --- | --- |
| Transform | HLSL inverse-coordinate rotation, zoom, X/Y pan; clip keyframe values evaluated with existing \`ClipKeyframeMath\` |
| Opacity | Clip opacity multiplied by track opacity, masks and transition coverage |
| Blending | Normal, Multiply, Screen, Overlay, Soft Light, Hard Light, Add, Subtract, Difference, Lighten, Darken |
| Basic colour | Rec.709 SDR exposure, contrast, saturation, gamma, greyscale, or a single corresponding supported stack effect |
| Masks | One enabled rectangular or elliptical clip-alpha mask per clip; invert, feather and tracked centre |
| Transitions | Dissolve, left/right/up/down/diagonal/diagonal-reverse wipes with progress/softness evaluation |
| Layering | 1–4 video sources in existing RenderExecutionGraph bottom-to-top track/clip order |
| Conversion | D3D11VA NV12/P010 to BGRA8, following Phase 3; output SDR/BGRA8 |
| Surfaces | Exactly three shared BGRA8 presentation slots, two internal ping-pong targets, one keyed source texture per decoder |

The shader is compiled with Direct3D's \`D3DCompile\` and renders via a
fullscreen triangle and two bound textures: the accumulated composition
and the current decoded source. Each layer is drawn into the alternate
ping-pong render target; the final frame is copied on-GPU into one of
the three shared output textures and presented via Avalonia. No
intermediate image is downloaded to CPU memory.

**Parity limitations:** The HLSL blend, mask feather and basic grading
implement the intended operations, but their floating-point equations
are not guaranteed pixel-identical to every FFmpeg filter, particularly
soft light, edge feathering and \`eq\` gamma/contrast. Compare reference
renders before relying on this experimental mode for colour-critical
work. Phase 5 is planned to expand feature/colour parity. Export
continues to use FFmpeg irrespective of the preview choice.

## Supported projects and fallback

In the viewer, click **GPU FX: Off/On**. Default is **Off**.

The typed-plan eligibility gate restricts Phase 4 to **up to four
visible video clips** in a **16:9 Rec.709 SDR** sequence. The source
media must be available, unrotated, non-anamorphic 16:9 video. It may
contain ordinary linked or embedded audio (the FFmpeg audio master
continues). The current Phase 4 HLSL backend rejects:

- HDR PQ/HLG/Rec.2020, nonstandard/full-range colour,
  non-16:9 or rotated sources, proxies and aspect-distorting fit modes;
- nested sequences, adjustment layers, titles, graphics and stills;
- keying, polygon/effects-only/multiple masks, LUTs, wheels/curves,
  shadows/highlights/temperature/tint and other advanced grades;
- blur/sharpen/sepia and ordered/animated/multiple effect stacks;
- time remapping, zoom/slide/whip/iris/clockwise advanced transitions,
  colour dodge/burn and unimplemented advanced video features;
- output configurations requiring GPU compositing more than four
  simultaneous sources.

On incompatibility, missing DLL, GPU device loss, FFmpeg decoder
failure, unsuccessful DXGI texture share, timeout, failed Avalonia
image import or shader compilation, the native surface is hidden and
the **established FFmpeg preview remains visible**. On any project
edit (including while paused), the native plan is invalidated
immediately; the editor always uses a fresh snapshot on re-enable.

One deliberate Phase 4 limitation: the existing FFmpeg video worker
continues behind the GPU compositor for instant fallback, still-image
caching/scopes and audio-master presentation. Phase 4 proves native
GPU composition for multiple sources but does **not** yet eliminate
the CPU pipeline or guarantee lower overall CPU usage. Later phases
will implement a full GPU-first playback scheduler and preview/export
unification.

## Build

The native HLSL compositor is compiled into the **same optional
\`CrypticVideo.GpuDecode.dll\`** introduced in Phase 3. There are no
new DLLs or additional packages to distribute. Its new code links
\`d3dcompiler\` alongside \`d3d11\` and \`dxgi\`.

On Windows x64 with .NET 10 and the Visual Studio 2026 (or 2022) C++ tools, which bundle CMake:

\`\`\`powershell
dotnet build -p:BuildNativeGpuDecoder=true
\`\`\`

Or explicitly:

\`\`\`powershell
dotnet build
.\scripts\Build-GpuDecoder.ps1 -TargetDirectory .\bin\Debug\net10.0
\`\`\`

The optional pinned FFmpeg **9.0.2 shared build** is fetched and
SHA-256 checked by the Phase 3 script. The existing static ffmpeg.exe
and ffprobe.exe remain packaged normally for all users.

The default \`dotnet build\` **does not** compile C++ or require
a hardware GPU. No CI/build checks were introduced.

## GPU hardware smoke test

\`\`\`powershell
.\scripts\Build-GpuDecoder.ps1 -TargetDirectory .\bin\Debug\net10.0 -SmokeTest -SmokeVideo C:\Videos\sdr1080p.mp4
\`\`\`

This builds/runs both the existing Phase 3 decoder smoke test and the
new \`CrypticVideo.GpuCompositeSmoke.exe\`. The compositor smoke
exercise opens two persistent decoders, draws two HLSL layers with
opacity, screen blend, transform and mask, and verifies that three
distinct shared BGRA8 textures can be imported into a second D3D11
consumer and keyed \`1 → 0\` successfully.

The smoke test is opt-in and runs locally. It does not use a real
Avalonia window, does not compare rendered pixels against FFmpeg and
does not claim that shader parity has been proven.

## Manual Windows acceptance

1. Build the default app without the native DLL. Confirm playback,
   transforms, audio, effects, masks and export remain unchanged. Click
   GPU FX: On; the UI should explain how to install native support.
2. Build with \`BuildNativeGpuDecoder=true\`; run the native smoke test
   against a supported SDR H.264 file.
3. Add one unmodified 1080p SDR clip, disable proxies, click **GPU FX:
   On**; confirm native footage appears, not the Phase 1 test pattern.
4. Add a second/third/fourth clip across V1–V3 and test layer order
   with overlapping frames. Verify FFmpeg fallback when adding a fifth.
5. Animate rotation/zoom/position with keyframes. Compare HLSL
   transformation direction and zoom anchor to software preview.
6. Vary clip opacity and video-track opacity, test Normal/Multiply/
   Screen/Overlay/Hard Light/Add/Lighten/Darken. Check against FFmpeg.
7. Apply exposure, contrast, saturation, gamma and greyscale. Inspect
   basic image changes and compare representative FFmpeg output.
8. Add one rectangular/ellipse mask: move centre with tracked points,
   adjust feather/inversion and confirm the lower layer is visible.
9. Test dissolve and four cardinal/directional wipes on both entrance
   and exit; seek into the middle of transitions.
10. Add blur, colour LUT, polygon mask, HDR, title graphic, nested
    sequence or adjustment layer. GPU FX eligibility must fail
    gracefully; never silently omit these features.
11. Open **Options → GPU Rendering Diagnostics & Benchmarks…** and
    click **Check GPU FX support** to see graph eligibility and reasons.
12. Resize the viewer and change DPI. Test repeated GPU FX On/Off
    transitions, then Phase 1 D3D11 test and Phase 3 native decoder
    toggles. Only one GPU overlay should be visible.
13. Use **Options → Reset GPU HLSL Compositor** and **Simulate GPU
    Compositor Loss** while playing; confirm software preview/audio
    continues, no deadlocked keyed textures and no unbounded memory.
14. Edit a clip while paused with GPU FX active. The GPU overlay must
    immediately hide and the fresh FFmpeg preview must reflect the edit.
15. Inspect Phase 0 profiling:
    \`Native HLSL composition + D3D11VA conversion wall\` measures
    CPU-side submission and waits, **not** GPU shader kernel execution.
16. Repeat on NVIDIA/AMD/Intel and unsupported/remote GPU setups.
    Confirm fail-closed behaviour and record unsupported drivers.
17. Export MP4, ProRes, DNxHR and HDR with GPU FX enabled/disabled.
    Export files must be unchanged because FFmpeg remains the output
    backend.

## Implementation files

- \`native/GpuDecoder/GpuCompositor.cpp\`: HLSL shaders, colour/mask/
  transition blending, multi-decoder source locking and GPU fences.
- \`native/GpuDecoder/CompositorSmokeTest.cpp\`: optional native test.
- \`Services/GpuCompositePlan.cs\`: typed graph adapter, eligibility
  gating and per-frame keyframe/colour/mask/transition constants.
- \`Services/NativeGpuCompositor.cs\`: C ABI with exact 96-byte uniforms.
- \`Controls/NativeGpuCompositingSurface.cs\`: 3 shared textures,
  Avalonia GPU import, asynchronous present, reset and fallback.
- \`MainWindow.GpuCompositing.cs\`: viewer controls, graph snapshot
  invalidation, project/source lifecycle and status.
- Existing Phase 3 optional CMake/script build paths and the Phase 0
  diagnostics window are extended. No new project serialization schema.

**Validation status:** This implementation needs Windows native MSVC
compilation, D3D11 driver execution, Avalonia runtime checks, and visual
parity testing before being considered production-ready. A static source
review is not a substitute for the above GPU hardware tests.
