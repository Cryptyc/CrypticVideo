# GPU-native renderer — Phase 0: instrumentation baseline

This phase instruments the **existing** CrypticVideo C#/Avalonia + FFmpeg
renderer. It does **not** introduce a D3D11 compositor, change the project
file format, alter preview frame scheduling or enable a new GPU backend.

## Open and capture live measurements

Choose **Options → GPU Rendering Diagnostics & Benchmarks…**. The profiler
starts only while the diagnostics window is open. Play or seek the timeline,
then inspect:

| Metric | Meaning |
| --- | --- |
| Playback lateness | Wall-clock presentation lateness relative to the audio device's master clock. Existing dropped-frame counters remain in the viewer. |
| Preview graph build | CPU-side FFmpeg filter-string construction. |
| FFmpeg video/audio process launch | Process startup wall time (not decode). |
| Video first frame latency | From preview graph/script setup to first fully received BGRA output frame. |
| Software composite + frame pipe | Per-frame blocking read of processed 960×540 BGRA output; includes decoder, filters, colour conversion, IPC and CPU work. |
| GPU-assisted composite + frame pipe | Same measurement on the selected D3D11VA/CUDA-assisted FFmpeg path; **not** pure GPU execution time. D3D11VA currently downloads frames before software filtering. |
| Video frame queue wait | Back-pressure incurred waiting for a bounded playback queue slot. |
| Frame delivery to UI / UI dispatch wait | Awaiting the Avalonia UI presentation callback and time pending in its dispatcher. |
| Avalonia BGRA bitmap copy | CPU copy into the 960×540 WriteableBitmap used by the current viewer. |
| Viewer scopes update | Existing scopes refresh processing triggered by a displayed frame. |
| Background cache tile render | Time to run the existing FFV1 six-second tile generation. |
| Cache planning and fingerprinting | Bounded cache planning and graph fingerprint generation. |
| FFmpeg / professional export wall | Actual export attempt wall duration (includes media input and encode). |

Stage percentiles retain at most **512 recent samples per named stage** and
give P50/P95/P99; total counters run since the last reset. Disable the window
to avoid measurement overhead in ordinary editing.

Process metrics distinguish **the editor** and **tracked FFmpeg child
processes**. CPU percentage uses process CPU time divided by wall time and
logical CPU count. Cumulative child CPU time is the sum of processor time
accumulated by launched helper processes. Memory is process working set
(MiB), not GPU memory. The maximum child working set is a per-child high-water
mark, not the peak of all children combined.

On supported Windows systems, the profiler also queries GPU Engine
utilization and GPU Process Memory dedicated usage using PDH performance
counters, filtered to the editor PID and tracked FFmpeg PIDs. This is
**GPU engine activity**, summed across engines (so it can exceed 100%),
not a GPU kernel execution duration or a per-frame occupancy measurement.
A remote session, virtual GPU, disabled Windows counters or unsupported
driver can return **N/A**. The UI must not fabricate an estimated value.

**True D3D11 GPU execution timings require D3D11 timestamp/disjoint
queries in the future native GPU engine (Phase 1+)** and are explicitly
reported as N/A in Phase 0. The existing FFmpeg GPU decoding/export
paths are subprocesses without exposed GPU command timestamps.

## Repeatable fixed-frame benchmark

The diagnostics window includes an interactive benchmark of the currently
selected sequence, starting at the **playhead**.

- Supported backends: Software, D3D11VA-assisted and CUDA-assisted (when
  supported by the existing FFmpeg compositor). A failed GPU attempt is
  reported as an error, **not** silently counted as a software GPU result.
- Internal 16:9 render resolution: **960×540** or **640×360**; both ultimately
  produce raw 960×540 BGRA, matching the current real preview contract.
- Fixed frame counts: 60, 120, 240 or 480 (bounded by remaining timeline).
- One excluded warm-up run, then 1, 3 or 5 measured runs.
- Each pass uses a fresh FFmpeg subprocess with the **actual** preview
  filter graph created from an immutable `RenderSequence` snapshot.
- No UI presentation, audio decoding, GPU hardware-overlay surface, or
  persistent cached FFV1 tiles are included in this benchmark. Their costs
  must be analysed separately using live stage metrics.
- Output includes per-run throughput, first-frame latency, read-time
  P50/P95, process CPU seconds, process memory and a cheap frame-sample
  fingerprint. It captures best-effort GPU-engine activity during the pass.
- JSON exports include run settings, logical processor count, .NET version,
  OS, FFmpeg binary version + SHA-256, preview graph SHA-256, source
  metadata hash and frame-rate. **Source paths are hashed, not exported**.
