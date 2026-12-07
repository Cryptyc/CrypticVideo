# Preview PR 4 — High-Performance Scrubbing and Decoder Reuse

## Scope

This PR upgrades the existing frame-stepping and paused timeline preview to
a **demand-driven, bounded FFmpeg decoder session**. No audio transport,
project file, export graph, external GPU ABI, CI or scheduled build process
changes are necessary. Users seek exactly in their sequence's **rational
frame rate**, including 24000/1001, 30000/1001 and 60000/1001.

### Software composite scrubbing

- **Keep the current process hot.** The first uncached seek captures the
  immutable preview graph once. Later forward and backward seeks within
  the same decoder window **retarget the existing FFmpeg output stream**
  when the requested frame remains reachable.
- **Respect the irreversible stdout cursor.** Frames already read from the
  process are served from the existing fully-composited 960×540 BGRA LRU.
  Cached backward targets can move the request pointer without pretending
  FFmpeg can reverse an already-consumed stdout stream.
- **Latest-target wins.** A decoder reads up to the current target plus
  **10 lookahead frames**, then pauses reads. The OS pipe backpressures
  FFmpeg so it cannot eagerly process the whole window. A later frame
  request signals the waiting decoder. Frames more than 12 behind or 10
  ahead of the current target are consumed but are **not published** to the
  viewer or stored in the LRU. Obsolete frames use pooled transient
  buffers rather than new permanent 2 MiB arrays.
- **Immediate reverse target, optional lookbehind.** Every decoder window
  starts at the requested frame, even while stepping backwards. After that
  exact frame is visible, a cancellable, lower-priority job may prefetch up
  to **8 prior frames** into the LRU, behind the full-quality refiner.
  Reverse speculation never delays the user's first visible target.
- **Predictable seek/reopen.** A target outside the decoder window, behind
  stdout's cursor with no matching cached image, or more than **24 frames**
  ahead of the unread cursor starts a new, directly seeked process instead
  of slowly decoding irrelevant intermediate video.
- **Hard resource bounds.** At most **120 frames of timeline range** per
  process (not 120 retained images), 36 frames per low-memory window,
  at most the existing 36-image LRU in normal operation (12 on high
  memory pressure), one foreground decode gate, one active scrub
  generation, and **650 ms of idle waiting** before the process exits.
  Cancelling or changing revision/proxies ends the old FFmpeg child.
- **Keep lossless disk caches useful across boundaries.** Ready FFV1
  composite tiles are streamed one frame at a time with the same demand
  backpressure. The decoder follows **successive 180-frame cache tiles**;
  when one is absent or corrupt it composes only the uncached *suffix*,
  retaining all preceding valid frames. It never materialises a whole
  120-frame burst in RAM.
- **Event-driven high-quality refinement.** After the playhead settles,
  the existing original-media 1080p/4K refiner registers a request to
  inherit the decoder gate. The low-res session relinquishes it **as soon
  as the exact requested frame is displayed**, even when the refiner
  registered before presentation. The refiner does not wait for ten
  speculative frames or a 650 ms idle timeout.
- **Stalled reads are bounded.** FFmpeg has a **15-second per-frame read
  deadline** and a **10-second process-exit deadline**, independently of
  the 650 ms idle timeout. Expired children are killed and the gate
  released, with a visible error or software fallback.

### GPU-first scrubbing

The pre-existing GPU-first compositor keeps its persistent FFmpeg D3D11VA
decoder and three imported D3D11 output slots. PR 4 adds an independent
**transport-wide scrub/seek epoch**. A native render for an older playhead
position, including one originally **submitted during live playback**
before the user paused, is discarded when a newer seek supersedes it
using the already-supported `cv_composite_discard` keyed mutex transition
**1 → 0**, without CPU pixel readback or Avalonia presentation.

The native discard is performed outside the UI thread; frames belonging to
the *current* audio-clock generation are never discarded just because
they are live playback rather than paused stills. The native ABI stays
**7**, so PR 4 does
not require new C++ exports or changes to codec dependencies.

### Source/Record monitor

The independent Source/Record window now uses the **same
`ScrubDecoderSession` latest-target policy** for ordinary videos. It
retains a single FFmpeg source decoder across nearby slider positions,
with a **12-frame 960×540 LRU (~24 MiB)**, software decode watchdog and
generation/path cancellation. Process launch and reads run on a worker,
not the Avalonia input dispatcher. Static images retain their original
one-frame decode path. The viewer's source-preview cadence is the
existing 30 fps; Source In/Out editing values are not rounded or changed.

## Automatic invalidation

