# Preview PR 5 — Smarter Preview Caching and GPU Scheduling

## Goals

Retain the Preview Engine 3.0 and PR 4 rendering architecture while
giving **interactive editing, the active playback clock and the current
seek** priority over speculative work. The FFV1 disk cache, 960×540
software bitmap, high-resolution paused refiner, persistent D3D11VA/HLSL
GPU compositor, keyed-mutex ring, audio transport and final export
remain the same.

There is no new decoder, GPU submission queue, playback clock, native
DLL entry point, project format, or automatic CI/build action.

## Direction-aware, budgeted lossless preview caching

The existing **content-addressed** FFV1 preview tiles retain their
original graph fingerprints. Completed tiles survive unrelated edits,
restarts and cache priority changes.

`PreviewSchedulingPolicy.CachePriority` selects tiles by the latest
playhead position and direction:

- **Playing:** the current tile, five tiles ahead in the playback
  direction, one behind; forward and reverse ordering are symmetrical
  relative to direction
- **Editing / paused:** current, three ahead and three behind, ordered
  in the direction of the last seek
- **High memory pressure:** current plus at most one neighbour in each
  direction; graph-planning budget drops from 32 to 12 tiles
- **Near sequence boundaries:** clamp every tile index, without
  accidentally extending a graph past the sequence end

The foreground interaction recorder captures seek direction before
the editor's existing **320 ms cache-planning debounce**; plans are
created from immutable snapshots on a worker thread.

Each seek, playback restart and new debounce request invalidates the
previous planner using an explicit **planning generation** and cancels
its token. The old planner cannot resume the worker in the debounce
gap. Jobs are compared by both **tile index and content-addressed
graph key**: effect, proxy or source changes cancel obsolete FFV1
renders even when the playhead has not moved. Only an unchanged nearby
tile can continue rendering across a short frame-step.

A run of at least three rapidly successive seeks (within 250 ms of
one another) is treated as a sustained scrub and preempts an active
FFV1 job. A single short step in the same or neighbouring tile
preserves useful work while preventing NEW background cache jobs
from starting until the gesture settles. Distant jumps and GPU-first
playback preempt immediately.

### Priority inversion and resource pressure

A foreground seek **suspends new FFV1 jobs**. Existing jobs are cancelled
only when distant, graph-obsolete, GPU-conflicting or part of a
sustained drag; brief nearby steps do not throw away useful tile work.
A fresh immutable snapshot must be installed before the worker resumes.
Already completed files remain available to playback and PR 4's
cross-tile scrub reader.

During GPU-first playback, background FFV1 composition is suspended,
preventing simultaneous FFmpeg cache rendering from competing for
decode, memory and GPU resources. Pausing **either** GPU-first or
software playback releases pressure throttling, captures the settled
playhead and replans work after the existing debounce, avoiding a
permanent cache suspension after the playback clock stops.

The normal playback path reports presentation statistics in intervals.
The new `PreviewRenderPressure` controller requires **two consecutive
bad intervals** (at least 12% dropped frames or at least 90 ms of
late video) to pause the cache, and **three consecutive healthy
intervals** to resume it. The native GPU's adaptive-quality pressure
hint uses the same hysteretic decision. In the current FFmpeg player,
`MaximumLatenessMs` resets after every telemetry callback, so its
value is **already per-interval**; it must never be compared against
a synthetic all-time maximum.

An empty telemetry interval does not change the decision. New playback
generations reset the cache pressure state. Playback never waits for
cache tile generation and switching back to software can resume
background caching. Completed cache files are neither deleted nor
invalidated merely due to load shedding.

## Native GPU deadline scheduling

The existing three-slot D3D11 texture ring and native compositor are
unchanged. `NativeGpuCompositingSurface` now tracks the **rational
frame number** from the latest audio-clock callback, even when the
native GPU worker is busy.

- **Duplicate deadline coalescing:** callbacks requesting the same
  frame and shader plan do not launch redundant HLSL work. Plan changes,
  device restarts and transport transitions reset the identity.
- **No artificial frame starvation:** a frame whose render takes
  100 ms may be three frames behind the audio clock at 30 fps, but it
  is still the **newest completed frame** in the current single-flight
  renderer. Discarding it merely for elapsed audio deadlines would
  reduce an already slow ~10-fps GPU to approximately 3 fps.
- **True obsolescence only:** an old completed frame is discarded
  if the viewer has already received a genuinely **newer GPU frame**,
  or if a pause/seek generation made it invalid. Keyed-mutex discard
  remains GPU-resident; no CPU pixel readback. The audio clock owns
  the next request, not the previous render's completion deadline.
