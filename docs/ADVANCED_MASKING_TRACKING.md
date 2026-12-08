# PR 5 — Advanced masking and tracking

- Animated cubic Bézier handles, per-edge feather, ordered add/subtract/intersect and inversion. Alt/Shift-drag anchors or drag handles.
- Three shutter samples of animated coverage per mask before combination. Shutter is 0–0.1 seconds; static masks skip extra samples.
- Native D3D11 ABI 10 supports four masks per stage, 128 tessellated vertices each, independent effects and visibility groups, variable feather and temporal sampling. Rebuild the native DLL. HDR/unsupported graph fallback remains.
- Translation, similarity and planar homography tracking, up to 16 features and bounded clip-local roto keys. Existing 256×144/8 Hz/20-second pass.
- Corner pin: create Planar quad (clockwise TL/TR/BR/BL), track it, choose higher overlapping overlay with Stretch fit and neutral affine transform, click Corner pin. Bakes removable transform into mask payload. Software preview/export inverse-sample with transparent outside pixels; GPU falls back. Keys hold beyond overlap; inverse coefficients interpolate.
- AI isolation: choose trusted local U²-Net-compatible ONNX model (float32 1×3×320×320 RGB, first output float32 1×1×320×320 foreground). No bundled weights or downloads. CPU inference on selected frame creates an editable dominant-component polygon with up to 16 anchors; use tracking to animate. Not dense alpha matting or frame-by-frame AI inference.

## Validation
Managed regression cases cover shutter timing, GPU packing, homography, corner pin and contour extraction. Actual Windows build, HLSL execution, ONNX inference and preview/export parity need testing. High-complexity temporal FFmpeg expressions need stress tests. Legacy polygon feather appearance intentionally differs from the previous blur.

## P1 review corrections
- Masks remain normalized to the fitted pre-affine source raster. The monitor and attachment tools map through Fit/Fill/Stretch and clip affine transforms. Tracking and subject isolation reject remapped or stabilized clips until their prepared source frames can be analysed.
- Analysis results require the same project, sequence, source object and on-disk revision, timing, fit and settings. Effects-mask colour uses independent coverage and preserves original alpha in SDR and HDR; adjustment groups multiply independently on both backends.
- A separate budget of 512 generated contour samples and 48 manual correction keys preserves manual edits during retracking. Error-prioritized decimation protects high-motion samples; balanced FFmpeg interpolation avoids a deeply nested time chain.
- Corner pins bake the tracked surface into canvas space (including source affine animation), store exact inverse coefficients and retain them across trims. Animated or off-canvas poses that cannot form a valid pin are rejected rather than silently clipped.
- Streaming preview writes its complex filter graph to a temporary script instead of the Windows command line, with process-exit and cancellation cleanup.
- New tests cover partial-alpha pixel preservation in 8/10-bit, disjoint adjustment mask groups, fitted raster geometry, stale requests, long tracking banks, pin trim/serialization. Windows build, D3D11 execution and actual ONNX inference remain required acceptance work.
- Native window planning retains the original mask-animation duration, so future contour/track keys do not invalidate a short seek or playback window. Motion attachment checks the target's total keyframe limit before editing.
