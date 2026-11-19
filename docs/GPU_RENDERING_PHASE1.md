# GPU-native rendering — Phase 1: D3D11 composition interop prototype

## Scope

This PR introduces an **opt-in, real D3D11 texture-to-Avalonia presentation
prototype** inside the existing viewer. It deliberately does not change how
CrypticVideo decodes sources, composites timeline effects or exports projects.
The media pipeline still emits CPU-readable BGRA frames and the existing
`WriteableBitmap` remains present behind the GPU test surface.

Use **D3D11 Test: Off/On** in the viewer transport controls. When enabled:

1. A native hardware **ID3D11Device** is created through SharpDX 4.2.0
   (the API wrapper used by Avalonia's own 11.3.22 GPU-interop sample).
   The device requires BGRA support; no software WARP adapter is selected.
2. An embedded HLSL VS/PS pair draws a moving grid and colour ribbon onto
   a BGRA8 D3D11 render-target texture using the GPU. A small dynamic
   constant buffer carries elapsed time and texture dimensions.
3. The texture uses `D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX` and provides
   a DXGI global shared handle. No CPU pixel readback is performed.
4. `Compositor.TryGetCompositionGpuInterop()` checks Avalonia's graphics
   backend for `D3D11TextureGlobalSharedHandle` import support.
5. `ImportImage()` imports the GPU texture and a
   `CompositionDrawingSurface.UpdateWithKeyedMutexAsync(image, 1, 0)`
   operation presents it to an Avalonia `CompositionSurfaceVisual`.
6. Text labels, masks, selection controls and viewer interaction overlays
   remain Avalonia controls **above** the GPU surface.
7. A bounded (up to three) texture ring never reuses an in-flight frame,
   follows the compositor's completion tasks, and cleans up or retires
   textures after resize.

This is a **GPU test pattern**, not a GPU-accelerated timeline renderer.
The existing video playback and FFmpeg audio clock continue underneath.
No new native compiler or bundled unmanaged executable is required: SharpDX
loads Windows Direct3D11/DXGI system libraries.

### Device reset and fallback

- **D3D11 Test: On/Off** starts/stops the test. Default is **Off** every
  launch; neither project state nor editor preferences are changed.
- **Options → Reset D3D11 Preview Device** releases all GPU textures,
  imported composition images, shaders and native device resources; after
  awaiting pending presentation tasks it creates a new D3D11 device,
  shaders, shared-texture ring and surface.
- **Options → Simulate D3D11 Device Loss** exercises software fallback
  without causing an actual Windows GPU device reset/TDR.
- D3D11 device-removed status is checked every draw; exceptions from
  native device creation, shader compilation, sharing or compositor
  presentation automatically stop the test, release resources, hide its
  visual and reveal the **existing FFmpeg software preview**.
- Unsupported Windows graphics backends, Remote Desktop sessions,
  other GPUs/adapters or missing native libraries fail gracefully.
- The compositor's GPU import lifecycle is respected: imported images are
  disposed asynchronously after their last presentation task, before
  their underlying DXGI textures are destroyed.
- Phase 0 instrumentation records CPU command-submission/interop wall
  time in `D3D11 test GPU submission + interop`; it is **not** native
  D3D11 GPU execution time, which still requires timestamp/disjoint
  query instrumentation in a later phase.

## Non-goals

- No FFmpeg D3D11VA decoder/frame-pool integration yet (Phase 3).
- No GPU-based clip/effect/mask/transition composite or CUDA migration
  (Phases 4–5).
- No change to GPU hardware encoding, exports, background render cache,
  project files, undo, playback scheduling or audio mixing.
- No claim of zero-copy **timeline video**: only the GPU-generated test
  texture reaches Avalonia without CPU readback.
- No CI or automated build workflow.

## Manual Windows validation (no CI)

1. Build with the application's normal `dotnet build` on Windows.
   NuGet restores `SharpDX.Direct3D11` and `SharpDX.D3DCompiler` 4.2.0.
2. Open the viewer and verify **D3D11 Test: Off** on startup. Normal
   video preview, audio and effect/export paths must remain unchanged.
3. Press **D3D11 Test: On** on a graphics-capable Windows machine.
   Verify the animated cyan grid/ribbon and the GPU test label. The
   status bar must indicate a real D3D11 device.
4. Verify editing overlays, mouse hit testing, viewer transform
   handles and the timeline remain operational above the test layer.
5. Toggle Off; the normal software viewer reappears immediately, including
   the most recently composited timeline frame.
6. While test On, choose **Reset D3D11 Preview Device** repeatedly.
   Confirm a new test texture appears, audio does not restart, and
   GPU memory does not grow without bound. Repeat during window resize.
7. Choose **Simulate D3D11 Device Loss**. Confirm the test surface hides,
   a fallback message appears and FFmpeg video/audio playback continues.
   Click On again to verify recovery.
8. Force an unsupported backend/driver (e.g. Windows RDP or software
   Avalonia renderer). Starting GPU Test must show a useful failure and
   leave software playback operational, never a blank viewer.
9. Change monitor DPI/scaling and resize or detach/restore the viewer.
   Ensure the GPU visual follows its bounds and no texture-use-after-free
   errors appear.
10. Open/close the editor repeatedly with the test On. No orphaned
    imported textures, native DXGI objects or unmanaged SharpDX instances
    should survive application exit.
11. Run Phase 0 playback benchmark with the GPU test Off and On to verify
    results for the **FFmpeg graph** remain separate from GPU test visual
    timing. Actual GPU-kernel execution still reports N/A.
12. Confirm export quality / output project content are unaffected.

## Technical dependencies / source

Based on Avalonia **11.3.22** public GPU composition interfaces and the
repository's reference D3D11 demo at:
`AvaloniaUI/Avalonia/samples/GpuInterop/D3DDemo` (tag 11.3.22).

This proof uses SharpDX 4.2.0 to create a genuine hardware D3D11 device
without requiring a C++ toolchain just to validate shared-texture
presentation. SharpDX is an archived project; production renderer phases
may replace its bindings with a native C++/Direct3D bridge, but the
Avalonia composition boundary and fallback semantics can remain intact.

**Important:** The current environment does not contain Windows, the
.NET SDK or a D3D11 device. This PR requires the above manual compilation
and runtime verification before being treated as production-ready.
