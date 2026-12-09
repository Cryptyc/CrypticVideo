# Preview PR 3 — Rendering fidelity and parity validation

## What this tests (and what it cannot certify)

The opt-in audit measures **actual decoded RGB pixels** from three independent
rendering paths at identical rational timeline frame indices:

1. **Complete export effects reference.** Use the real, **unsliced**
   `TimelineRenderService.BuildFilterGraph` production video graph. Append an
   output-only FFmpeg `select` filter to extract requested absolute frame
   indices. Replace *only the terminal YUV420p conversion* with BGRA8, so
   shader/effect parity is measured **before export colour-format loss**.
   The source inputs, clip positions, nested sequences, effects, transitions
   and original timebase remain those of the full export graph. The reference
   uses the actual exporter input builder, preserves sparse timestamps with
   passthrough output and never opens a preview proxy.
2. **Software preview.** Render the same original-media snapshot through the
   existing `TimelinePreviewGraph.Slice` and FFmpeg preview graph. This
   **intentionally includes** preview-specific rebasing and fade handling,
   allowing discrepancies against the full-export graph to be detected.
3. **Native GPU output.** For supported SDR sources, build the production
   `GpuCompositePlan`, render through an independent D3D11/HLSL compositor,
   and capture the *actual completed* BGRA8 pixels. A dedicated temporary
   staging resource, keyed-mutex ownership transfer and GPU fence are used
   only during the opt-in audit.

A **second, independent full-export reference pass** retains the terminal
`yuv420p` conversion before returning to BGRA8. The *pre-/post-conversion*
difference is recorded as **INFO**, not used for shader-fidelity rejection.
This separates chroma subsampling/colour-format changes from incorrect effects.

**The comparison scope is sampled 960×540 SDR Rec.709 BGRA8 effect parity.
A PASSED result is not certification of 4K scaling, HDR output, monitor
ICC calibration, Avalonia display presentation, final encoded MP4/MOV
delivery, audio or the complete timeline.** The report repeats this scope.

Why full export graphs matter: preview slicing rebases clip positions,
source seek times, keyframes and fades. Building both sides from the same
preview slice can conceal precisely the regressions this audit is meant to
find. Sampling the full production graph costs more CPU, especially at a
late playhead; two reference modes each have a cancelable, finite budget.
This expensive work runs **only on demand**, never in normal playback.

## Metrics and thresholds

Each sampled frame includes RGB-only mean absolute error (MAE), RMS error,
PSNR (100 dB sentinel for exact matches), P95 and maximum channel error,
severe-pixel percentage (largest channel difference greater than 30) and
signed R/G/B channel bias. Alpha is not currently included in verdicts.

| Comparison | MAE | P95 | Severe | Drives GPU rejection? |
| --- | ---: | ---: | ---: | --- |
| Software preview vs complete export effects | ≤3 | ≤10 | ≤2% | No |
| Native GPU vs complete export effects | ≤6 | ≤20 | ≤5% | **Yes**, if actual pixels differ |
| GPU vs software preview | ≤6 | ≤20 | ≤5% | No — diagnostic |
| Export YUV420p vs unquantised effects | measured | measured | measured | No — informational |

These are **provisional, hardware-unvalidated thresholds**, not exact
visual-equivalence standards. They need calibration using representative
Windows GPUs and real editing footage. PSNR and raw channel errors do not
measure all perceived-image differences.

### Independent outcome and fallback policy

The results keep distinct outcomes rather than hiding one failure behind
another:

- **Passed:** all sampled software and native frames matched the complete
  unquantised export effects reference within their thresholds.
- **SoftwareMismatch:** software-preview differences detected; native GPU
  stays enabled if its pixels match the export reference.
- **NativeMismatch:** at least one actual native frame differs from the
  unquantised export reference. The editor blocks GPU FX for the current
  project/sequence/edit revision/proxy generation, and restores FFmpeg.
- **MultipleMismatches:** software and native outputs both differ from the
  complete export reference; both failures are visible.
- **NativeUnavailable:** unsupported graph, missing/outdated DLL, driver or
  compositor initialization failure. This is **not** a failed pixel test,
  and does not blacklist GPU FX.
- **NativeCaptureFailed:** the diagnostic was started but did not capture all
  native frames. This is **inconclusive**, does not establish that the GPU
  effects are visually wrong and does not blacklist GPU FX.

