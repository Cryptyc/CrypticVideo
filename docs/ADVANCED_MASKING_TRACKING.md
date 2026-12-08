# PR 5 — Advanced masking and tracking

- Animated cubic Bézier handles, per-edge feather, ordered add/subtract/intersect and inversion. Alt/Shift-drag anchors or drag handles.
- Three, five or seven shutter samples of animated coverage per mask before combination. Shutter is 0–0.1 seconds; static masks skip extra samples.
- Native D3D11 ABI 11 supports four masks per stage, 128 tessellated vertices each, independent effects and visibility groups, variable feather and temporal sampling. Rebuild the native DLL. HDR/unsupported graph fallback remains.
- Translation, similarity and planar homography tracking, up to 16 features and bounded clip-local roto keys. Existing 512×288 three-level pyramid, every sequence frame or ~8 Hz fast mode, bounded to 512 samples and 20 seconds.
- Corner pin: create Planar quad (clockwise TL/TR/BR/BL), track it, choose higher overlapping overlay with Stretch fit and neutral affine transform, click Corner pin. Bakes removable transform into mask payload. Software preview/export inverse-sample with transparent outside pixels; GPU falls back. Keys hold beyond overlap; inverse coefficients interpolate.
- AI isolation: choose trusted local U²-Net-compatible ONNX model (float32 1×3×320×320 RGB, first output float32 1×1×320×320 foreground). No bundled weights or downloads. CPU inference on selected frame creates an editable dominant-component polygon with up to 16 anchors; use tracking to animate. Not dense alpha matting or frame-by-frame AI inference.

## Validation
Managed regression cases cover shutter timing, GPU packing, homography, corner pin and contour extraction. Actual Windows build, HLSL execution, ONNX inference and preview/export parity need testing. High-complexity temporal FFmpeg expressions need stress tests. Pre-v24 simple polygons migrate to explicit legacy box feather.

## P1 review corrections
- Masks remain normalized to the fitted pre-affine source raster. The monitor and attachment tools map through Fit/Fill/Stretch and clip affine transforms. Tracking and subject isolation reject remapped or stabilized clips until their prepared source frames can be analysed.
- Analysis results require the same project, sequence, source object and on-disk revision, timing, fit and settings. Effects-mask colour uses independent coverage and preserves original alpha in SDR and HDR; adjustment groups multiply independently on both backends.
- A separate budget of 512 generated contour samples and 48 manual correction keys preserves manual edits during retracking. Error-prioritized decimation protects high-motion samples; balanced FFmpeg interpolation avoids a deeply nested time chain.
- Corner pins bake the tracked surface into canvas space (including source affine animation), store exact inverse coefficients and retain them across trims. Animated or off-canvas poses that cannot form a valid pin are rejected rather than silently clipped.
- Streaming preview writes its complex filter graph to a temporary script instead of the Windows command line, with process-exit and cancellation cleanup.
- New tests cover partial-alpha pixel preservation in 8/10-bit, disjoint adjustment mask groups, fitted raster geometry, stale requests, long tracking banks, pin trim/serialization. Windows build, D3D11 execution and actual ONNX inference remain required acceptance work.
- Native window planning retains the original mask-animation duration, so future contour/track keys do not invalidate a short seek or playback window. Motion attachment checks the target's total keyframe limit before editing.

## P2 issues 10–15
- Adaptive Bézier sampling uses a half-pixel target at the sequence reference resolution, a stable topology across animated poses and a hard 128-vertex cap. Extremely curved contours can exceed the target error at that cap.
- Project format 24 migrates pre-PR5 simple polygons to legacy combined-alpha box blur. The inspector can choose smooth feather or legacy feather; legacy feather uses software rendering. Effects-mask compatibility retains spatial softness without restoring the previous alpha-over-alpha bug.
- Variable edge feather meets at shared endpoint averages and retains the selected value at each edge midpoint; native and software evaluate interpolated feather along each tessellated segment.
- Select 3, 5 or 7 equally spaced shutter samples. Default 3, static masks use 1. Native ABI 11 / export protocol CVE5 use a 58,592-byte constant buffer; rebuild the native DLL. Higher quality has a measurable workload cost that still needs benchmarking.
- Three-level 128×72 / 256×144 / 512×288 coarse-to-fine SAD tracking with subpixel refinement and forward/backward consistency. Every-frame mode defaults to exact sequence rational rate; fast mode samples a sequence-frame stride near 8 Hz. The decode bank is bounded to 512 frames and 20 seconds, so high-rate shots may need shorter passes. Source VFR is sampled onto the sequence CFR lattice; remapped/stabilized sources remain blocked.
- New managed checks cover geometry refinement, feather continuity, shutter sampling, exact NTSC clock, and synthetic large displacement. Windows build, D3D11 and generated-filter execution remain acceptance requirements.
