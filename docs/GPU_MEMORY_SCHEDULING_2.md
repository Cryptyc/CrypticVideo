# GPU Memory Management and Scheduling 2.0

Native D3D11 timestamps bracket compositor clear and shader passes,
after source preparation. The existing fence is reused; telemetry never waits
on a second fence. Disjoint or unavailable timestamps are unknown. Old ABI 7
DLLs remain supported, with an explicitly identified wall-time fallback.
Decoder preparation is elapsed wall time, not decoder hardware execution.

DXGI adapter-local process memory usage/budget is sampled on the compositor
worker. 90%/75% pressure hysteresis (3/8 playback samples) contributes to
adaptive preview sizing at existing safe quality boundaries and background
cache throttling. Idle PNG and decoder GPU resources, scratch and staging
are reclaimed by the policy below; layers reload on demand. Decoder
sessions remain exclusive to their compositor layer. Shared keyed textures
are never evicted while acquired; the Avalonia output ring is not evictable.
The two fixed shader bytecodes are process cached.

## Work admission

Native frame dispatch never waits for offline jobs. New offline jobs defer
during recent native interactive demand or budget pressure; one offline
job is admitted at a time, with explicit render-in-place/background
deliveries ahead of proxies and speculative cache jobs. Foreground export
bypasses the offline permit and defers subsequent offline admissions.
Proxy attempts are cooperatively canceled and retried; an active explicit
delivery is not forcibly suspended. Existing cache cancellation and
below-normal background process priority are retained.

## Validation (manual Windows)
- Build native DLL, run existing compositor smoke test and compare parity.
- Exercise repeated opens, seeks, inactive PNG layers, reset, and capture.
- Compare timestamp vs decoder preparation vs total wall timing in diagnostics.
- Apply GPU memory pressure and verify cache throttle, recovery, PNG reload,
  and no resize in an active playback generation.
- Verify old ABI 7 DLL still opens and reports unavailable timestamp telemetry.
- Preempt a long proxy with export and sustained scrub; verify partial cleanup, retry, and clear/disable without resurrection.
- Exercise 0/1/2+ layers, pause trim, shader parity and stable output handles.
- Compare CPU/storage classification under real load and missing PDH counters.

## Validation status
Windows runtime validation remains outstanding. FFmpeg fallback remains
unchanged. No CI workflows or build checks were added.

## Cross-compositor decoder session pool

Only healthy compositor-owned FFmpeg/D3D11VA sessions enter the idle pool.
Each lease is exclusive; decoder contexts and their video processor/shared
BGRA outputs move together, never an Avalonia output or a compositor view.
The reuse key includes file identity (volume and file ID, size, write/change
time), actual GPU adapter LUID and exact even output dimensions. Unknown
identity or DXGI budget disables reuse. Reopening shared resources can fail
on the new device; the caller closes that session and retries cold once.
Checkout flushes decoder state and forces the next request to seek even at
zero, an identical PTS or after EOF. Standalone native video decoding is
unchanged and simultaneous layers use independent leases.

At most two idle sessions and 1 GiB of estimated idle cost are retained for
10 seconds. The estimate is a conservative policy heuristic (24 four-byte
reference surfaces plus the actual one BGRA output), not exact allocation telemetry.
Retention additionally requires usage below 75% of the actual adapter budget
and estimated cost <= one eighth of that budget per session. A two-second
managed timer trims expired or pressured entries even without playback.
Device reset/failure clears idle sessions and invalidates the pool epoch;
active old-epoch leases are destroyed on return. Legacy clients without
the additive opt-in export never retain idle sessions.

Validate on Windows by reopening the same media/output size, switching
source identity or dimensions, playing two simultaneous same-file layers,
seeking to zero after checkout, simulating device loss, and leaving the
editor paused for more than 12 seconds. Compare GPU pool counters and
startup timings; no measured speedup is claimed yet.

The native compositor smoke test now verifies reuse at identical dimensions,
a mismatched-dimension miss, rewind pixel parity, exclusive active leases,
and reset epoch invalidation. It explicitly reports a skip if the machine's
file identity or budget policy prevents retaining the fixture. Renderer
Diagnostics shows live idle sessions, estimated idle cost, and cumulative
hits/misses/returns/evictions separately from millisecond stages.

## Final PR 8 additions

Proxy leases have a distinct asynchronous preemption token. Foreground
export, explicit offline work, sustained scrubbing, native playback and
observed transport/memory pressure cancel active proxy attempts. A canceled
attempt kills and joins FFmpeg, drains pipes, removes partial output, and
retries the same queued job after admission; disable/clear/shutdown cancel
the batch instead. No partial proxy is published. Restarts are from the
beginning, not checkpointed encoder resumes.

Compositor-only decoders allocate one shared BGRA output rather than three;
standalone native video presentation and the Avalonia ring remain triple
buffered. Scratch allocation is lazy (0/1/2 targets for 0/1/2+ layers) and
the final HLSL pass targets the shared output directly. Fence-complete idle
resources expire after 120 frames (30 for sources under pressure); staging
expires after 10 seconds or pressure. After a 10-second paused idle period,
a serialized worker trims sources and transient textures but preserves all
imported output handles and the displayed frame. Sources reopen on demand.
Pool byte estimate now uses actual decoder output count.

Native demux/read/seek elapsed times are separate from GPU timestamps.
Demand-driven Windows PDH host CPU, total physical-disk busy and average
transfer latency samples are collected off UI/render threads, no more than
once per two seconds and expire after five seconds. The classifier reports
GPU memory, GPU execution, suspected CPU or storage contention, input wait,
mixed/unknown or healthy. Host counters are correlations, not per-file
causal measurements; unavailable or conflicting evidence is not fabricated.
Existing adaptive quality and audio master clock policies remain in force.
Diagnostics shows the current diagnosis, host evidence and proxy preemption
count. Windows build, smoke execution, hardware parity and performance
measurements remain unverified.

## P1 review corrections

- Invalid diagnostic capture arguments do not poison a valid pending frame.
  Fatal decoder/compositor errors do not return uncertain keyed ownership
  after a failed GPU fence. Repeated source-time requests reuse the converted
  frame, short backward seeks reset the decode cursor, and eviction/reopen
  verifies the original file identity.
- Paused Busy responses retry the latest still epoch; idle trim is joined
  before playback. Superseded opens are discarded without invalidating the
  current generation. Old memory pressure expires, and persistent unavailable
  timestamps fall back to a separately reset wall estimator.
- Speculative cache admission yields to higher-priority proxy/explicit work,
  current canceled tiles can resume, and measured tile cost excludes queue
  delay. Proxy, cache and export process cleanup joins before returning
  admission; helper probes and audio preparation are also joined on cancel.
  Proxy retry distinguishes scheduler preemption from user cancellation.

Review is source-level; Windows runtime behavior and new regression cases
still require local execution.
