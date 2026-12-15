# PR 14 — GPU optical flow (experimental)

## Architecture
- ABI 30 (65,376-byte layer constants) includes reconstruction timing, shutter endpoints and per-sample upstream descriptor overrides. All 32 ordered effect slots remain available. Rebuild the application and DLL together; the worker frame protocol includes condition flags.
- D3D11VA retains adjacent presentation frames, validates actual PTS, holds certified EOF, fences keyed ownership and caches certified pairs. Software optical reverse maps chronological source PTS through the inverse speed integral to the destination lattice before reversing sampled frames. Integer source seeks preserve phase; EOF clone padding drains short sources. Optical speed ramps use bounded bisection over the actual linear/smooth integral.
- Half/quarter pyramids and ±64 px bounded search initialize independent forward/backward FP16 dense refinement. Offline refinement is full-resolution. Interactive refinement uses a pixel-count cap, early high-confidence stop, striped dispatch and time budgets, with fallback on timeout.
- Nine trailing samples follow the clip time map, including ramps and reverse. Animated shutter blends endpoint exposures with existing automation semantics. Cut classification resets exposure; uncertified interval gaps also reset it.
- Supported effects and grade may precede the shutter. Each reconstructed sample executes the upstream prefix, with up to eight animated per-sample descriptor overrides; downstream effects run once on the accumulated result. Multiple shutters, alpha-changing, temporal and certain masked or mixed-transfer upstream programs remain software-only.
- SDR software uses motion interpolation; high-bit-depth retiming uses precision-preserving scene-aware frame blending, not motion-compensated interpolation. HDR shutter software uses precision-preserving temporal accumulation. These estimators are not pixel-identical to native flow.
- SDR and eligible HDR shutter prerender use a padded source graph and emit only requested output indices. Independent validation retains the canonical reference with pre-roll.
- Offline worker reports actual rendered interpolation, cut, EOF hold, freeze, integrated exposure and gap conditions. Export and SDR tile proof merge first/last and event-boundary witnesses with structural and actual source PTS samples; over-budget witness sets reject native admission. Flags are aggregate per output frame, not per source.
- Tracking native operations run in an isolated, kill-on-close worker, with bounded IPC, exclusive tracking admission, cancellation and a verified retirement barrier. Failure retains CPU tracking and unconfirmed retirement quarantines native admission.

## Validation
Enable with `$env:CRYPTICVIDEO_EXPERIMENTAL_GPU_OPTICAL_FLOW = "1"`. Rebuild both components. Run ` .\scripts\Test-WindowsIntegration.ps1 -Profile short -RequireHardware ` on Windows. The suite includes managed contracts, generated FFmpeg graphs, HLSL/WARP checks, native compositor fixtures and hardware benchmarks.

Local equivalent-filter checks (Linux FFmpeg 7.1.5, not compiled application tests):
- 14 synthetic reverse VFR cases passed frame-count and applicable exact final-anchor checks, including 30 and 30000/1001 fps, short sources, fractional anchors and nonzero seek.
- 30 smooth-ramp inverse expression samples: maximum measured source-time error approximately 1.24 microseconds.
- A standalone 10-bit framerate filter smoke retained the 10-bit format. Full HDR reverse/retime graph parity remains untested.
- Previous local shutter checks retained 1/2/7/8/12-frame output counts and hard-cut position.

## Remaining review gates
- Windows managed/native compilation, pinned FFmpeg, HLSL, WARP, real GPU execution, tracking-worker lifecycle tests, native parity and 1080p/4K throughput remain unexecuted in this environment.
- Arbitrary temporal/alpha-changing/masked prefixes and multiple shutters are not native-supported. Aggregate rendered witness flags cannot distinguish every overlapping multi-source event. High-bit-depth software is an approximation; native/software pixel parity must be qualified.
- Software reverse buffers destination frames; long slow-motion reverse clips need bounded-memory processing. Interactive budgets are defensive limits, not a demonstrated playback frame rate or an interruptible driver deadline.
- Keep draft and opt-in. No CI workflow added. Do not merge before remaining correctness and Windows qualification gates pass.
