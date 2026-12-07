# Persistent GPU Graph Updates — Preview PR 2

## Architecture

The existing GPU-first Phase 6 renderer uses the mixed-audio output clock for
presentation deadlines, plus persistent native D3D11VA decoders, HLSL stages,
and three keyed-mutex shared-texture output slots.

Previously every editor change immediately stopped that compositor, even if
only an opacity/rotation/grade slider changed, and GPU-first playback restarted
the audio device. This PR introduces a **parameter-only update path**:

1. Capture a new immutable edit snapshot on the UI thread.
2. For active GPU-first playback, compare the exact FFmpeg audio identity
   against the currently playing audio snapshot. Do not keep the audio clock
   if the audible mix, timing, routing, track settings or duration changed.
   VST3 prepared-stem playback deliberately retains its full restart path.
3. Rebuild and validate a new `GpuCompositePlan` against the supported native
   effect subset. Compare its stage ordering, source paths and clip geometry
   to the active plan with `GpuLivePlanCompatibility`. Rebuilds that add or
   remove stages, change media input/clip timing/source in/out, alter stage
   kinds or require an unsupported native effect do not qualify.
4. For compatible edits, swap the immutable managed plan at the UI boundary
   (`NativeGpuCompositingSurface.TrySwapPlan`). The C++ compositor, source
   decoders, output surfaces, bounded presentation pool and audio producer
   are NOT recreated. The next audio-master frame deadline evaluates the new
   effect constants, transform, masks, blend and keyframes.
5. Assign a monotonically increasing plan epoch. A native render already in
   flight when the plan is swapped is still presented: only one render runs
   at a time, so it can never appear after a frame of the newer plan, and it
   comes from one complete compatible plan. (Discarding it starved the
   viewer while a slider was dragged faster than one native render.) The
   epoch only marks which frame first shows the edit, for the latency
   diagnostic. Inspector drag callbacks are coalesced to one plan swap per
   dispatcher pass; a commit applies the latest state immediately.
6. Atomically advance the project's active native revision and playback
   revision. The old audio continues, and render diagnostics report
   `GPU live parameter plan swap` and
   `Edit → GPU frame (audio kept)` timings.

This path is used by normal inspector sliders, live colour adjustments, mask
controls and keyframe editing as well as commits, undo and redo that remain
compatible. No direct mutable references to editor clips are passed to the
native worker. A call into the native renderer evaluates a *single* plan
snapshot per frame.

## Deliberately unsupported live updates

The existing safe fallback is retained when the edit changes:
- Source path or media identity, in/out, start, duration, clip track or stage
  order, sequence format or duration
- Linked/independent/embedded audio, gain/EQ, mute/solo, VST3 processing,
  audio automation or anything else changing the exact audio render identity
- HDR/LUT/curves/complex colour, unsupported keying, nested sequences,
  pre-rendered FFmpeg hybrid preview, or other graph operations excluded by
  the native GPU plan validation
- GPU driver state or output-surface geometry

Unsupported edits still halt incompatible playback and use the existing
FFmpeg fallback/restart path rather than running stale audio or picture.
The software-only preview graph-replacement path is untouched.

This PR does not introduce new native HLSL operations, new export processing,
background jobs, CI, or automatic build checks. Only **already-supported**
shader effects qualify.

## Native bridge dependency

**PR 3 update:** The later fidelity readback extension raises the optional
native compositor ABI from 6 to **7**. The ABI 6 notes below describe
PR 2 historically; rebuild the current native module for ABI 7.


The optional `CrypticVideo.GpuDecode.dll` must be rebuilt. Native compositor
ABI changed from 5 to **6** and exports `cv_composite_discard`, a keyed-mutex
1 → 0 recycle for an unpresented output (exercised by the smoke test; the
editor does not currently need it). The ABI is checked before any other
export is bound, so an older DLL reports a clear "rebuild" message. The Phase 3
single-source native decoder ABI is unchanged.

```powershell
dotnet build CrypticVideo.csproj -c Debug -p:BuildNativeGpuDecoder=true
dotnet run --project CrypticVideo.csproj -c Debug --no-build
dotnet run -c Debug --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj
```

## Manual Windows acceptance checklist

1. Open an eligible SDR 16:9 timeline with GPU FX On. Play 4K/60 or
   1080p/30 with audible audio. Drag the inspector Rotation, Zoom, Position,
   Opacity, basic Colour and supported stack effect sliders repeatedly.
   Native output must update while the timecode and audio advance smoothly.
2. Watch diagnostics. A successful edit should produce
   `Edit → GPU frame (audio kept)`. There should be no duplicate software
   *video* FFmpeg process and no new audio device/PCM stream for those edits.
3. Change rotation from 0 to 180 and back to 0, change exposure up/down,
   adjust opacity, add/remove supported keyframes, and undo/redo several
   times. The new shader state must replace the previous state immediately,
   including returning to neutral.
4. Drag a slider continuously for several seconds during playback and while
   paused. The picture must keep updating during the drag (not only after
   release), never step back to an older value, and the three-slot output
   pool must keep recycling. Stress more than 100 updates and seek afterward.
5. Pause while GPU FX remains enabled. Adjust a supported shader parameter.
   The paused GPU still should refresh on the current exact frame, and
   pressing Play should resume with the latest parameters.
6. Move, trim, slip, reorder or replace source media. Change the audio gain,
   mute a track or add a VST3 effect. These edits must reject live native
   updates and use the existing full/safe restart path: playback must
   resume by itself (software preview), never stay frozen in Play mode.
7. Apply unsupported LUT/curves/keying or nest a sequence. The old GPU
   overlay must disappear, and FFmpeg must reproduce the edit. Check GPU
   reset, a simulated device loss and the advanced prepared hybrid path.
8. Toggle proxies and GPU FX, resize the viewer, switch sequences/projects
   and close while editing. No stale texture, hung keyed mutex, leaked
   native resources or doubled audio must remain.
9. Export the same timeline before/after edits. The export pipeline is
   unchanged; compare rendered picture and sound against the monitor.

## Validation limits

The headless tests exercise plan compatibility, transformation/keyframe
constant changes, source-in/track/trim rejection and hybrid rejection.
The optional native C++ smoke test exercises the new keyed-mutex discard
handshake. These are not substitutes for Windows GUI/audio-driver stress
testing or pixel-parity comparisons; the changes are not claimed measured
or hardware-validated outside a Windows development machine.
