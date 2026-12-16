# PR 15 — AI segmentation and masking

Choose a trusted local U²-Net-compatible ONNX model in Masks & Motion Tracking.
Single-frame isolation creates editable contours. AI polygon roto generates shape keys;
AI soft alpha matte stores compressed probability planes (including empty frames and
changing topology), uses existing timed software mask rendering and supports invert
and normal mask combination. Analysis is bounded to 120 seconds and 160 samples;
dense embedded data is bounded to 4 MiB per mask. Split longer or unusually complex shots.
Dense probability masks are not a dedicated high-resolution hair-matting network.

Dense bank v2 stores confidence-gated bidirectional block-motion fields (optional native GPU seeds validated by CPU RGB matching) between
sampled source images. Software rendering warps both endpoint alpha planes once per
output frame; unreliable regions and scene cuts use the nearest anchor. Legacy v1
banks retain linear interpolation. Derived dense analysis results are cached using
the shared persistent cache quota, source revision, timing and verified model hash.

Optional Windows GPU inference: dotnet build -p:EnableSubjectDirectML=true.
DirectML is admitted only when the shared GPU scheduler grants exclusive tracking
ownership; CPU otherwise. GPU sessions are disposed before releasing admission;
preemption or runtime provider failure restarts the pure batch on CPU. Model
validation is CPU-only. CRYPTICVIDEO_SUBJECT_CPU=1 disables GPU selection.
DirectML inference now runs in a bounded child process with parent GPU admission, startup/frame deadlines, confirmed exit and CPU retry. VRAM is not hard capped.

## Qualification still required
Run PlaybackEffectsChecks and actual Windows CPU/DirectML inference and preview/export
parity tests. Fully GPU-resident alpha warping remains unimplemented. Interactive prompts/identity tracking, high-resolution
matting, arbitrary-length analysis and confidence overlays remain future work.

## Native dense-alpha compositing
The optional native DLL now exports cv_composite_render_dense (additive ABI 31).
Rebuild it with -p:BuildNativeGpuDecoder=true. The existing preview/delivery worker
samples the embedded matte at the original clip clock, expands to R16_UNORM, and
uploads a bounded array of up to 48 planes (9.375 MiB maximum texture storage).
The native shader applies visibility, effects coverage, inversion and ordered mask
combination using the same mask group logic. The source-space delivery pass handles
HDR on the unified delivery backend. Legacy HDR and unsupported native graphs retain
software fallback. Dense-containing stages are stamped per submission to prevent stale
prefix/scrub results; dense geometry bypasses the analytic mask raster cache. The array
is reused while active and released during idle trim. CPU temporal alpha reconstruction
is intentionally unchanged. Native GPU warping and actual Windows pixel qualification
remain outstanding. Managed and native smoke contracts were added but not executed here.

Source-bound dense mattes reject incompatible timeline transactions (slip, extension, retime, stabilization); replacement removes old dense analysis. Native export witnesses include every matte anchor and midpoint or fall back when the parity budget is exceeded.

Legacy masks are migrated on project repair only when the retained range plausibly fits the saved samples; historical source identity cannot be reconstructed. Reanalyse if footage had already changed. Inference consumes one prediction at a time with a fresh result builder on retry. Export transports bounded packed alpha planes to the isolated worker and selects significant matte witnesses plus representative intervals within the existing budget.

New source-bound banks persist the exact rational analysis rate; source admission verifies zero-based sample timestamps, the frame lattice and last-frame coverage. Old draft projects without a rate are conservatively upgraded using a compatible supported rate. Still images require one alpha plane. Failed worker termination transfers process and GPU ownership to the shared reaper and blocks subject inference until retirement; native GPU quarantine remains in effect.

Optical-flow and DirectML workers now share bounded ownership retirement: a failed stop transfers the child and its GPU lease to the reaper, quarantines native work, and never disposes process handles before confirmed exit. A deterministic regression contract exercises both deferred and healthy retirement.
