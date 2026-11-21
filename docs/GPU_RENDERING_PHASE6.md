# Phase 6 — GPU-first timeline playback (Windows)

## What changed

When the **GPU FX: On** native HLSL plan is eligible and installed, playing a
sequence now uses the **same continuous audio-master presentation scheduler**
as the existing FFmpeg player, but submits **timestamp-only frame deadlines**
to the persistent D3D11VA/HLSL compositor.

- **No duplicate FFmpeg video subprocess** on the GPU-first path. The native
  compositor owns up to four persistent D3D11VA decoders and composites onto
  its bounded three-slot shared DXGI output pool. No CPU BGRA decoded frame,
  FFmpeg software video compositor or CPU-to-Avalonia pixel copy is required
  for those frame deadlines.
- **One audio clock:** the existing FFmpeg audio filter graph still mixes
  linked audio, independent audio tracks, effects and automation to PCM.
  WaveOut's played-sample position (or the existing monotonic fallback for
  truly silent/device-unavailable timelines) drives both GPU and software
  modes. GPU busy frames are dropped rather than extending the audio clock.
- **No unbounded frame queue:** the producer emits just rational-timebase
  timestamps into the existing bounded channel. Each clock deadline admits
  at most one GPU render. Unlike the CPU preview, no ArrayPool BGRA frame is
  allocated or returned for GPU-first deadlines.
- **GPU-only paused scrubs:** frame-stepping and seeking request the native
  compositor directly. Busy seeks coalesce to the **latest one** on a bounded
  25ms retry, rather than launching new software FFmpeg still renderers.
  Starting realtime playback cancels any older pending still request.
- **Failure recovery:** GPU render/interop failures, a hung render worker
  (5s), or a fully stalled GPU texture pool (3s) shut off the native overlay
  and restart the complete FFmpeg video/audio path. An unsupported, offline,
  edited, incompatible, wrong-project or wrong-proxy plan is rejected.
  Device-loss and resize use the pre-existing native resource teardown and
  GPU surface recreation; lost surfaces never get reused as valid frames.
- **No default rendering or export change:** when GPU FX is Off, there is
  no native decoder/interop, or a graph is incompatible, playback uses
  precisely the previous FFmpeg compositor. Export and full colour management
  remain on the established production FFmpeg render graph.

GPU-first is **opt-in via GPU FX**. The older **Native GPU: On** single-source
Phase 3 experimental overlay remains a separate diagnostic path, still using
its original software video clock. Likewise **Advanced: Prepare GPU** is
explicitly a hybrid pre-render using FFmpeg before GPU display, not native
real-time HDR/nested render parity.

### Prerequisites

Windows 10/11 x64, .NET 10, Visual Studio 2026 (or 2022) C++ workload/CMake,
a compatible D3D11 driver and the optional FFmpeg 9.0.2 shared SDK:

```powershell
dotnet build CrypticVideo.csproj -c Debug -p:BuildNativeGpuDecoder=true
dotnet run --project CrypticVideo.csproj -c Debug --no-build
```

Open a supported SDR 16:9 timeline (up to 12 eligible ordered native stages,
four native video sources, including supported colour/effects, masks, titles,
adjustments and transitions), disable proxy substitution for the initial
comparison, click **GPU FX: On**, then **Play**. The viewer detail now
identifies **GPU-first • D3D11VA/HLSL • audio master • no CPU video pipe**.

Phase 6 uses the Phase 5 bounded native GPU plan. Unsupported effects, HDR
PQ/HLG, complex nested sequences, ineligible source layouts, missing
media or native driver/ABI failures still use software. The viewer's D3D11
output is currently **capped at 1920×1080**, even when the decoded media is
3840×2160; the source decoding/compositing workload can be 4K, but this PR
does not promise a 4K monitoring surface or HDR GPU export.

## Local regression harness (not CI)

```powershell
dotnet run -c Debug --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj
```

The existing headless checks now include rational 4K/60 / 59.94 frame
scheduling, strict native plan freshness, and 10,000 seek timestamp
roundtrips. They cannot prove the GPU hardware path or rendered pixel parity.

## Repeatable 4K/60 multi-layer benchmark

Generate deterministic, moving **two-source 4K/60 H.264** media and a
matching 48kHz audio source. The optional switch does not change the
existing Phase 0 fixtures and will not overwrite files unless `-Force`
is specified:

