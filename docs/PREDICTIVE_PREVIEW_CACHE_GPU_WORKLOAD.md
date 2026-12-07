# Predictive Preview Cache and GPU Workload Management

This follow-on extends the **already merged PR #116** cache/scheduling
changes. It is not a second fixed forward-priority queue or a separate GPU
renderer. The existing lossless, content-addressed FFV1 tiles, bounded cache
worker, PR 4 reusable scrub decoder, 3-slot D3D11 texture pool, software
fallback and master audio clock remain authoritative.

## Predictive FFV1 cache

`PreviewNavigationPredictor` stores only **bounded in-memory navigation
state**: the previous frame/timestamp, recent jump size/direction, short
directional run, last tile visited and one predicted frame. Nothing is
persisted about the user's editing activity.

- Repeated sequential jumps (e.g., two consecutive three-tile jumps)
  predict the next landing tile, rather than just the adjacent tile.
- Stable directional scrubbing extrapolates a small capped lead.
- Moving between two timeline regions retains the previous region as an
  optional revisit candidate (A/B comparison).
- Confidence falls immediately after a reversal or unrelated jump.
- A change to the active sequence resets all navigation history.
- Predictions outside the current sequence, more than six tiles from the
  playhead, or under high memory pressure are ignored.

`PreviewSchedulingPolicy.CachePriority` always places the CURRENT tile
first. High-confidence predictions and short A/B revisits are then
interleaved into the existing direction-aware order. Predictions do
**not** add extra tile slots beyond the existing seven paused / seven
playing maximum (current plus configured lookahead/behind). Under high
memory pressure only the current tile and its immediate neighbours may
be planned; speculative jumps are disabled.

Playback observes actual presented frame positions on the UI thread;
paused editing observes seek/frame-step positions. Only the small
`CacheHints` snapshot is captured for the background planner. No extra
FFmpeg process, public cache API, media format or project schema is
introduced.

## GPU workload prediction

`GpuPreviewWorkloadBudget` tracks an exponential moving average
(alpha .25) of actual **native-compositing wall time**: the async
submission plus D3D11VA/HLSL rendering call. It is NOT a GPU hardware
timestamp result. Samples are bounded scalars; no GPU textures or
per-frame images are held by the estimator.

- At >118% of the rational frame budget (e.g., >39.3 ms at 30 fps),
  repeated samples increment a 0–4 slow-workload signal.
- After sustained samples below 80% of budget, the signal decays
  gradually to avoid rapid resolution toggling.
- Repeated native Busy responses increase the pressure signal.
- The workload estimate is combined with the existing dropped-frame
  pressure (maximum of the two), never replaces it.
- Workload evidence survives *quality-only* GPU restarts so that the
  next safe playback generation can pick a more realistic resolution.
  A completely new source plan resets the model.
- A live audio-clock generation still does **not** resize textures;
  only established safe paused/playback-start quality transitions can
  apply the prediction.

The existing single-flight GPU admission, current-image liveness,
keyed-mutex discard, plan epochs, hardware-loss fallback and D3D11 pool
remain untouched. The estimator is informational at render completion
and cannot delay submission or change the audio clock.

### Telemetry

Renderer Diagnostics (when enabled) can capture:

- `Native GPU composition wall ms`: real measured wall duration,
  including GPU/CPU scheduling and decoder/rendering activity
- `Native GPU frame-budget overrun`: wall time beyond the rational
  playback-frame budget, in milliseconds (zero means within budget).
  The workload estimator separately retains a 0–4 hysteretic signal,
  but does not mislabel that dimensionless value as milliseconds.

The existing playback dropped-frame and FFmpeg cache-hit metrics remain
available for comparison. This is *predictive pressure*, not a claim
about GPU hardware utilization; for accurate GPU utilization use
native D3D11 timestamp queries in a separate future task.

## Validation

The opt-in `PlaybackEffectsChecks` harness verifies confidence-driven
predictive ordering, repeated long jumps, A/B navigation, bound
enforcement, memory-pressure behaviour, navigation reset, native
workload hysteresis, Busy handling and invalid-sample rejection.

On Windows:

```powershell
dotnet build CrypticVideo.csproj -c Debug -p:BuildNativeGpuDecoder=true
dotnet run -c Debug --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj
.\scripts\Test-ScrubDecoderReuse.ps1 -GenerateMedia -CacheWorker -Benchmark
```

Manual acceptance should compare FFV1 cache hit rates on repeated
three- to six-tile jumps and A/B editing loops, observe no larger
FFmpeg job list or memory growth, check sequence-switch reset, and
stress GPU-first playback with several expensive HLSL layers. At the
next playback-start quality transition, adaptive output should
respond to measured native wall cost without a mid-playback resize.
Check exact frame identity, software fallback, and audio sync.

No CI or automated build workflows are added. These source-level
checks are not a substitute for executing the Windows build and
D3D11/FFmpeg runtime tests.
