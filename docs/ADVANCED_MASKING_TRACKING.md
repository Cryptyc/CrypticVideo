# PR 5 — Advanced masking and tracking

- Animated cubic Bézier handles, per-edge feather, ordered add/subtract/intersect and inversion. Alt/Shift-drag anchors or drag handles.
- Three shutter samples of animated coverage per mask before combination. Shutter is 0–0.1 seconds; static masks skip extra samples.
- Native D3D11 ABI 10 supports four masks per stage, 128 tessellated vertices each, independent effects and visibility groups, variable feather and temporal sampling. Rebuild the native DLL. HDR/unsupported graph fallback remains.
- Translation, similarity and planar homography tracking, up to 16 features and bounded clip-local roto keys. Existing 256×144/8 Hz/20-second pass.
- Corner pin: create Planar quad (clockwise TL/TR/BR/BL), track it, choose higher overlapping overlay with Stretch fit and neutral affine transform, click Corner pin. Bakes removable transform into mask payload. Software preview/export inverse-sample with transparent outside pixels; GPU falls back. Keys hold beyond overlap; inverse coefficients interpolate.
- AI isolation: choose trusted local U²-Net-compatible ONNX model (float32 1×3×320×320 RGB, first output float32 1×1×320×320 foreground). No bundled weights or downloads. CPU inference on selected frame creates an editable dominant-component polygon with up to 16 anchors; use tracking to animate. Not dense alpha matting or frame-by-frame AI inference.

## Validation
Managed regression cases cover shutter timing, GPU packing, homography, corner pin and contour extraction. Actual Windows build, HLSL execution, ONNX inference and preview/export parity need testing. High-complexity temporal FFmpeg expressions need stress tests. Legacy polygon feather appearance intentionally differs from the previous blur.
