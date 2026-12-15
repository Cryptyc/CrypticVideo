# PR 10: timeline and scrubbing performance

## Implementation
- Independent retained Avalonia lane controls with targeted ordinary move/trim invalidation; separate ruler, marker/drop and playhead layers. Background cache progress redraws only the ruler, keyboard seeks redraw the playhead, and pointer scrubbing has begin/update/end transport ownership with throttled inspector synchronization.
- Spatial snapshots rebuild only for touched lanes. Collection order/identity/link reconciliation remains linear per observed structural batch. Index observers are registered before synchronous view refresh callbacks.
- Shared timeline/caption media demand is collected before deferred admission. Global priority is the best of all active consumers and ranks individual chunks, with bitmap, waveform-chunk and pending budgets; oversubscribed demand is retried without a repaint. Two active decoder slots retire only after workers stop. Sequence reset, lane visibility and caption detachment release demand.
- Source monitor preserves verified timestamps and exact frame pixels; explicit mark buttons require the verified timestamp for the current video request (offline/audio and typed time marks remain available). Directional VFR probes expand on both sides with bounded deadlines and no fabricated frames. Continuous drag remains sampled, settled requests refine without blanking same-source images; bounded persistent verified windows release idle pipes.
- Diagnostics distinguish software cache hits/misses, native submission, ruler/lane recording and pointer dispatch.

## Regression and benchmarking (Windows)
```powershell
dotnet run --project tests/PlaybackEffectsChecks -c Release
dotnet run --project tests/PlaybackEffectsChecks -c Release -- --timeline-bench reports/timeline.json
$fixture = & .\scripts\New-TimelineVfrFixture.ps1 -FFmpeg C:\path\to\ffmpeg.exe
dotnet run --project tests/PlaybackEffectsChecks -c Release -- --timeline-vfr-smoke $fixture
```
Ensure the harness can discover FFmpeg and ffprobe (PATH or bundled tools). The model benchmark compares 10,000-clip indexed queries to a linear oracle. The regression suite includes retained-lane and caption demand, global priority, saturated video admission, cancellation, retirement, generation clear, PTS windows and structural reuse. The real fixture smoke exercises sparse VFR neighbor probing and verified decoding.

Open a disposable populated project (ideally 10,000 clips with mixed CFR/VFR footage), stop all transports/recording, then open **Render Diagnostics → Run timeline UI acceptance**. The command scrolls the actual timeline and performs two passes through identical seek targets, exports per-request completion/timeout/backend/latency and actual rendering-stage distributions, and restores the cursor/scroll position. Run with GPU FX disabled and enabled separately. This is actual UI submission, not scanout; use ETW/compositor presentation traces for display FPS. Repeat with saturated thumbnail cache, caption workspace, sequence switches, track removal/dock-detach, proxy/relink and long stability sessions. Monitor audio underruns and resource growth. No project editing or auto-save command is issued by the benchmark.

## Acceptance state
Windows compilation, regression execution, FFmpeg fixture execution and hardware measurements are not performed by the GitHub connector. Actual 60 FPS, cached p95 <= 33 ms, uncached p95 <= 100 ms, 8-hour stability and zero underruns remain acceptance gates. Directional search is bounded (up to 600 s horizon/12 s per probe) and can report unavailable. Cache completion currently invalidates all visible timeline lanes; metadata reconciliation is linear. No CI changes.
