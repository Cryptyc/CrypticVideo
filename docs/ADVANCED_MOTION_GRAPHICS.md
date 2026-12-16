# PR 13 — Advanced motion graphics

Grouped templates insert one ordinary title clip or optionally expand to separate
timeline clips. Shared typography, shape layers, stagger, entrance/exit presets,
easing, independent transforms, opacity, visibility and blend modes are editable.
The dedicated canvas supports scrub and private draft positioning; Apply commits
one timeline transaction. The layer curve dialog supports up to 128 normalized
transform keys, including Bézier controls and velocity. Template package v6
imports v1–v5.

Layer masks use normalized source coordinates. Rectangles and ellipses support
inversion, feather and up to 48 ordered animated centre points (normalized layer
time). Normal-sized masks use the shared clip-mask raster/coverage engine,
including native mask admission, and preserve unmasked vector artwork. Very
small legacy hard masks retain the old raster representation. Independent
track expansion preserves mask keys in clip-local seconds.

Typography: Windows Uniscribe resolves paragraph-level script and directional
runs, the system font manager chooses fallback faces by grapheme, and HarfBuzz
shapes visual runs while retaining original UTF-16 cluster indices. Line
wrapping preserves paragraph direction. Ligatures remain intact and belong to
the first logical grapheme of their cluster. Missing glyphs and bitmap-only
outlines remain subject to available system fonts; cross-font and complex
Unicode conformance is not yet qualified on Windows.

The browser caches small artwork rasters and applies the production mask
coverage formula. Its 8-bit channel blend formulas support every clip blend
mode, including subtract and addition, with backdrop-alpha correction. This
removes the mode substitutions; antialiasing, resampling, transform order and
full-resolution pixel equivalence still require qualification.

## Experimental native paths

- CRYPTICVIDEO_EXPERIMENTAL_NATIVE_VECTOR_RASTER=1: Direct2D renders bounded,
  CRC-checked embedded PNG vector/glyph outline recipes and shadows into D3D11
  textures. GPU unpremultiplication supplies straight alpha. PNG pixels are
  still produced for the software reference, and bitmap-only or unsupported
  recipes use the original WIC upload.
- CRYPTICVIDEO_EXPERIMENTAL_NATIVE_MOTION_COMPOSITION=1: neutral full-duration
  groups can flatten to ordered native stages; full native delivery retains
  the existing reference parity gate.
- CRYPTICVIDEO_EXPERIMENTAL_NATIVE_ISOLATED_MOTION=1: eligible groups render
  independently on a multi-layer transparent native SDR target, to a private
  lossless RGBA intermediate. Full-resolution sampled colour and exact alpha
  validation against the original software graph must pass before replacing
  a child source. The unchanged parent graph applies its group effects/masks,
  source offset and final Rec.709-to-PQ/HLG conversion. This supports a
  hybrid multi-layer HDR delivery/prepared-preview route without blending
  individual graphics in a different transfer. No full live GPU-resident
  nested group or native-only HDR group pipeline is claimed.

Isolated staging is bounded to 16:9 960/1920/3840 output, 120 seconds per
child, 12 native stages, 8 attempted groups and 1 GiB retained intermediates.
Unsupported canvases, plans, parity failures and missing drivers use the
unchanged software graph. Files live only for the consumer's render and are
removed on completion/cancel. All native paths remain opt-in.

## Validation

Run the complete managed build and native C++ build on Windows, then
PlaybackEffectsChecks. The --motion-graphics-smoke <ffmpeg.exe> [--native]
mode exercises software SDR/PQ/HLG pixels, slice clocks, vector admission,
and native pixel comparisons. Native mode requires successful isolated staging,
checks parent SDR/PQ/HLG output and temporary-file cleanup, and fails if native
staging falls back. Verify rejected fallback cases, UI undo/redo, project/template reopen, mixed RTL/LTR and font
fallback, masks, portrait, and performance before enabling native defaults.

A Linux standalone FFmpeg gray-plane test compared the twelve non-normal
blend channel formulas over all 65,536 input pairs per mode with zero
mismatches. This validates the channel math only, not complete editor output.
Windows compilation, full regression tests and GPU qualification were not run.
No CI/workflow changes.
