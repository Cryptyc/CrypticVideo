# PR 7 — GPU-native render-in-place (initial implementation)

## Enable and use

On Windows with the optional native D3D11VA compositor installed, set
`CRYPTICVIDEO_EXPERIMENTAL_GPU_PRERENDER=1` before starting the editor.
Use Workflow → Render in Place as usual. The default remains software.
The existing manual cache generates a 960×540 playback tile and, if requested,
a separate full-HD or 4K inspection tile. Edits remain non-destructive.

The GPU-preferred cache policy has a separate versioned namespace from old
software-only tiles. A tile under this policy can be a validated native result
or canonical software fallback; the key does **not** certify GPU execution.
Profiler counters and fallback diagnostics report native attempts in the
current session. Retry after deleting/revalidating relevant cache files when
qualifying a different driver or native library version.

## Pipeline

* Build from an immutable, canonical visible-video slice, using original
  sources at HD/4K and respecting the existing preview proxy policy.
* Restrict native candidates to aligned Rec.709 video, static supported
  effects, no pre-roll, no nested sequences or stills, and no proxy or
  clock-sensitive inputs. Probe actual stream format/cadence and build the
  authoritative HLSL plan. Unsupported native stages are handled by FFmpeg.
* The isolated native worker reuses the D3D11 compositor for all tile
  frames, reads BGRA once per frame, and streams to a lossless FFV1 encoder.
  The native worker has per-exchange deadlines; the child encoder inherits
  the editor job and one scheduled lease. No native ABI change.
* Reject incomplete frame counts, failed encodes or disk-limit violations.
  Compare first/middle/last decoded frames with the software graph at
  960×540 using existing native RGB tolerances plus exact sampled alpha.
  Reject and delete failed candidates before software fallback.
* Existing pre/post source fingerprints, manual-generation checks, budget,
  foreground preemption, viewer bypass and atomic publication remain in force.

## Qualification

Ordinary PlaybackEffectsChecks includes policy/protocol/sample tests.
Run the required-native smoke on Windows with tagged, moving 1080p30 SDR
video (at least one second):

```powershell
dotnet run --project tests/PlaybackEffectsChecks -p:BundleFFmpeg=false -- --native-prerender-smoke C:\media\fixture.mp4
```

Ensure the optional native DLL and pinned FFmpeg tools are available to the
test executable. The smoke requires genuine GPU results, separate 540p,
1080p and 4K tiles, a blur effect, FX bypass and Restore Original. It uses a
distinct cache namespace so software fallback cannot pass qualification.

## Independent alpha-preserving clip rendering (P1)

Select a visible video clip, then Workflow → Render Independent Clip with
Alpha. Pick 540p, HD or 4K, up to 600 real source frames per side and a new
MKV destination. The clip's effects, masks, geometry and clip opacity are
baked over a transparent canvas, without other tracks, track opacity or
audio. The source is never overwritten. Source handles are clamped to
the actual video stream duration (not the longer container/audio duration).
Unknown duration, non-normal blending, nested/adjustment clips, retiming,
clock-dependent effects and animated handles are conservatively rejected.

With the native opt-in, a separate additive alpha-open ABI initializes a
transparent single-source SDR compositor. The HLSL straight-alpha result
is preserved by BGRA FFV1. Unsupported native stages and parity failures
fall back to the transparent software reference. The default viewer and
export remain opaque and unchanged. Transparent FFV1 still requires GPU
readback and CPU encoding; NVENC H264 cannot preserve alpha.

Optionally use the resulting clip intermediate for preview until the next
render edit. Only the video snapshot is substituted, mapping the original
clip body to its leading-handle offset, neutralizing baked effects while
retaining track opacity. Audio, project save, canonical tile rendering and
export remain original. Multiple clip substitutions can coexist for the
current render revision. Source and intermediate read leases prevent
concurrent writers until restore/edit. Workflow → Restore Independent
Clip Previews withdraws them without deleting the output files. This is a
session feature; clip substitution is not persisted across project reopen.
Temporal/clock-dependent sequences do not install preview substitutions.

## Zero-readback opaque GPU playback intermediates (P1)

For explicitly lossy 540p playback tiles, enable both variables before
launching the editor:

```powershell
$env:CRYPTICVIDEO_EXPERIMENTAL_GPU_PRERENDER = "1"
$env:CRYPTICVIDEO_EXPERIMENTAL_GPU_PRERENDER_PLAYBACK = "1"
```

Eligible manual playback tiles use a distinct H264 MP4 namespace and
the existing D3D11 texture → GPU NV12 → NVENC encoder (no frame readback
in that encode loop). The isolated worker enforces frame/PTS, disk,
profile, sampled parity and cancellation boundaries. HD and 4K inspection
remain FFV1. Unsupported candidates remain lossless software tiles;
failed NVENC or parity jobs are reported as failed and use live preview.
Disable the playback variable to return to the lossless policy.

For a short, fully covered sequence (at most four 180-frame tiles) with
all native H264 tiles ready, choose Workflow → Toggle GPU Pre-render
Playback. The editor acquires read leases, revalidates source digests
and media properties, builds a native plan and hands over the existing
D3D11 viewer with the original audio-master clock. No FFmpeg video
composite runs on that GPU-first playback path. Integer frame boundaries
choose tiles. Restore, edit, bypass, cache clear, invalidation or a native
failure withdraws the plan. Choose the same command to leave cached GPU
playback. This first implementation does not dynamically switch between
arbitrary rendered/live regions in a long timeline.

## Additional qualification

The ordinary headless contract suite checks alpha graph output, real
source-handle clamping, isolated video-only substitution, body offset and
protocol separation. On Windows with the rebuilt native runtime and a
supported NVIDIA NVENC device, run:

```powershell
dotnet run --project tests/PlaybackEffectsChecks -p:BundleFFmpeg=false -- --native-prerender-p1-smoke C:\media\fixture.mp4
```

The required-native smoke exercises alpha preservation with clip opacity,
real source handles, a native NVENC tile, hardware decode of the completed
cache and generation/bypass invalidation. It cannot qualify software
fallback. The original required FFV1 smoke remains available.

## Remaining limitations

The P1 feature areas now have working code paths but hardware/build
qualification remains outstanding. Native alpha supports the conservative
single-video SDR subset; the rest uses software or is rejected. Arbitrary
long or partially cached sequences still need rolling GPU plan handover.
Transparent/lossless FFV1 cannot use the opaque NVENC path; it retains
readback and CPU encoding/decoding. Source handles are rendered into the
file but edits withdraw the session substitution rather than extending it
automatically. Independent clip mappings are session-scoped. HDR/10-bit
intermediates, persistent driver-specific identity, and measured throughput
remain P2. Sampled parity is not exhaustive certification. No CI changes.

### Windows rolling viewer lifecycle qualification

Rebuild the optional native decoder before running the viewer harness:

```powershell
dotnet build -p:BuildNativeGpuDecoder=true
dotnet run --no-build -- --rolling-viewer-smoke "C:\Media\tagged-1080p30-sdr.mp4"
```

Use a tagged, unrotated, 16:9 1080p30 SDR video of at least two seconds with an audio stream, a usable Windows audio endpoint and a D3D11-capable Avalonia backend. The opt-in harness opens a real viewer window, renders a real manual H264 cache tile and installs its validated NativeCachePlayback schedule, checks stale still withdrawal, cancellation of a pending decoder open, export withdrawal of a completed reservation, actual preview-tier resize, shutdown during superseded resize, a single stalled paused render with no later frame request, a deliberately stalled presentation fence, safe quarantine and reset, and the real audio-master preview player across native and software spans. It returns nonzero and writes the diagnostic log on failure. The existing `--native-prerender-p1-smoke` console mode separately checks native cache tiles, reclaimed same-topology decoder transfer, strict 60 fps source PTS in playback and scrub, retirement ownership contracts and pixel-exact PNG output. Neither test silently qualifies a missing GPU runtime.

Lookahead now holds admission until the private session is transferred or disposed, prepares the upcoming boundary frame, and preserves the verified decoder cursor during a private transfer. Normal idle-pool reuse still resets the cursor. Software handover has a bounded wait; an unresponsive driver session remains quarantined with its source leases intact, and native restart is refused until actual retirement. A permanently hung driver may require restarting the editor; forcing disposal would violate native texture ownership. This is not a claim that real Windows device-loss recovery or uninterrupted hardware playback has passed: run the qualification on the target Windows GPU.