- **Hang recovery before de-duplication:** a five-second in-flight
  native render watchdog runs **before** the duplicate-frame fast
  path. A repeated request for a stalled frame cannot mask a device
  hang indefinitely. Failed keyed-mutex imports remain visible.
- **Seek/edit generation safety:** PR 4's transport-wide stale-request
  epoch still takes precedence over the deadline rule. An old frame
  crossing a pause or seek cannot be accepted just to satisfy liveness.
- **Adaptive quality without mid-playback teardown:** sustained
  playback pressure is recorded by the existing quality machinery, but
  texture resizing continues to happen only at safe playback/paused
  boundaries. Changing the viewer bounds during GPU-first playback does
  not start the deferred paused-resize timer. No live audio-clock
  disruption or texture pool expansion.

The panel's profiling data can show `Native GPU duplicate deadline
coalesced`, `Native GPU obsolete audio deadline discarded`,
`Cache foreground preemptions`, `Cache far-seek preemptions` and
`Cache throttle due to preview pressure` while diagnostics are enabled.

## Verification and acceptance tests

The opt-in headless checks in
`tests/PlaybackEffectsChecks/Program.cs` cover:

- Forward and reverse cache prioritisation, tiny sequences and
  out-of-range tile protection
- More conservative memory-pressure planning
- Nearby work retention versus distant-seek cancellation
- Foreground, GPU-first and playback-pressure suspension/recovery
- Two-bad / three-healthy interval hysteresis and zero-observation
  behavior
- Rational timestamps at 24, 29.97, 30, 59.94 and 60 fps
- Same-frame GPU deadline de-duplication, current-plan invalidation,
  actual newer-frame detection and five-second hang watchdog

On Windows:

```powershell
dotnet build CrypticVideo.csproj -c Debug -p:BuildNativeGpuDecoder=true
dotnet run -c Debug --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj
.\scripts\Test-ScrubDecoderReuse.ps1 -GenerateMedia -CacheWorker -Benchmark
```

Recommended manual scenarios:

1. On a 20-minute timeline, seek to 8 minutes, move forward and
   backward rapidly, then settle. Confirm the old background FFV1 job
   stops promptly, the current tile becomes highest priority and
   existing completed tiles remain reusable
2. Play software-preview content through several 180-frame cache-tile
   boundaries. Observe that background cache generation continues
   during healthy playback and pauses after repeated frame drops
3. Force temporary CPU/GPU pressure, then remove it. Verify background
   cache rendering resumes after healthy intervals, without restarting
   the playback audio clock or losing ready tiles
4. Enable GPU-first playback with native D3D11VA/HLSL. Confirm no
   simultaneous FFV1 tile-render process competes with it
5. Drive repeated rationally identical GPU audio deadlines and ensure
   duplicate shader renders are suppressed. Under a heavy HLSL stack,
   verify the **only completed frame is presented** even if late, and
   repetitive same-frame requests still hit the five-second watchdog
6. Pause, scrub and resume while GPU output is in flight. Confirm PR 4
   stale-generation rules still reject old playback pixels
7. Toggle cache, change proxy quality, switch sequences and edit
   clip effects. Verify the stored FFV1 content hash is authoritative,
   no stale renderer resumes after a new seek, and normal fallback
   preserves an accurate preview

### Opt-in real FFV1 worker cancellation test

Use `-CacheWorker` in the manual PowerShell command above, or invoke
`--cache-worker-smoke <source.mp4>` directly through the
PlaybackEffectsChecks console project. This spins up the **actual**
background cache worker, uses real FFmpeg to render two different
content-addressed tiles in an isolated temporary folder, and verifies
that the first is still readable afterward.

A cancellable test-only job barrier makes cancellation deterministic
rather than racing source file/CPU speed. The test verifies that a
single near-tile step **does not** cancel a valid in-flight render,
that a new effect graph **does** cancel its obsolete same-tile worker,
and that sustained scrubbing cancels a relevant active job. It also
ensures the canceled graph is never published and ready tiles survive.

A full Windows/D3D11 playback smoke remains necessary: the headless
test harness cannot measure real GPU throughput or Avalonia surface
import timing.

**Validation status:** This implementation includes source-level
checks and an opt-in headless test suite, not a completed hardware
performance certification. Actual frame throughput and GPU scheduling
gains depend on Windows D3D11 hardware, FFmpeg 9 and the project's
effects. Do not infer benchmark speedups without running the included
manual tests. No CI workflows or build checks have been added.
