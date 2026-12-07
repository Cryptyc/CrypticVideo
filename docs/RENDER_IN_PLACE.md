# PR 1 — Render in Place / non-destructive pre-render

Use **Workflow → Render in Place / Timeline Range**. Selecting one or more clips seeds the
time span, including a selected nested clip or adjustment layer. With no selection enter a
timeline range. A range renders the entire visible stack, not isolated objects, so track order,
adjustment layers and transitions remain intact. The original timeline and undo stack are never
rewritten. Export and audio continue to use the live graph.

Choose lossless 540p, 1080p or 2160p SDR BGRA FFV1 and optional context handles (timeline frames,
not source-media extension). Requests expand to existing 180-frame cache tiles. A request is
bounded to 32 tiles, up to eight independent non-overlapping regions (64 tiles total) per sequence. Software playback and scrubbing
use separately composed 960×540 tiles matching the active viewer, including editing proxies.
HD/4K requests also generate original-media inspection tiles at the selected resolution.
Exact-size static paused previews can reuse an inspection tile; time-varying effects,
masks, transitions and remaps retain direct single-frame rendering.
Explicit renders always use canonical timeline effects; temporary viewer bypass prevents substitution without cancelling the render. Native GPU display is stopped when starting a
request; re-enabling native GPU playback bypasses the software cache.

The existing single worker prioritizes explicit tiles, yields to foreground pressure, and cancels
obsolete work. Manual fingerprints include graph, frame span, output dimensions and original
input path/seek/size/timestamp. Source metadata is rechecked at publication. A completed tile
must report the expected output frame count. Unfinished or obsolete files never become playable.
Edits replan the request and old fingerprints are never selected for changed content. Cache
limits and free disk space still apply. High-resolution FFV1 can be large; failed tiles fall back
to live rendering. Use **Pre-render Status**, the viewer cache button or the existing timeline cache
state strip to inspect completion. **Restore Original / Cancel Pre-render** disables explicit substitution, cancels
queued work, clears still caches and returns to the normal preview path. Files remain
disposable cache data, not project media; Clear preview render cache removes them.
Project files preserve region definitions (never cache paths). Switching sequences or disabling the cache withdraws runtime ownership; returning or enabling the cache restores validated requests. Clearing cache files regenerates saved regions.

## Scope and limitations

This is a cache-backed, video-only render-in-place workflow, not a flattened replacement clip,
alpha-preserving intermediate or persistent project asset. Transparency is composited over the
normal viewer canvas; transparent intermediate files, source-media handles beyond existing edits,
mixed-audio baking, persistent per-clip render associations (time-range requests are persisted) and native GPU consumption are not
implemented. The original HDR media and export colour settings are not changed. SDR pre-render
is not a mastering format. Explicit tiles include full SHA-256 content identity of the decoded inputs, validated in bounded background planning batches and before/after each render. While paused, a two-second scheduler advances pending batches and periodically revalidates content (30-second minimum age). An already-displayed frame is not continuously rehashed; changes during active playback are detected on subsequent planning passes. Ordinary automatic cache identity remains metadata-based.

## Windows validation

- Select one clip, overlapping clips, a nested sequence and an adjustment layer; request each
  at 540p/1080p/4K. Check pending/ready status, cache indicator and software playback.
- Seek across tile boundaries at 29.97/59.94 FPS; compare frames before and after restore.
- Edit a keyframe, transition, mask, nested effect or colour grade while rendering. Check
  old frames are not reused and new tiles are regenerated.
- Enable proxies; verify playback tiles match the live viewer and inspection tiles use original inputs. Toggle viewer effect bypass.
- Cancel while FFmpeg is running; switch projects/sequences, disable cache, clear cache,
  reduce disk budget and simulate an offline source. Verify no stale active range or crash.
- Verify HD/4K requests produce independent 960×540 playback tiles; check export/audio
  and high-quality paused frames remain unchanged.
- Verify project save/load, undo/redo and linked audio are unaffected. No CI changes.

The headless PlaybackEffectsChecks includes range, handle, limit and reset checks.
The existing opt-in real FFmpeg worker integration also checks explicit tile identity,
stale graph rejection, restore, separate HD/playback resolution and immediate corruption quarantine.


## P1 hardening
Playback uses a separate 540p graph-equivalent tile (including active proxies), never a downscaled 4K composite. HD/4K original-media tiles are additional inspection artifacts; time-varying graphs conservatively use direct paused rendering pending pixel-parity validation. Software effect animation retains original endpoint values and exact clip-local time offset across slices. Cancelled planners cannot mutate a newer request; failed capture/planning and budget eviction are reported. Cache corruption is quarantined immediately and missing planned tiles are requeued. Foreground descriptor memoization is scoped to immutable snapshots and rechecks source metadata. Cache disable, clear and restore invalidate still decoders/bitmaps. Existing metadata-identical source replacement limitation remains.

## P2 review hardening
GPU handover excludes other renderer starts/resets, stops the D3D11 diagnostic surface and validates ownership after awaits. Explicit rendering uses canonical timeline effects even while viewer bypass is enabled. Strong source fingerprints reuse the rendering-fidelity service and are never computed in foreground lookup. Up to four manual tiles are planned per normal pass; high memory pressure defers new explicit graphs and manual rendering. Separate moving averages are maintained for ordinary, 540p, HD and 4K jobs. Added source-identity, bypass, memory-pressure and timing-isolation regressions. Storage estimation and alternative codecs remain separate scope.

The opt-in worker integration also compares decoded 540p playback and HD/4K inspection against the live software renderer using the existing rendering-fidelity thresholds, including a 4K blur fixture. A deterministic headless test checks incremental planning with the worker suspended. These tests are provided for local execution; actual Windows GPU switching, budget exhaustion and pixel parity still require local validation.

## Multiple regions and management
Use the clip context menu or Workflow → Render in Place, then Workflow → Manage Pre-render Regions to see each region's resolution, progress, rendering/failure counts and diagnostics. Retry or restore regions individually; Restore All removes every request in the active sequence. Exact frame bounds replace/retry an existing region; otherwise overlaps at 180-frame tile granularity are rejected. Each request is limited to 32 tiles, eight requests and 64 distinct tiles per sequence. Optional project JSON stores only validated frame ranges and quality; changing sequence frame rate removes incompatible regions. Cache files are always disposable and revalidated. No new CI/build checks.

The headless tests include independent range ownership, overlap validation and project-file round-trip coverage. The manager updates progress in place rather than rebuilding buttons every polling interval. Region bounds are normalized on project edits and save/load.