```powershell
.\scripts\Generate-RenderBenchmarkMedia.ps1 -GpuFirst4k60 -Ffmpeg ".\bin\Debug\net10.0\ffmpeg\ffmpeg.exe"
```

Create and **save** a 3840×2160, 60fps Rec.709 SDR sequence with:
- V1: `phase6-a-4k60.mp4` from 0 to 6 seconds, with its linked dialogue audio.
- V2: `phase6-b-4k60.mp4` from 0 to 6 seconds at 70% opacity.
- Optional V3: one supported title or adjustment layer (avoid unsupported
  compositing combinations to keep GPU FX eligible).
- Proxy Off, background render cache Off. Keep output monitor dimensions,
  sources, source hashes, playback position, effects, audio, GPU driver,
  system power settings and system workload unchanged for both modes.

In **Options → GPU Rendering Diagnostics & Benchmarks**, **clear/reset live
measurements** just before playback, measure the same 6-second interval
multiple times after one warm-up, and record:

| Metric | FFmpeg baseline (GPU FX Off) | GPU-first (GPU FX On) |
| --- | --- | --- |
| Playback presented/dropped and maximum lateness | Record | Record |
| Median/p95 per-frame delivery and native compositor wall time | Record available stages | Record GPU-first and HLSL stages |
| Editor CPU usage and process working set | Record | Record |
| FFmpeg child process starts and CPU time | Video+audio (unless silent) | Audio only for eligible live playback |
| GPU engine activity and dedicated-memory usage | When available | When available |
| Source-accurate image, audio timing and export parity | Verify | Verify |

**Do not compare the Phase 0 offline software benchmark with GPU-first**:
the offline benchmark intentionally excludes the GPU texture presenter and
the real audio clock. GPU kernel times remain **N/A** until the renderer
uses D3D11 GPU timestamp/disjoint queries; native render wall time is not a
kernel measurement. This PR includes fixtures and instrumentation hooks,
**not measured performance numbers**. Repeat testing on Intel/AMD/NVIDIA
GPU hardware before claiming speedups.

## Manual reliability checklist (Windows)

1. Verify default `dotnet build` / editor playback works without the
   native module. It must not attempt GPU-first or show GPU texture overlays.
2. Enable GPU FX on an eligible SDR single-source timeline, play and inspect
   diagnostics. It must not launch a parallel FFmpeg *video* compositor; mixed
   audio remains audible and controls still follow the audio clock.
3. Repeat at 60 and 59.94fps with two 4K sources, opacity and one eligible
   adjustment layer. Verify layer order, timecode, late/dropped-frame telemetry
   and a bounded native output pool.
4. Pause, step one frame in each direction and rapidly scrub back and forth.
   The newest requested frame must eventually be displayed; a stale paused
   seek must not arrive during new realtime playback.
5. Pause and resume at arbitrary timeline times with dialogue. Check lipsync,
   video-only stopwatch fallback, and the last PCM tail.
6. Toggle GPU FX Off/On during playback and check software/GPU backends
   actually restart rather than leaving an old video worker running.
7. Change a transform, effect, title, mask, audio level or track state while
   GPU-first is active. Confirm the old immutable plan is invalidated and
   full FFmpeg fallback reproduces the edit before choosing a new native plan.
8. Toggle Proxy Off/Auto and complete a proxy while playback is active.
   Confirm the old native source is hidden and no stale GPU image overlays
   a fresh software composite.
9. Trigger **Reset GPU HLSL Compositor** during playback; stress resize,
   DPI and repeatedly seek to the end. Confirm no stray deferred still
   request, GPU memory explosion or duplicate audio device.
10. Use **Simulate GPU Compositor Loss**. Playback should fail closed to
    FFmpeg video+audio (native GPU was the sole video producer) without
    freezing or requiring an application restart.
11. Test an unsupported graph, HDR source, off-screen clip, offline file,
    driver with no hardware decoder and remote/virtual GPU. Check explicit
    software fallback and unchanged export output.
12. Export the same timeline from both modes. Ensure output colour, audio,
    effects and frame timing are governed by the unchanged FFmpeg export
    pipeline. Verify no leftover native processes after closing the app.

No CI workflow, default build check or native-DLL requirement has been added.
Hardware, driver, audio-device, Avalonia runtime, actual 4K performance,
pixel equivalence and soak testing require a Windows workstation.
