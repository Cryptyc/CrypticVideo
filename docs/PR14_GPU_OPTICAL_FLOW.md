# PR 14 — GPU optical flow (experimental native integration)

## Implemented
- ABI 27: native decoder seeks to a certified continuous stream's preceding frame and retains it until the next actual presentation timestamp is available. A retained AVFrame reference preserves its D3D11VA surface. Exact PTS selects the original frame; a confirmed decoder EOF holds the last preceding frame within the managed source-duration bound. Missing, corrupt, discontinuous, duplicate/reversed timestamps and unsupported geometry fail closed. Keyed decoder copies are fenced before reuse. Mode 3 remains a legacy exact-CFR diagnostic path; mode 4 consumes the actual source-time map for CFR/VFR, reverse, speed ramps and freeze. Freeze selects the next original presentation when between timestamps.
- Persistent per-source GPU frame-pair cache, certified identity checks, memory admission and eviction on source retirement/pressure. No raw frame readback in video rendering.
- Real box-filtered half and quarter resolution pyramids, bounded ±64 pixel motion capture, local subpixel refinement, bidirectional confidence and edge-aware per-pixel reconstruction of the compact motion grid. GPU cut classification, inconsistent-motion rejection and linear-light HDR PQ/HLG synthesis with the original transfer re-encoded for composition.
- Persisted Optical Flow Motion Blur effect in BLUR & FOCUS. Mode 5 schedules up to nine trailing samples over two sequence-frame intervals, clamped to clip start; a GPU accumulator integrates successive decoded pairs and resets across detected cuts or uncertified gaps. The amount controls the exposure length. Native admission currently supports one isolated static shutter/retime stage, opaque sources, supported colour/raster and neutral upstream effect stack. Unsupported combinations use the software path.
- Software SDR timeline fallback: 4x FFmpeg motion interpolation, weighted trailing temporal accumulation, and original alpha/length preservation. At HDR precision, unknown clocks, adjustment layers or unsupported source geometry, use a documented three-frame temporal approximation instead of downconverting to 8-bit. The fallback is not pixel-identical to the GPU algorithm.
- Native preview, supported SDR/HDR delivery, and retimed render-in-place candidates retain existing independent parity gates. Native shutter candidates needing sliced temporal pre-roll continue to fall back. Actual-timestamp sources do not use exact-CFR boundary prewarming. Native cache policy is versioned.
- GPU-assisted translation, similarity and planar/contour tracking. The native tracker caches the latest exact gray frame-pair content and compact motion fields, rejects cut/inconsistent/low-confidence seeds, and uses the existing CPU bidirectional feature verification and robust geometric fitting. Rejected seeds retry the original predictor.
- Tests: managed timing, effect admission and fallback graph; HLSL compile; WARP translation, HDR, wide motion, multi-pair exposure and cut tests; native compositor CFR/VFR seek, EOF hold, shutter and idle trim fixture. Opt-in hardware benchmark for 1080p and 4K records five fenced iterations' median/max wall-clock estimate, synthesis, and same-pair nine-sample exposure costs plus planned texture allocation and DXGI budget/usage. This benchmark is not a full end-to-end performance qualification.

## Enable and qualify on Windows
Rebuild the managed app and native DLL together (ABI 27). In PowerShell:
```powershell
$env:CRYPTICVIDEO_EXPERIMENTAL_GPU_OPTICAL_FLOW = "1"
```
Choose Optical Flow in the Time Remap inspector, or add Optical Flow Motion Blur from the effects catalogue. Native export/render-in-place retain their own opt-ins and validation. The new native path is experimental; leaving the variable unset preserves existing retime behaviour.

```powershell
.\scripts\Test-WindowsIntegration.ps1 -Profile short -RequireHardware
```
The script builds the exact checked-out revision, compiles shaders, runs WARP and managed regressions, generates the VFR fixture and runs the hardware compositor and benchmark. For a standalone compute benchmark after the native build, run CrypticVideo.OpticalFlowSmoke.exe --benchmark from the native Release folder.

## Actual validation and limitations
- Linux FFmpeg 7.1.5 standalone filter experiments preserved the expected frame counts at NTSC (12 frames) and integer rate (1, 2, 7 frames). The generated VFR fixture's PTS were verified (0, 1/30, 3/30, ... 34/30). These are filter/fixture checks, not execution of the managed app or pinned Windows FFmpeg 9.0.2.
- Windows managed/native build, HLSL compilation, WARP, GPU compositor/driver execution, performance and native export acceptance have not been run in this environment. No pass is claimed for those gates.
- The field is a compact hierarchical block estimate reconstructed per pixel, not independently estimated full-resolution dense flow. Capture and exposure are deliberately bounded. The software HDR shutter is a precision-preserving approximation, not motion-compensated parity. Complex effect stacks, shutter combined with retiming, multiple simultaneous flow stages, or unsupported media retain fallback. Real-device performance, cut classification, timeline slicing, native/export parity, and quality on challenging footage require qualification before enabling by default.
- Keep draft until the Windows gates pass. Do not add CI workflows or merge main.