The compositor ABI is now **20**: rebuild the optional native DLL. Cached source decoding uses an explicit strict-PTS flag distinct from temporal-effect history. An independent 200 ms dispatcher watchdog supervises in-flight render/trim/scope work and decoder preparation (five-second limit) and pending presentation fences (three-second limit), even on a single paused seek. Startup, reset, resize and shutdown use a common operation identity. A failed retirement retains cache read leases until process exit; the viewer harness deliberately injects this failure last and verifies the real tile remains locked, so that run may leave its temporary cache folder for removal after exit. The harness uses deterministic simulated faults, not physical device removal.

Explicit render requests now withdraw lookahead reservations, which also expire after three seconds of unused readiness. Decoder transfer cleanup runs separately from native frame rendering and retains admission until actual close; retirement joins both tasks. Paused frames are submitted to a separate drawing surface and only the latest epoch can publish it. The viewer qualification requires presentation from every real native span, including cached H264, and observes the actual audio endpoint sample position with zero PCM underruns. The test exercises superseded startup/resize at the real surface boundary; complete editor project-edit interaction and physical GPU removal still require Windows qualification.

### Reservation failure recovery

All decoder reservation closes (failed preparation, cancellation, unused lookahead and transferred reservations) acknowledge ownership through the same admission retirement path. An independent scheduler timer bounds the total reservation lifetime to 12 seconds, or five seconds from cancellation/retirement. On failure or expiry the scheduler releases its logical reservation slot, permanently quarantines new native/hardware work in the editor process, and permits compatible software rendering and proxy jobs to proceed. The actual pending native operation, drawing surfaces and rolling cache leases are not forcibly freed. Foreground export holds its admission lease and waits for confirmed withdrawal or quarantine before selecting a backend. Successful late retirement releases the actual resources but does not reset the quarantine. Restart the editor to enable native work again. Explicit hardware-only delivery and previously planned native-only H264 tiles fail with the quarantine reason rather than publishing software data under a GPU identity. New eligible software cache plans and automatic exports use their normal CPU paths. Tests exercise successful, faulted and stalled reservation retirement on isolated scheduler instances. Windows driver execution remains unqualified.

### Span-selective playback and decoder-only lookahead (ABI 21)

The active compositor retirement fence is now registered with process-wide workload admission before the UI withdrawal completes. Pending retirement blocks new native allocations and backend selection. If the fence faults or remains pending for twelve seconds, the same process-lifetime GPU quarantine permits software jobs and rejects further hardware allocations; actual native/cache ownership is retained until safe retirement. The UI withdrawal remains bounded separately. Successful retirement restores native eligibility unless quarantine was already latched.

Hybrid playback uses a single audio-master generation and a bounded video queue of either native timestamp tokens or software BGRA frames. The producer consults the immutable rolling span schedule and clips software render windows and cache reads at its exact frame boundaries. Native spans allocate no CPU video buffers and launch no duplicate FFmpeg video composite. The existing GPU-first failure recovery restarts ordinary software playback if native eligibility is lost. The viewer qualification counts software frames at the producer (including frames later dropped by the audio clock) and requires exact fallback-span coverage, native presentation in each native span, and device-clock continuity. This removes duplicate video work; it does not yet establish measured transition latency on Windows hardware.

Lookahead now uses a decoder-only native reservation with at most four persistent decoder handles, a conservative aggregate 1 GiB decoder estimate cap and the existing per-decoder adapter budget checks. It opens/predecodes the boundary source frames on the decoder's own device, returns its output key to zero and preserves the cursor for handoff. It does not allocate a secondary compositor device, HLSL pipeline, scope buffers or output texture ring. The active compositor imports the reserved decoder texture only at transfer. Decoder identity, adapter, dimensions, health and fences are checked before adoption; cancellation and retirement use the existing ownership policy. Cold open remains the fallback if a reservation cannot be prepared or matched. Rebuild the native DLL with **ABI 21** before testing. The older compositor-to-compositor transfer API remains available for compatibility, but production lookahead uses the decoder-only path.
