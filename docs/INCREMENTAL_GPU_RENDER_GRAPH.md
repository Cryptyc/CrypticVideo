# PR6 — Incremental GPU render graph

## Execution model

The typed managed render graph continues to determine eligibility and immutable
stage order. The native SDR compositor now retains intermediate execution results
across consecutive successful frames. No new render backend, shader algorithm,
wire-layout change, CI workflow or software fallback policy is introduced.

- Composition checkpoints hold the accumulated image after a non-final active
  stage, at the existing scratch precision. Up to four, distributed across the
  active chain, with a conservative 128 MiB FP16 admission limit. The deepest
  compatible checkpoint becomes the starting point for the next composition;
  its source preparation and shader passes are skipped. Final presentation is
  still written directly to the existing three-slot shared output ring.
- Up to two independent non-adjustment ordered-effect results occupy at most
  64 MiB of BGRA8 textures. Their ownership is swapped with an equivalent
  scratch target, rather than adding a copy. This allows a lower-layer edit to
  reuse an unchanged upper-layer effect stack. Source textures are still leased
  for original-image/mask blending. Adjustment layers are dependent on the
  accumulated image and cannot enter this independent cache.
- The complete evaluated ABI descriptor is compared byte-for-byte, not by a
  collision-prone hash. Active membership, ordered source slot, source request
  time, known source identity, repeatable decoder state, precision and device
  lifetime constrain reuse. Static PNG requests need not have identical times
  when the evaluated descriptor is identical. Video reuse is consecutive and
  conservative, not a general PTS-to-frame cache.
- Stable uniquely identified SDR PNG stage bindings can change using the
  optional native replacement export. The worker receives the same immutable
  source list as the evaluated descriptor array; it loads and validates the new
  WIC raster before replacing the old source. All composition checkpoints from
  that stage onward and its independent effect result are invalidated. Earlier
  checkpoints and unrelated effect results remain eligible. Generated title
  artwork uses the existing content-addressed PNG path. Stage count/order,
  clip/source generation, video paths, clock, format and incompatible plan
  changes retain the original rebuild/fallback policy. Older DLLs cannot admit
  live PNG replacement.
- Metadata becomes valid only after the existing GPU fence and successful
  source/output mutex release. A busy decoder or failed rendering attempt
  invalidates consecutive-frame reuse. Unknown memory budget, projected
  pressure, temporal effects, HDR and native export disable the optional
  caches. Paused-resource trimming releases both cache families. Required
  scratch and scope headroom is reserved before optional allocation; allocation
  failure retains normal scratch composition. Device recreation owns a new
  empty cache. Private checkpoint textures never enter the shared output pool.

The worst-case optional texture budget is 192 MiB per native compositor
(128 MiB prefix plus 64 MiB independent effects). Existing decoder, mask,
scope, output and temporal resources retain their own policies. Actual
resident bytes are reported by telemetry; this is not a global VRAM guarantee.

## Observability and validation

The optional `cv_composite_prefix_cache_stats` export reports successful
prefix frames, stages saved, writes, resident bytes and evictions, plus
independent-effect hits, writes, resident bytes and evictions. The managed
profiler binds it when available; the main render and export ABI remains 19.

The existing local RenderGraphContractTests exercise capability gating,
clip identity and source-generation rejection for PNG swaps. The native
GpuCompositeSmoke adds real PNG/adjustment scenes, cold/warm byte comparison,
upper and lower layer edits, independent ordered-stack reuse, stage
activation, raster replacement, output handle stability and paused trim.
An explicit diagnostic reports if DXGI admission prevented exercising the
optional caches. Run on Windows with the existing local validation scripts;
collect actual GPU/driver identity and cache counters, compare warm and
cold pixels, and repeat on representative Intel/AMD/NVIDIA hardware.

## Remaining qualification and scope

- Compile managed and native projects and run the Windows shader/graph/native
  smoke and rendering fidelity suites. These have not been executed here.
- Measure native 4K60 playback; cached scrub p95 <=33 ms; uncached scrub p95
  <=100 ms; large 10,000-clip timeline at 60 FPS; eight-hour stability and
  zero audio underruns. These are roadmap targets, not measured results.
- This is bounded execution reuse for the existing linear native compositor,
  not arbitrary DAG scheduling or a persistent multi-frame texture history.
  Temporal reconstruction, HDR/export, unsupported graphs and topology
  changes continue to use their existing execution paths. The independent
  effect key intentionally includes the entire descriptor; future profiling
  can establish narrower safe dependency keys for mask/transform-only changes.
  PNG artwork still uses CPU Skia rasterization and WIC upload, not a GPU
  text rasterizer. Node compositing and OpenFX remain deferred.
