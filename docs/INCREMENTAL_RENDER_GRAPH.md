# PR 7 — Incremental render graph and intelligent invalidation

Captured clip IDs identify typed nodes within each nested instance path.
Synthetic or ambiguous IDs use positional keys and do not share detached
clip payloads across edits. Physical FFmpeg source slot ordering is still
recomputed and validated after insertions, removals and reordering.

The native preview live-plan builder retains one previous graph. Equal detached
clip payloads and compatible nodes are shared; changed inputs propagate through
the DAG. Dirty and removed nodes are separate from reusable instruction objects.
Native stage order, source binding, recording generation and format checks
remain authoritative. Same-slot move/trim/slip edits can swap immutable per-frame
timing while retaining native decoder and output pools, if the existing audio
identity and timeline duration checks pass. Unsupported layouts still restart
or fall back normally. The graph walk and backend validation remain complete
for correctness; node reuse does not imply that every unchanged shader pass
is skipped.

Transaction impact now keeps separate disjoint old/new clip intervals rather
than evicting the gap between distant positions on the same track. Existing
cache revision, proxy, temporal-effect and complex-graph guards remain intact.
The FFmpeg compatibility backend still compiles complete filter strings.
No cross-revision GPU pixel cache is introduced: shared native pools are storage
reuse, not permission to present old pixel contents.

Manual checks: edit one of two layers; inspect reused/dirty node telemetry;
insert/delete a lower layer and verify physical input mapping; move or trim a
silent clip without changing overall duration; seek backwards after a slip;
change a source or audio track and verify fallback/restart. Exercise nested and
adjustment edits, undo/redo, proxy switches and unsupported effects. Run typed
graph contract checks from diagnostics and PlaybackEffectsChecks. Windows native
pixel parity and timing benchmarks are required before claiming speedup.
No CI workflow or build automation added.


## Review hardening

Node identity now includes owning-sequence execution context (rational frame
rate/canvas, duration, absolute audio automation origin and colour settings).
A nested instance's context is assigned independently of its parent. Changes
invalidate dependent nodes even when the clip payload itself is unchanged.
Native timing swaps require unique identities in both snapshots and unchanged
request/sequence context. Paused live updates that cannot admit a current
still fall back to software refresh. The playback audio identity includes the
recording generation, so matching paths and filter strings alone cannot retain
an outdated audio stream. Contract checks cover these cases. No build or runtime
checks were executed.


## P2 review follow-up

Dirty propagation now uses stage-local clip effect and keyframe dependencies
rather than treating every effect edit as a source change. Current nodes still
carry the complete current snapshot payload; execution equivalence never
substitutes outdated whole-clip records. Source/timing/format fields remain
conservative. Nested effect masks, polygon animation, effect amounts and VST3
parameter curves use structural comparison; capture detaches collection
payloads including track/master automation and plug-in settings.

Cold builds materialize delta diagnostics only on request. Identical sequence
instances can reuse a contiguous compiled subtree when the request, stream
selection and absolute physical input bindings match. Descendant offsets are
rebased to the new graph; old graphs are not retained. Source indexing and
final graph validation still run, and shifted input slots force recompilation.
Profiler counters report reused subtrees independently of reused nodes.

Contract tests cover stage-level invalidation, fresh payloads, deep equality,
animated edits, subtree reuse, slot relocation and cold diagnostics. These
checks have not been executed in this review; actual GPU intermediate pixel
caching and incremental FFmpeg execution remain separate future work.
