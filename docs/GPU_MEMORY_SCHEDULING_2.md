# GPU Memory Management and Scheduling 2.0 — initial implementation

Native D3D11 timestamps bracket compositor clear, shader passes and output copy,
after source preparation. The existing fence is reused; telemetry never waits
on a second fence. Disjoint or unavailable timestamps are unknown. Old ABI 7
DLLs remain supported, with an explicitly identified wall-time fallback.
Decoder preparation is elapsed wall time, not decoder hardware execution.

DXGI adapter-local process memory usage/budget is sampled on the compositor
worker. 90%/75% pressure hysteresis (3/8 playback samples) contributes to
adaptive preview sizing at existing safe quality boundaries and background
cache throttling. Under native pressure, idle PNG and decoder GPU resources (120 frames)
and diagnostic staging are reclaimed; layers reload on demand. Decoder
sessions remain exclusive to their compositor layer. Shared keyed textures
are never evicted while acquired; the Avalonia output pool is not evictable. The two fixed compiled shader bytecodes are process cached. Existing
ping-pong and triple-buffer targets remain allocated for the compositor
lifetime; parity capture can reuse one staging target until pressure.

## Work admission

Native frame dispatch never waits for offline jobs. New offline jobs defer
during recent native interactive demand or budget pressure; one offline
job is admitted at a time, with explicit render-in-place/background
deliveries ahead of proxies and speculative cache jobs. Foreground export
bypasses the offline permit and defers subsequent offline admissions. An
already-running offline process is not forcibly suspended; existing cache
preemption/cancellation and below-normal process priority are retained.

## Validation (manual Windows)
- Build native DLL, run existing compositor smoke test and compare parity.
- Exercise repeated opens, seeks, inactive PNG layers, reset, and capture.
- Compare timestamp vs decoder preparation vs total wall timing in diagnostics.
- Apply GPU memory pressure and verify cache throttle, recovery, PNG reload,
  and no resize in an active playback generation.
- Verify old ABI 7 DLL still opens and reports unavailable timestamp telemetry.

## Remaining scope
Preemption of running proxy jobs, broader
texture eviction, storage/CPU bottleneck classification and Windows runtime
validation are not delivered by this initial change. FFmpeg fallback remains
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
reference surfaces plus three BGRA outputs), not exact allocation telemetry.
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
