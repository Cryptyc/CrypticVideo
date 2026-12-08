# PR 5 — Advanced masking and tracking

## Implemented
- Polygon anchors now carry independent cubic incoming/outgoing offsets and optional per-edge feather. They interpolate in clip-local shape keys; insert uses De Casteljau subdivision.
- Edit tangent components in the inspector, drag existing handles, or Alt/Shift-drag an anchor to create incoming/outgoing handles.
- Masks apply in list order within each application (clip alpha or effects): Add=max, Subtract=min(previous,1-coverage), Intersect=min. A leading subtract starts from full coverage. Reorder masks with Move earlier/later.
- Polygon feather is now evaluated per segment before combining coverage and preserving incoming alpha. This intentionally changes legacy polygon feather appearance from post-combination box blur to a signed-distance smoothstep.
- Native GPU supports a single uniformly feathered clip mask with at most 16 tessellated vertices. Larger curves, variable feather and unsupported combinations explicitly fall back to FFmpeg.
- Translation tracking now rejects inconsistent forward/backward matches and stale/cancelled results. Optional polygon similarity tracking fits rotation/scale/translation from several textured patches and bakes the result into bounded shape keys, preserving keys outside the pass. It is not a perspective tracker; existing overlay attachment still consumes translation tracks.
- Crop preserves the original contour tracking reference.

## Outstanding / validation
- Planar affine and projective perspective tracking, motion-blurred edge sampling, general native multi-mask/variable-feather processing and AI subject isolation are not implemented here.
- Curves use eight subdivisions per curved edge; large animated curves can be expensive on the FFmpeg expression path. Windows command-size/graph serialization and GPU performance must be stress-tested.
- Run the existing PlaybackEffectsChecks project and Windows native compositor smoke tests; inspect SDR/HDR preview/export parity, tracking on real footage, undo/redo, project reload, and long animated contours. No CI workflow was added.
