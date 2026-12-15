# PR 10: timeline and scrubbing performance

## Changes
- Spatial edits retain unaffected lane interval trees, edge arrays and indexed end times. Live pointer gestures still query the authoritative edit overlay.
- Toolbar and pointer zoom, frame step and timeline seek use indexed extent. Selection and inspector media lookups use existing UI-thread indexes.
- Pointer scrubbing uses the same rational sequence-frame snapping and end cursor as playback; repeated requests for the same canonical frame are skipped during a drag, not on initial click.
- Media decoding admits at most two active jobs. Only the current viewport's unstarted requests can be dispatched. Project/source clear cancels the generation; stale completions remain rejected. Already-running offscreen jobs may finish.
- Existing persistent timeline media cache and separate playhead visual are retained.

## Validation
Run the managed regression harness on Windows:
```powershell
dotnet run --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj -c Release
```
The 10,000-clip index tests compare the indexed result with linear reference queries and test cross-lane moves, snap edges, lane rebuild count and extent shrinkage.

Manual scenario: populate a project with 10,000 clips across tracks, scroll and zoom repeatedly, drag a clip between lanes and undo/redo, switch sequences, scrub forward/backward rapidly across cuts, and repeat with proxies and offline media. Check for stale thumbnails, final cursor accuracy, selection and sync badges. Repeat while media cache is cold and warm. Use existing scrub benchmark script for FFmpeg decoder reuse; it does not measure complete UI-to-presentation latency.

## Outstanding
Independent retained visual layers per lane (not just indexed geometry), full incremental collection mutation handling, exact indexed VFR source navigation, automated viewport scheduler tests, and Windows/GPU end-to-end measurement. Prior targets remain 60 FPS on a 10,000-clip timeline, cached scrub p95 <= 33 ms, uncached scrub p95 <= 100 ms. No target has been measured here.
