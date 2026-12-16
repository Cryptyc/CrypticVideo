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
GPU admission is cooperative, not a hard VRAM cap or isolated process watchdog.

## Qualification still required
Run PlaybackEffectsChecks and actual Windows CPU/DirectML inference and preview/export
parity tests. Native GPU dense-mask compositing and fully GPU-resident alpha warping remain
unimplemented (software fallback). Interactive prompts/identity tracking, high-resolution
matting, arbitrary-length analysis and confidence overlays remain future work.
