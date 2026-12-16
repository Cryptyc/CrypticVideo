# PR 15 — AI segmentation and masking (first implementation)

Select an unlocked source video clip with a free mask slot and no time remap or stabilization.
Choose a trusted, self-contained U²-Net-compatible ONNX model using the existing model picker.
Choose **AI roto whole clip (up to 20 s)** in Masks & Motion Tracking. The analysis creates one
undoable clip-alpha mask, revealing the subject over lower tracks. Existing single-frame isolation
and manual mask editing remain available. Split longer clips before analysing.

The pass samples the sequence timestamp lattice at approximately 8 Hz (at most 160 RGB frames,
including the last frame), decodes before acquiring the inference lease, and validates model identity
once for the exclusive batch. Each sample uses fresh inference. Ring matching, cyclic anchor
correspondence, subpixel stabilization and prediction-derived per-edge feather produce ordinary
editable polygon shape keys; they reuse existing save/load, trimming and preview/export paths.
The complete pass fails without modifying the clip when topology changes, correspondence is lost,
coverage cannot be represented or decoding/inference is cancelled.

Optional Windows GPU build: `dotnet build -p:EnableSubjectDirectML=true`. It uses the same pinned
ONNX Runtime version via DirectML, sequential execution, adapter 0 and no memory patterns. CPU is
the default build; session initialization can fall back to CPU. Set `CRYPTICVIDEO_SUBJECT_CPU=1`
before launching to bypass GPU provider selection. CPU and GPU inference still return host tensors.
GPU memory is not independently hard capped; a runtime GPU failure aborts the pass.

## Qualification and remaining scope
Run the existing PlaybackEffectsChecks console suite for synthetic translation, manual correction,
topology and cancellation checks. Windows build, real model inference, DirectML and render parity
are not yet qualified. True dense alpha/hair matting, optical-flow propagation between AI samples,
topology-changing shots, long-shot continuation, subject selection/identity and dedicated GPU
memory admission remain outstanding. Per-edge feather is an approximation, not a dense matte.
