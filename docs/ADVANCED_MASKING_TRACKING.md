# PR 5 — Advanced masking and tracking

## Implemented
- Polygon anchors carry independent animated cubic incoming/outgoing offsets and optional per-edge feather. Insert uses De Casteljau subdivision; Alt/Shift-drag an anchor or drag its handles.
- Ordered Add=max, Subtract=min(previous,1-coverage), Intersect=min; leading subtract starts from full coverage. Reorder with Move earlier/later. Clip-alpha and effect masks have independent groups.
- Polygon signed-distance feather is evaluated per segment before combining coverage and preserving incoming alpha. This intentionally changes legacy polygon feather appearance.
- Native D3D11 ABI 9: up to four masks per stage, 128 tessellated vertices per polygon, variable feather, inversion, ordered combinations and effect-only masking. The same managed plan feeds preview and native export. ABI 8 DLLs are rejected; rebuild with BuildNativeGpuDecoder=true. HDR/unsupported graphs retain existing fallbacks.
- Translation tracking rejects inconsistent and stale/cancelled results. Similarity tracking fits rotation/scale/translation. Planar perspective tracking uses up to 16 well-spaced patch trajectories, four-point consensus with outlier rejection and least-squares homography refinement. It bakes non-destructive polygon shape keys in either direction, retaining keys outside the analysed interval. It rejects degenerate geometry, projective poles and unsupported coordinates. Curve endpoint tangents use the projective Jacobian; the interior of a rational projected curve is approximated with a cubic.
- Crop retains the original contour tracking reference. Existing overlay attachment still consumes translation tracks, not projective corner-pin transforms.

## Validation / limitations
- Managed regression tests check bank ABI/packing and homography consensus, and the Windows compositor smoke fixture exercises the new mask groups. Actual Windows compilation, shader execution, real-footage tracking and native export parity are unverified.
- Feather-expanded contour bounds skip edge evaluation for outside pixels. Native per-pixel cost is bounded but complex curves/multiple masks need GPU benchmarks; large FFmpeg expressions also need stress tests.
- Tracking retains the existing 256x144, 8 samples/sec and 20 second pass limits. Perspective tracking is polygon-only and assumes a single textured planar surface. It stops on insufficient feature support; it does not perform AI segmentation or motion-blurred edge sampling.
