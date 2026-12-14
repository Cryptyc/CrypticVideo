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

## Remaining PR7 work / limitations

This is an opt-in first stage, not complete roadmap delivery. The existing
opaque timeline composite remains the unit of rendering, not an independent
clip/effect intermediate with transparent alpha. Existing handles are timeline
context, not source media beyond edits. Native GPU display still hands over
to software cached playback; FFV1 is lossless but CPU encoded/decoded and
the offscreen worker currently reads back pixels. There is no zero-copy
encoder, GPU intermediate playback, HDR/alpha-preserving clip intermediate,
or native export substitution. Sampled, downscaled comparisons cannot
certify every pixel or frame, nor certify cross-driver cache identity.
Worker process trees, disk exhaustion, cancellation, driver fault recovery,
quality and performance need real Windows qualification. No CI changes.
