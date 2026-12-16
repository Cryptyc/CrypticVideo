# PR 13 — Advanced motion graphics

Grouped templates insert one ordinary title clip by default, or can expand to
separate timeline clips. Shared typography, shapes, stagger, easing and entrance/
exit presets are editable. Layer overrides include visibility, opacity,
position, zoom, rotation, blend mode, normalized source-space rectangle/ellipse
masks (including inversion) and up to 128 normalized transform keyframes per
layer. The layer curve dialog uses the existing value/velocity Bézier graph.
Custom lanes replace preset lanes; clear custom curves to restore the preset.
The inspector contains a scrubbable composition preview and opens a dedicated
visual editor with layer selection, source-clock scrubbing and on-canvas dragging.
All canvas edits are private until Apply; cancel leaves the original unchanged. Template package v5
imports v1–v4. A grouped clip can be trimmed/split through its source clock,
and normal clip-level effects/masks remain outside the internal composition.
The browser caches low-resolution layer artwork.

Generated composition text uses HarfBuzz full-line shaping before splitting
glyph clusters into editable word/grapheme layers. A ligature is assigned to
its first logical grapheme; it is not torn apart. This improves joining and
kerning for single-script runs. Full mixed-direction Unicode bidi, font fallback
and precise cross-platform typography qualification are not complete.

Rendering: the authoritative child is a transparent SDR software graph.
The existing RGB colour pipeline converts its result into the parent working
space for HDR. Per-layer blends account for backdrop coverage. The Skia
thumbnail is approximate; subtract currently previews as normal.
The experimental native route (set
CRYPTICVIDEO_EXPERIMENTAL_NATIVE_MOTION_COMPOSITION=1 in addition to the
existing GPU controls) flattens only full-duration neutral SDR groups with
normal internal blending into at most twelve ordered native stages. Existing
native export parity checks still compare the original software reference.
Group effects, masks on the parent, trim windows, non-normal internal blends
and multi-layer HDR reject flattening. Single-layer neutral HDR groups may
enter native delivery under the existing HDR opt-in and reference parity gate. The optional Direct2D vector rasterizer (CRYPTICVIDEO_EXPERIMENTAL_NATIVE_VECTOR_RASTER=1)
consumes bounded, CRC-checked vector paths embedded in generated PNGs. Shape,
panel and shaped-glyph paths, outlines and GPU Gaussian shadow blur render
into same-device D3D11 textures; GPU unpremultiplication produces the straight
alpha source expected by the compositor. Masked and bitmap-only artwork uses
the original PNG upload, as does any unsupported driver or recipe. No claim
of hardware qualification yet. Isolated non-neutral native alpha groups remain open.

Validation: run PlaybackEffectsChecks on Windows (no CI added). Use
`--motion-graphics-smoke <ffmpeg.exe> [--native]` for real software SDR/PQ/HLG
pixels and opt-in required native vector parity plus measured wall times.
Also check the complete
application build and native hardware, measure actual GPU/software parity and
performance, test preview/export, transparent composites, portrait, trim/split,
undo, custom curves and masks, import/reopen, SDR/HDR PQ/HLG. No CI added.
A standalone FFmpeg filter smoke exercised the transparent blend arithmetic;
application compilation and Windows hardware tests were not run here.
