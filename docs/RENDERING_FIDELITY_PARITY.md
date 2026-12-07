# Preview PR 3 — Rendering Fidelity and Parity Validation

## Purpose and scope

CrypticVideo previously had reproducible *performance* benchmarks and typed
graph contract checks but no direct image-quality comparison of its three
actual rendering paths. This PR adds an **explicit opt-in** pixel audit against
a frozen, original-media timeline snapshot:

1. **Export graph reference**: execute the production
   `TimelineRenderService.BuildFilterGraph` video graph through FFmpeg
   software decode, retain its SDR Rec.709 / YUV420p output conversion,
   and read the unencoded final frame as tightly packed BGRA8.
2. **Software preview**: execute `TimelinePreviewGraph.VideoFilter` in
   software, using the same exact input paths, time and 960×540 output.
3. **Native GPU**: build the same supported `GpuCompositePlan`, render its
   HLSL/D3D11VA result on an **independent, temporary compositor** and
   read back its real completed output through a bounded staging texture.

All comparisons are at **960×540 SDR Rec.709**. That is a common format for
the three backends; it is not a claim of 4K native scaling parity, HDR
signal fidelity, or decoded H.264/HEVC delivery parity. The export reference
is the **production video filter graph before lossy encoding**, avoiding
false GPU failures caused solely by codec compression. Audio and subtitle
deliverables are outside this pixel audit.

FFmpeg preview and export are run independently, not simply compared as
strings. The native comparison uses *actual pixel readback* rather than GPU
stage eligibility, command-count telemetry or a simulated image.

## Metrics and verdicts

For every sample (including fade midpoints where relevant), the report
contains RGB-only per-channel difference statistics:

| Metric | Meaning |
| --- | --- |
| MAE | Average absolute error over R, G and B channels (0–255) |
| RMSE | Root mean square RGB error |
| PSNR | Peak signal-to-noise ratio in dB; 100 dB means exact equality |
| P95 absolute channel error | 95th percentile absolute RGB difference |
| Maximum channel error | Largest absolute per-channel difference |
| Severe pixel percentage | Fraction of pixels whose worst RGB channel differs by more than 30 |
| Signed RGB biases | Detect systematic colour casts/brightness offsets |

Default **conservative** thresholds (provisional until Windows device
baselines exist):

- Preview vs export: MAE ≤ **3**, P95 ≤ **10**, severe ≤ **2%**.
- GPU vs export AND GPU vs preview: MAE ≤ **6**, P95 ≤ **20**,
  severe ≤ **5%**.

Every relevant comparison must pass on **every sampled frame** for the report
to say `Passed`. Native PTS, colour conversion and edge rasterisation can
differ slightly from FFmpeg; these thresholds are intentionally not
pixel-exact. They are **not a certification of the visual quality** or a
replacement for direct monitor/export inspection.

The JSON output contains timestamps/frame numbers, pass/fail, SHA-256
graph/media fingerprints, an actual FFmpeg executable SHA-256, hardware
availability and measured RGB errors.
**No source filesystem paths or source frames** are written into the report.
The fingerprints let you identify changes without embedding private media.

## Editor workflow

Open **GPU Rendering Diagnostics & Benchmarks**, then select
**Validate preview fidelity**. The editor pauses playback, freezes the source
snapshot, and compares up to five exact rational-timebase frames (including
nearby frames and nearby transition midpoints). Work is cancellable. The
benchmark and parity audit cannot run concurrently, and diagnostics window
closure cancels outstanding work.

Select **Export fidelity report (.json)…** for comparison across versions.
A failed or incomplete **attempted native GPU audit** disables GPU FX for
the exact project, sequence, edit revision and proxy generation, restoring the
existing FFmpeg preview. GPU FX cannot be reenabled for that unchanged edit
revision. Changing the edit or proxies makes that old rejection inapplicable;
a new parity run can verify the new graph. A missing DLL or unsupported native
graph produces an **inconclusive/unsupported** result, not a false pass or a
fabricated pixel mismatch. A software-only mismatch is reported even without
native support.

