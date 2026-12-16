# PR 13 — Advanced motion graphics

Choose a layered template in the motion browser. By default it inserts one
ordinary title clip containing an inert composition recipe. Select the optional
separate-track checkbox to expand into independent timeline clips instead.
The grouped inspector exposes shared typography, shapes, stagger, timing,
travel, exit duration and per-layer visibility, position, zoom, rotation and
opacity. Entrance presets: slide, fade, pop and spin. Exit presets: fade, slide,
shrink and none. Editing a grouped title changes all of its logical text units.
The existing clip-wide effects, masks, transforms, opacity, and undo transaction
remain authoritative. The composition is a source with its own clock: left
trims/splits use SourceIn; right extensions beyond the authored duration are
transparent. Template format v4 imports v1–v3.

The capture stage expands the grouped clip into a render-only child with a
transparent SDR RGBA canvas. The child uses cached PNG artwork and regular
keyframes; the parent is composited after its own effects. For HDR projects
the SDR graphic is converted by the existing RGB source colour pipeline
at the parent boundary. Software graph is the authoritative grouped path;
hardware graph paths must reject unsupported nested alpha compositions and
fall back. Existing independent PNG layers remain eligible for the native
compositor. No claim of new GPU vector/text rasterisation or native HDR parity.

Limits: 12 internal layers, 120 seconds authored duration, no layered captions.
Current text segmentation is grapheme-aware but complex shaping, kerning,
ligature and bidi parity is unqualified. Advanced per-layer masks, arbitrary
curve editing, native D3D graphics and full performance qualification remain outstanding.
The browser caches a small raster for each layer during animation and disposes
all images on template changes or close.
The software browser thumbnail is an approximation of frame rendering.

Windows validation: run PlaybackEffectsChecks; verify transparency over moving
video, save/load and undo, trim/split/extend, portrait, 29.97/59.94 fps, HDR PQ
and HLG, native rejection and fallback, and preview/export pixel parity.
Compilation and Windows hardware testing were not performed. No CI added.