- Progress is cancellable; FFmpeg subprocesses are terminated through the
  existing ChildProcess job-object machinery and temporary graph files are
  cleaned up.

Note that frame-read time includes FFmpeg compositing and blocking pipe
transfer; it cannot be decomposed into CPU versus actual hardware GPU time
until the native D3D11 render engine exists.

### Generate reference fixtures (Windows PowerShell)

Provide a local FFmpeg 9-compatible binary if it is not on PATH:

```powershell
.\scripts\Generate-RenderBenchmarkMedia.ps1 -Ffmpeg "C:\ffmpeg\bin\ffmpeg.exe"
```

This creates deterministic 10-second H.264 test clips at 1080p/30 and
4K/30, a second tinted 1080p clip, and a PNG graphic. Generated media goes
under `benchmark-media/` (gitignored). The script refuses to overwrite
existing fixtures unless passed `-Force` and prints SHA-256 hashes.

Construct and **save** four projects/scenarios in the UI:

1. **A — Baseline**: one 1080p/30 clip, no effects, on V1.
2. **B — Resolution**: one 4K/30 clip, no effects, on V1.
3. **C — Layers**: both 1080p clips overlapping V1/V2, top layer opacity 70%.
4. **D — Effects**: scenario C plus a title, dissolve and colour correction.

For each project, position the playhead at 0, disable proxies, turn off
background render cache and run 120 frames × 3 repeats at 960×540 in
Software mode. Repeat under D3D11VA/CUDA only when explicitly supported.
Run each scenario twice and compare exports using filenames such as
`A-software-run1.json`, `A-software-run2.json`. Compare two exported baselines with:

```powershell
.\scripts\Compare-RenderBenchmarks.ps1 -Baseline .\baseline.json -Candidate .\candidate.json
```

Keep the same GPU
power/performance mode, app settings, source assets, FFmpeg binary, thermal
state and external workload. Check source and graph fingerprints before
comparing. The benchmark is not a synthetic full-resolution export test:
all passes measure the existing preview graph's output contract.

### Targets for subsequent phases

Record baseline measurements before beginning Phase 1:

- 1080p and 4K playback dropped-frame percentage, P95 video lateness and
  frame dispatch/copy timings.
- FFmpeg process start, graph construction and first-frame costs.
- CPU time and memory for 1080p single, 4K single, two-layer and effect-heavy
  timelines.
- Cached versus uncached playback behaviour and preview tile render time.
- D3D11VA/CUDA-assisted versus software *wall-clock* throughput.
- GPU engine activity and dedicated memory **when counters are available**.

The native D3D11 architecture can use these data to verify that eliminating
CPU frame readback, per-frame bitmap copying, unnecessary process restarts and
filter-graph CPU work actually improves latency and throughput.

## Windows manual verification

1. Launch the editor, open diagnostics without media and verify N/A GPU
   counters do not cause errors; close and reopen without stale metrics.
2. Play a 30/60fps sequence. Verify viewer dropped-frame count and live
   latency counters update without affecting A/V synchronization.
3. Confirm CPU and FFmpeg helper process usage when playback runs and return
   to idle/zero active children after stopping.
4. Turn render cache on/off; verify hit/miss values and tile-generation
   times reflect actual playback and cache work.
5. Test both GPU Auto and Software preview; observe backend labels and
   verified fallback, without interpreting pipe wall time as GPU timestamps.
6. Generate and import benchmark fixtures; run 1, 3 and 5 repeats and
   verify exactly one excluded warm-up. Export JSON and compare hashes.
7. Run D3D11VA on a supported source, and an unsupported configuration;
   ensure unsupported results are rejected, not silently mislabelled.
8. Cancel during a benchmark and confirm the child process and temporary
   script file are removed.
9. Test a damaged/missing source or invalid clip timing; benchmark reports
   a failure without modifying or saving the original project.
10. Compare software preview benchmark 960×540 and 640×360 with equivalent
    projects; output dimensions should remain 960×540 BGRA.
11. Confirm CPU profiler stage buffers stay bounded at 512 samples and
    background GPU sampling never blocks the Avalonia UI thread.
12. Test Windows GPU counters on NVIDIA, AMD and Intel (where available)
    and on remote/VM systems; unavailable counters must remain N/A.
13. Check MP4 export, professional export and background cache generation
    still work with diagnostics open and closed.
14. Run the benchmark twice after restarting the editor; verify that
    parameters/FFmpeg/graph/source fingerprints agree. Different media
    hashes require separate comparisons.

No automated CI or build workflows are added.
