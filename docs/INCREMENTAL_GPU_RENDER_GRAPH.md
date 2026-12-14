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
- Historical reuse requires a fresh known source identity and a static PNG,
  adjustment layer or canonical seek result from a seekable video with known
  stream origin/timebase and a real decoded PTS. Ordinary paused video now
  seeks and flushes from the same request on each miss, using the existing
  viewer selection tolerance; clock-sensitive effects retain strict selection.
  This avoids treating a cursor-dependent playback selection as a historical
  result. Requests without a certified PTS may render but cannot publish
  that video dependency into history. Normal playback retains its original
  decoder selection path; the first decode after canonical seeking resets
  the cursor. Temporal requests bypass history.
- History keys compare exact evaluated descriptors, active membership and
  request times, and retain the actual raw stream PTS of each video dependency.
  The fixed seek/selection policy and immutable source identity define
  equivalence, not a global assumption that frame-rate metadata proves CFR.
  Final keys cover every stage; partial keys cover only their dependencies.
  Source paths remain fixed except capability-gated PNG rebinds.
- A cache miss now entails a cold seek for supported ordinary paused video.
  Its latency, especially on long-GOP sources, must be measured separately
  from cache-hit latency. Formats lacking usable seek/timestamp metadata
  cannot safely publish historical video results.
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

### Source identity and asynchronous validation

Initial load, reopen and explicit rebind perform synchronous identity checks.
Ordinary frame planning samples the shared identity state once per active
source path/identity. A bounded process-wide thread-pool probe refreshes
metadata after 200 ms; at 500 ms without fresh verification, optional
reuse is disabled for that source. At most 16 probes may be outstanding.
Callbacks own only immutable path/identity state, not the compositor, and
pin the native module until completion. A detected mismatch retires the
graph so the existing fallback can rebuild it. A stalled metadata probe
does not block the render worker or its teardown.

This is a bounded polling lease, not instantaneous filesystem notification
or exclusive source locking. External edits can briefly precede detection;
an expired lease cannot authorize reuse, but normal decoding may still
operate on the existing opened source until a mismatch is observed.
Unsupported file identities opt out of caching. Existing project/media
generation and explicit rebind invalidation remain in force.

### Resource ownership and memory

Cache metadata becomes valid only after the existing GPU fence and successful
source/output mutex release. A busy decoder or failed frame invalidates
consecutive reuse; uncommitted history writes cannot be read. Device failure
retires the native graph. Optional allocation failure retains the ordinary
scratch rendering path; no private cache texture becomes an Avalonia output.
Before choosing cache pointers, missing active sources trigger eviction of
optional textures and are reopened. The budget is sampled again, mandatory
ordered scratch is allocated before new optional writes, and temporal and
composition scratch are included in admission headroom. A classified
allocation/budget failure may retry once without optional incremental
caches, only after submitted GPU work is fenced and all keys are released.
The retry excludes export, device loss and unknown GPU completion. Texture
creation is transactional so partially created views cannot survive a retry.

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
- Exact CFR video fixture: temporal history bypass, nonconsecutive
  strict and ordinary video revisits, canonical uncached pixel parity,
  unaffected lower prefix across an upper temporal reconstruction.
- External same-path replacement detected by the asynchronous identity probe.
- Explicit optional-cache denial verifies rendering parity independently of
  cache admission. It simulates denied cache allocation, not actual driver OOM.

The native smoke defaults to required-cache qualification: missing expected
writes or hits fail. Set `CV_GPU_CACHE_TEST_MODE=optional` only for
parity-only diagnostics on low-memory hardware. The full Windows integration
script explicitly requests required mode and supplies the exact video fixture.
The optional mode does not constitute cache qualification. Collect GPU/driver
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
  retains its established strict delivery path. Uncertifiable video
  timestamps/seeks, temporal/HDR history, unsupported effects and structural
  graph edits retain the safe existing render/rebuild paths.