The existing generation checks remain authoritative. Decoder reuse is
allowed only while project and proxy revisions, frame range and cancellation
source match. A new revision, proxy generation, project/sequence switch,
playback start or window close invalidates in-flight output and disposes
the process. Existing FFmpeg/software preview fallback and effect/render
revision rules remain in place.

## Monitoring and manual validation on Windows

The existing **Render Diagnostics / Profiler** now records
`Paused scrub decoder reused`, `Paused reverse frames warmed`,
`Source monitor decoder reused` and
`Native stale scrub frame discarded` observations alongside
`Paused seek → displayed frame`. Compare these
counts and seek-to-visible latency before and after PR 4 using the same
source/project and preview-quality settings; no unverified speedup
percentage is claimed.

Suggested reproducible checks:

1. With a long 29.97 fps project, scrub or repeatedly press Right Arrow
   through at least 60 frames. Confirm the same FFmpeg process remains
   active while the cursor is within the session and that every displayed
   frame matches the playhead.
2. Hold Left Arrow / run the J reverse shuttle. Verify the eight-frame
   reverse lookbehind is speculative *after* the selected target appears,
   and no negative source seek is issued at frame 0.
3. Drag quickly across a cut, masks, stacked effects and an animated
   transition; skip far forward and back. Confirm the old decoder cancels
   cleanly on distant jumps and no superseded image flashes.
4. Switch the project, sequence, proxy mode or effect values during a
   paused scrub. The old version's frame must never enter the new
   revision's still cache. Repeat with the source file temporarily
   missing or with a corrupt FFV1 cache tile.
5. Allow a cursor to settle while Full or Balanced quality is active.
   The original-media high-resolution still should replace the
   cached 960×540 image; moving again cancels obsolete refinement.
6. Enable GPU FX on a supported timeline. Drag the playhead repeatedly
   while one D3D11 frame is in flight. The old frame must be discarded,
   its keyed mutex returned, and the newest target eventually shown.
   Start audio-clock playback, pause while a GPU frame is in flight,
   then seek elsewhere. Confirm the old playback frame is discarded and
   current-generation audio-clock frames remain visible.
7. Use a resource-heavy four-layer source and trigger high-memory
   pressure. Verify bounded decoder windows/LRU storage and that
   cancellation does not strand FFmpeg, the D3D11 texture ring or the
   full-quality still refiner.
8. Move the Source/Record slider repeatedly over ordinary video, then
   select another source or close the monitor. Confirm decoder reuse,
   immediate latest-frame presentation and source-specific cache invalidation.
9. Prepare a ready lossless FFV1 tile and scrub across its 180-frame
   boundary into an adjacent tile or an uncached region. Confirm no
   duplicate/dropped frame and that only the uncached suffix is composed.
10. Temporarily stall/damage an FFmpeg source. Confirm its 15-second read
    watchdog releases the decoder gate and returns an error, rather than
    blocking the next seek or original-media still refinement.

Run opt-in managed logic checks:

```powershell
dotnet run -c Debug --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj
.\\scripts\\Test-ScrubDecoderReuse.ps1 -GenerateMedia -Benchmark
```

The optional PowerShell smoke runs **actual FFmpeg software compositing**:
it requests one frame, lets the same open decoder pause at its lookahead,
retargets to another frame, verifies **different moving-source pixels**
and compares the resulting frame against an independent direct seek,
then verifies clean shutdown from the same invocation. With
`-Benchmark` it also writes actual FFmpeg baseline/reuse timing and
managed allocation measurements to
`benchmark-reports/scrub-pr4-comparison.json` across 24, 29.97, 30, 59.94
and 60 fps, both one-layer and two-layer compositions, including sample
ranges crossing FFV1 segment-frame boundaries. The file notes explicitly
that frame-boundary geometry does not prove a ready disk tile exists. The logic-only checks
remain free of media and hardware dependencies.

Tests cover rational/boundary window planning, reverse lookbehind,
memory pressure, cached backtracking, latest-target wake-up, idle teardown,
distant-jump reopen, cancellation, and native stale-frame epoch policy.
Hardware GPU and FFmpeg execution remain manual Windows checks;
there are no CI or build workflows added to the repository.

## Limitations and follow-on work

The FFmpeg subprocess filter graph cannot efficiently seek backwards in
place. Backward frames must come from the bounded LRU or a new process;
the *reused decoder* refers to one open forward FFmpeg output session,
not a new reusable libavcodec C# binding. The native path already uses
persistent libavcodec/D3D11VA decoders. Reverse lookbehind is never a prerequisite to displaying its target,
but can be skipped under busy decoder/refiner conditions. The software
still cache remains fixed 960×540; 1080p/4K
inspection is rendered separately after the cursor settles. Audio
scrubbing with pitched snippets, bidirectional decode pre-roll, and
hardware-specific cache scheduling may be considered later.
