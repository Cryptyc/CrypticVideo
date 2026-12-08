# GPU Memory Management and Scheduling 2.0 — initial implementation

Native D3D11 timestamps bracket compositor clear, shader passes and output copy,
after source preparation. The existing fence is reused; telemetry never waits
on a second fence. Disjoint or unavailable timestamps are unknown. Old ABI 7
DLLs remain supported, with an explicitly identified wall-time fallback.
Decoder preparation is elapsed wall time, not decoder hardware execution.

DXGI adapter-local process memory usage/budget is sampled on the compositor
worker. 90%/75% pressure hysteresis (3/8 playback samples) contributes to
adaptive preview sizing at existing safe quality boundaries and background
cache throttling. Under native pressure, idle PNG GPU resources (120 frames)
and diagnostic staging are reclaimed; PNGs reload on demand. Shared keyed
textures and decoder allocations remain owned by their existing lifetime
rules. The two fixed compiled shader bytecodes are process cached. Existing
ping-pong and triple-buffer targets remain allocated for the compositor
lifetime; parity capture can reuse one staging target until pressure.

## Validation (manual Windows)
- Build native DLL, run existing compositor smoke test and compare parity.
- Exercise repeated opens, seeks, inactive PNG layers, reset, and capture.
- Compare timestamp vs decoder preparation vs total wall timing in diagnostics.
- Apply GPU memory pressure and verify cache throttle, recovery, PNG reload,
  and no resize in an active playback generation.
- Verify old ABI 7 DLL still opens and reports unavailable timestamp telemetry.

## Remaining scope
Cross-compositor decoder pooling, cross-job export/proxy admission, broader
texture eviction, storage/CPU bottleneck classification and Windows runtime
validation are not delivered by this initial change. FFmpeg fallback remains
unchanged. No CI workflows or build checks were added.
