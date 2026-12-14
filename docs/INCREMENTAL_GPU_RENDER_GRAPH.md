# PR6 — Incremental GPU render graph

## Execution model

The typed managed render graph continues to determine eligibility and immutable
stage order. The native compositor retains GPU execution results without
introducing a new renderer, shader algorithm, frame wire layout, export path,
CI workflow or software fallback policy.

### Consecutive composition and effect reuse

- Composition checkpoints hold the accumulated image after a non-final active
  stage at the existing scratch precision. The deepest matching checkpoint
  becomes the starting point for the next frame; earlier source preparation
  and shader passes are skipped. Up to four checkpoints, sharing a 128 MiB
  conservative FP16 admission limit with scrub history. Final presentation
  is drawn directly to the existing three-slot shared output ring.
- Up to two independent non-adjustment ordered-effect results occupy at most
  64 MiB of BGRA8 textures. Ownership is exchanged with a scratch target;
  no additional GPU copy is necessary. The dependency key includes the
  preset, base colour grade, complete ordered descriptors, clock mode and
  admission checks, not placement, ordinary mask geometry, opacity, blend
  or transition uniforms used by subsequent composition. A mask/transform
  edit therefore reuses the effect raster while recomposing its output.
  Corner-pin and invalid mask admission remain conservative. Source pixels
  are still leased for original-image/mask blending.
- Composition keys compare the full evaluated ABI descriptor, active stage
  membership, source slot and source request time, not a rounded hash.
  Source identity, repeatable decoder state, precision and device lifetime
  constrain consecutive reuse. Static PNG requests need not have identical
  times when evaluated descriptors match.
- Temporal reconstruction is never skipped or cached as an independent effect.
  Unchanged composition prefixes strictly below the first temporal stage and
  unrelated non-temporal ordered stacks can still reuse their outputs.
  Mandatory temporal scratch headroom is included in cache admission.
- HDR preview can retain non-final linear FP16 prefixes; the final shader
  continues to encode PQ exactly as before. HDR historical scrub caching,
  independent ordered effects and native export cache admission remain disabled.
- Scratch lifetime is planned from the dirty suffix, not the full stage count.
  A reused prefix followed by one final draw needs no ping-pong target.
  At most two ordinary scratch targets cover a cold suffix even if all optional
  allocations fail. Actual scratch usage governs idle eviction after the fence.

### Paused multi-frame GPU scrub history

Interactive still/seek requests opt in on the single render worker. History
is disabled during normal playback and never adds copies to its render loop.

- A four-entry, 64 MiB LRU stores private GPU rasters: verified final BGRA
  frames and eligible non-final accumulated prefixes. Complete hits copy
  directly to a leased output slot, skipping decoder preparation, shader
  draws and scratch allocation. Partial hits execute only the remaining
  suffix. History writes use GPU copies while the source target remains
  available; the existing frame fence governs publication.
- Historical reuse requires known source identity and either a static PNG,
  adjustment layer or existing strict-clock video. Loose-clock decoder
  selection may depend on seek state, so it terminates the eligible prefix.
  Ordinary loose-clock footage retains consecutive reuse, not a speculative
  cross-seek cache. Temporal requests bypass history, but retain the
  consecutive unaffected-prefix optimization above.
- History keys use exact evaluated descriptors and active membership, with
  source request times for video. Final keys cover every stage. Partial
  keys cover only their dependencies. Source paths remain fixed for the
  native session except capability-gated PNG rebinds.
- Read targets and pending writes are protected against LRU eviction. An
  impossible allocation is rejected before evicting useful history, which
  preserves two BGRA 4K frames when a further FP16 prefix cannot fit.
  A historical hit never falsely authorizes a consecutive decoder reuse.
- Unknown memory budget, projected pressure, device recreation and paused
  resource trim release or bypass history. Changing back to audio-deadline
  playback releases its textures. Existing three shared output slots,
  keyed mutexes, scope snapshot and software fallback are unchanged.

### Live source rebinding

Stable uniquely identified SDR PNG stage bindings can change using the
optional native replacement export. The worker receives the immutable
source list associated with its evaluated descriptor array. It loads and
validates the replacement raster before replacing the old source, invalidating
all dependent current and historical composition checkpoints and that
stage's independent effect result. Earlier unrelated checkpoints remain
eligible. Generated titles still use the existing content-addressed Skia PNG
and WIC upload path. Stage count/order, clip/source generation, video paths,
clock, format and incompatible graph changes retain rebuild/fallback policy.
Older DLLs cannot admit live PNG replacement or new scrub history.

### Resource ownership and memory

Cache metadata becomes valid only after the existing GPU fence and successful
source/output mutex release. A busy decoder or failed frame invalidates
consecutive reuse; uncommitted history writes cannot be read. Device failure
retires the native graph. Optional allocation failure retains the ordinary
scratch rendering path; no private cache texture becomes an Avalonia output.

The maximum optional incremental texture budget remains **192 MiB per
compositor**: 128 MiB current prefixes during playback, or 64 MiB current
prefixes plus 64 MiB scrub history during paused requests, and 64 MiB
independent effects in either mode. Existing decoder, mask, scope, output
and temporal resources retain separate policies; actual device memory use
and budget checks govern admission. This is not a global VRAM guarantee.

## Observability and validation

The optional 72-byte `cv_composite_prefix_cache_stats` export remains unchanged.
The additional 40-byte `cv_composite_scrub_cache_stats` export reports
historical prefix/final hits, writes, evictions and resident bytes. Managed
bindings are optional and feed the existing renderer profiler. Main render
and native export wire ABI remain unchanged.

Regression coverage in the local graph contracts and GpuCompositeSmoke:

- Capability-gated PNG plan changes, ambiguous clip/source identity rejection.
- Real PNG and adjustment scenes, warm/cold byte comparison, upper/lower
  edits, transform/mask-only effect reuse and effect parameter invalidation.
- Stage activation, source rebind, stable output handle and paused trim.
- A/B/A historical final revisit, older-prefix reuse after an upper edit,
  invalidation after a PNG replacement, playback-mode history release.
- Optional exact CFR video fixture: temporal history bypass, nonconsecutive
  strict video revisit and subsequent exact miss parity, loose-clock
  exclusion, unaffected lower prefix across an upper temporal reconstruction.

The Windows smoke prints an explicit diagnostic when GPU memory admission
prevents optional cache reuse from being exercised. Collect GPU/driver
identity, pixel parity and actual counters on representative Intel/AMD/NVIDIA
hardware. HDR multi-layer warm/cold parity also requires hardware validation.
No Windows build, shader compile, managed test, native smoke or GPU performance
result is claimed in this Linux environment.

## Remaining qualification and scope

- Run the managed/native Windows build and local validation, shader
  compilation, smoke, fidelity matrix, device-loss and memory-pressure tests.
- Measure native 4K60 playback, cached scrub p95 <=33 ms, uncached scrub p95
  <=100 ms, eight-hour stability, zero audio underruns, and the separate
  10,000-clip timeline responsiveness target. These are acceptance targets,
  not measured results.
- This is bounded execution reuse for the existing linear native compositor,
  not arbitrary DAG scheduling, node compositing or OpenFX. Native export
  retains its established strict delivery path. Nonconsecutive loose-clock
  video, temporal/HDR history, unsupported effects and structural graph
  edits retain the safe existing render/rebuild paths.