This is a **reactive, opt-in safety gate**, not a claim that every untested
frame is automatically checked. Running these expensive comparisons on every
playback frame would regress responsiveness; normal GPU-first playback and
its three-texture pool remain readback-free.

## Native diagnostic bridge (ABI 7)

The native `cv_composite_capture` function performs a single staging
`CopyResource` and row-pitch-aware CPU readback after a GPU completion fence.
It acquires the finished output with mutex key **1**, restores **0** even if
allocation or mapping fails, and frees its staging texture at the end of
the diagnostic call. The real-time Avalonia drawing surface never invokes
this path. A *separate compositor instance* is used so measurements cannot
steal live output slots.

The optional native `CrypticVideo.GpuDecode.dll` compositor ABI changes
from **6 to 7**. Rebuild the native module when reviewing this PR:

```powershell
dotnet build CrypticVideo.csproj -c Debug -p:BuildNativeGpuDecoder=true
dotnet run -c Debug --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj
```

The existing opt-in `CrypticVideo.GpuCompositeSmoke` also validates
render → BGRA readback → re-render and keyed mutex reuse.

## Repeatable eight-scene matrix

Use the existing Phase 0 media generator and run the new manual script:

```powershell
.\scripts\Test-RenderingFidelity.ps1 -GenerateMedia
```

It runs eight actual render scenarios using the same audit service and
produces one `parity-<scene>.json` per scenario:

1. Single-source neutral colour reference.
2. Transform and interpolated rotation keyframes.
3. Exposure, contrast and saturation colour grade.
4. Stacked exposure and saturation shaders.
5. Two-layer opacity/blend composition.
6. Wipe-left with entrance/exit fades.
7. Animated/tracked ellipse mask.
8. Spatial blur.

A nonpassing or unavailable native result fails this *requested, opt-in*
integration matrix, rather than silently claiming hardware fidelity. The
headless contract suite separately tests exact RGB metrics, sign/percentile
calculations, rational frame selection, JSON output and failure policy
without launching GPU/FFmpeg.

## Manual Windows acceptance

Verify an eligible SDR 16:9 timeline at a paused playhead. Run the audit with
GPU FX Off and On and compare graphs before and after supported effect edits,
undo/redo, transitions, masks, titles and stacked effects. Compare a no-op
baseline against a real effect. Verify that a failing sample reports the
affected frame, disables native output for the same revision, and correctly
returns to FFmpeg. Confirm edits/proxy revisions invalidate that rejection,
whereas simply clicking GPU FX On does not.

Test cancellation, close-while-validating, driver/device loss, unavailable
GPU module, 29.97/59.94 rate sampling, transparent-title masks, proxy
substitution and unsupported HDR/nested timelines. For HDR and complex
operations, native may be unavailable; software reference comparisons
remain available. Verify normal playback uses **zero** diagnostic GPU
readbacks.

## Limitations and future work

- This checks output of the **production export graph before encoding**.
  Full encoded MP4/MOV playback checks and HDR10 signal comparisons belong
  in subsequent delivery/colour QC work.
- It uses a bounded five-frame sample around the playhead; that does **not**
  prove every frame or effect state matches. Run at multiple representative
  timeline positions or use the eight-scene matrix.
- GPU colour conversion precision, monitor ICC/HDR calibration, native
  visual parity and live audio continuity must be assessed on actual Windows
  GPUs. No measured parity outcomes are claimed by this PR.
- The native bridge requires D3D11 feature-level 11 and shared output;
  an absent or unsupported native backend is reported transparently.
- The test reports are safe to export without raw frame data, but local
  FFmpeg tool logs or manual screenshots may still reveal media names.

No CI or build-check workflow is introduced. All tests are explicitly
invoked locally by the developer.