Only **measured native versus full-export RGB failure** drives the visual
fidelity fallback. A software-only mismatch, unsupported GPU initialization,
partial readback or legitimate YUV420p conversion difference cannot disable
a matching native renderer.

A passed native rerun clears the previous revision's rejection even if a
software preview problem remains. The blacklist remains scoped to the exact
project/sequence/revision/proxy generation; a changed edit or proxy set
requires its own comparison.

## Reproducibility and source changes

Each report contains SHA-256 hashes of the **complete production export video
filter graph**, the sampled delivery-conversion graph, the FFmpeg executable
and the **full contents of every unique leaf-media input**. File paths and
source image pixels are not exported.

Content SHA-256 is streamed asynchronously with cancellation. A bounded
128-entry cache uses path, file length and modification time to avoid
unnecessary initial rescans. Crucially, after the audit completes, the editor
**force-rehashes** each original source before applying any fallback or
clearing a previous rejection, even when its size and timestamp are unchanged.
If media changes or the project/revision/proxy selection changes during the
audit, the results remain reviewable but no fallback is applied.

This verifies contents before and after the measurement, rather than
capturing an atomic filesystem snapshot. Modifying files concurrently with
FFmpeg is unsupported and can make the audit fail; cancellation is available.

## How to run

Open **Rendering Diagnostics, Benchmarks & Fidelity** and choose
**Validate preview fidelity** at the desired playhead position. The
validation samples up to five exact frames near the playhead (with
transition/fade midpoints where relevant). Use
**Export fidelity report (.json)…** to retain per-frame measurements,
hashes, availability errors and the explicitly limited scope.

To build the optional native module (ABI **7**) on Windows:

```powershell
dotnet build CrypticVideo.csproj -c Debug -p:BuildNativeGpuDecoder=true
dotnet run -c Debug --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj
```

For the eight-scene on-demand integration matrix:

```powershell
.\scripts\Test-RenderingFidelity.ps1 -GenerateMedia
```

The PowerShell runner builds the headless project locally, stages the full
`gpu-native` shared-runtime folder into its output directory (project
references do not copy the native sidecar by default), and supplies the
selected FFmpeg executable. If the native module is missing, it fails before
reporting any false parity success.

The manual matrix uses existing Phase 0 generated 1080p footage and tests:
plain source, animated transforms, basic colour grade, stacked effects,
two-layer opacity, wipe/fade, tracked ellipse mask and spatial blur.
A missing/inconclusive native backend is **not counted as a parity pass** in
this opt-in integration matrix; each scene writes a JSON report.

The native `CrypticVideo.GpuCompositeSmoke` test additionally generates
a four-quadrant, known-pixel PNG through Windows Imaging Component, renders it
with neutral shader parameters and validates corner-centre BGRA values,
vertical orientation and channel order. It checks two consecutive readbacks,
output-slot reuse and retry following an intentionally undersized buffer.
The optional native smoke executable links WIC and COM.

## GPU resource safety

`cv_composite_capture` creates a bounded staging texture **per audited
frame**, copies the completed output, waits for the D3D11 fence, and reads
rows accounting for texture row pitch. It acquires the shared output
mutex with key 1 and restores key 0 even on mapping or staging failures.
Production GPU-first preview never invokes this function, changes no audio
clock, and continues to use its existing bounded three-slot GPU pool.

The independent diagnostic renderer means validation cannot consume live
Avalonia slots. Native ABI 6 must be rebuilt to ABI 7 before testing.
Unknown native initialization and capture errors are shown as availability
or inconclusive failures, never fabricated pixel differences.

## Further validation needed

This PR does not claim a successful Windows build or a passing GPU-device
fidelity matrix: those require a Windows machine with the optional FFmpeg
shared decoder, C++ toolchain and compatible D3D11 GPU.

Test 29.97/59.94 fps and long timelines; effects near cut and fade boundaries;
transparent PNG titles; masks; stacked transforms; GPU loss; DLL absence;
cancel/close during full-graph rendering; externally modified media; unusual
aspect ratios; HDR/nested graphs (software-only where native unsupported);
and same-revision fallback / later successful revalidation.

Full encoded-delivery QC, high-resolution monitor parity, alpha fidelity,
HDR transfer validation and perceptual alignment should be separate
future work. Do not interpret an INFO export-format difference as a native
rendering failure.

No CI workflows or automatic build-check actions are added.
