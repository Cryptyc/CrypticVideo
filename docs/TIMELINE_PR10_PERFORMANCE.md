# PR 10: timeline and scrubbing performance

## Implementation
- Independent non-hit-tested Avalonia lane controls; ruler, marker/drop overlay and playhead remain separate. Ordinary move/trim invalidation targets previous/current lanes and linked sync badges. Broader edits, selection, cache updates, zoom and viewport changes conservatively invalidate visible lanes.
- Spatial snapshots are rebuilt only for touched lanes on spatial and structural edits. Collection order and link metadata are reconciled once per observed structural batch; the metadata pass remains linear.
- Indexed extent and identity lookups for zoom, stepping, seek and inspector. Rational sequence-frame snapping; repeated drag requests for the same canonical frame are suppressed.
- Shared viewport media cache records retained lane dependencies. Two active jobs; obsolete queued and active jobs are discarded/cancelled without releasing the worker slot prematurely. Completion requires entry identity and generation; the final cancelled persistent-cache waiter retains admission until its worker retires. Visible work is prioritized by distance to playhead or viewport centre.
- Bounded generation/file-stamped actual source PTS windows reused by the trim and source monitors. Source monitor provides adjacent verified timestamp navigation and settled exact decode; continuous drag keeps 30-fps sampling for responsiveness. No nominal FPS guess for unknown VFR neighbors.
- Diagnostics report ruler/lane recording, pointer dispatch, cached and uncached software submission and native texture submission. Submission is not a monitor scanout measurement.

## Regression and benchmarking (Windows)
```powershell
dotnet run --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj -c Release
dotnet run --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj -c Release -- --timeline-bench .\reports\timeline.json
```
The deterministic 10,000-clip benchmark compares indexed queries to a linear oracle and reports p50/p95/p99. It measures model operations only. The ordinary suite covers structural lane reuse, move/trim extent, collection order, snap edges, PTS floor/neighbor boundaries, stale media cancellation, retained references and the active job bound.

For application acceptance, open Render Diagnostics and export live JSON after a controlled scroll, zoom, edit and scrub session with 10,000 clips, cold then warm cache, mixed CFR/VFR, proxies and offline media. Compare p95 of cached/uncached software and native texture submission. Use a Windows compositor/ETW frame presentation trace to validate actual 60 FPS; recording timings alone are not FPS. Existing real FFmpeg scrub benchmark measures decoder reuse, not complete UI latency. Verify dock/undock, lane height, track insertion/reordering, snap guide, marker visibility, waveform/thumbnail refresh, undo/redo and GPU fallback. Run an 8-hour stability session and monitor underruns, resource usage and decoder/process cleanup.

## Acceptance state
Code and regression scenarios added; Windows build, regression execution, native GPU testing, real VFR samples and end-to-end 60 FPS / cached p95 <= 33 ms / uncached p95 <= 100 ms measurements have not been run. Source step reports unavailable at unknown probe boundaries instead of inventing a timestamp. Cache updates still conservatively invalidate visible lanes; structural metadata reconciliation is linear.
