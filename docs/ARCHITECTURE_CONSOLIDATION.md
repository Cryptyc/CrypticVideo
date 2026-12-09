# PR 2 — Architecture consolidation (initial implementation)

Base: main after PR 135. PR 136 (Windows validation) is independent and remains
unmerged. Node compositing and OpenFX are out of scope.

- LatestOperation is the shared ownership/cancellation boundary for background
  cache planning and full-fidelity paused refinement. A superseded worker cannot
  publish or clear its successor. Workers own final completion; the token source
  survives until cancellation callbacks finish. Cache publication remains atomic
  with replacement, and UI image publication remains UI-thread owned.
- SequenceTimecode owns the exclusive duration frame bound used by cursor
  snapping, GPU deadlines and PNG-sequence export. Native export still only
  admits certified frame-aligned ranges. Bounded software decoder windows keep
  their existing FFmpeg-specific rounding until parity is established.
- ProjectHistoryCoordinator owns cross-domain redo invalidation and budget
  trimming. Timeline and source validation/replay remain specialised.
- Persistent audio uses the existing global manager directly for nonblocking
  pressure signalling; admission is still independent from finite-job leases.
  Retiring graphs wait for producer teardown even when cancellation callbacks
  fail. Stabilisation callbacks also reject cancelled/stale project operations.

## Validation and remaining work

Headless checks cover ownership, rational frame bounds and shared history
retention. Windows builds, full regressions, A/V drift, exact export frame
counts, GPU resource stability and vendor parity still require PR 136's
validation procedure. Remaining consolidation: other UI async owners, software
decoder window rounding and additional render/audio graph duplication after
runtime evidence. No CI workflows changed.
