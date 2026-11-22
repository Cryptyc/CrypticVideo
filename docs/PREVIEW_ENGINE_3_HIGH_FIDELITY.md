# Preview Engine 3.0 — High-Fidelity Monitoring (PR 1)

This change is intentionally limited to **preview**. It does not alter export
settings, the production FFmpeg render path, the lossless FFV1 cache, project
files, audio mixing, or the realtime 960×540 BGRA software-frame contract.

## Monitoring quality

The preview button cycles through:

| Mode | Realtime software | Native GPU output | Paused FFmpeg monitoring |
| --- | --- | --- | --- |
| **Auto** | Adaptive 960×540 or internally 640×360 | Viewer-aware 540p/1080p/1440p/4K, with measured drop-pressure affecting subsequent starts | Original media, up to 4K |
| **Balanced** | 960×540 | Up to 1080p | Original media, up to 1080p |
| **Full** | 960×540 | Up to sequence resolution, capped at 4K UHD | Original media, up to 4K |
| **Fast** | Internally 640×360, displayed at 960×540 | 960×540 | No extra high-quality pass |

GPU-first remains **opt-in via GPU FX** and SDR/16:9 only. Unsupported effects,
devices, HDR, or nested graphs retain their existing FFmpeg fallback.
The explicit "Advanced: Prepare GPU" hybrid mode is still generated at 960×540:
its display output is deliberately not labelled as a native 4K render.

A full-quality paused software frame is rendered from the **original media**,
not the active editing proxy, with the established FFmpeg graph. The low-res
cached/burst frame appears first while a separate render is debounced by 220ms.
At most one full-quality render is in progress per editor, sharing the existing
still-decoder gate. Rapid seeks cancel old work, and project/proxy revisions
plus the exact requested frame guard against stale presentation. High-res pixels
are held in only one preview bitmap, never inserted into the 960×540 LRU cache.

HD 720p timelines stay at 1280×720 rather than being needlessly upscaled.

Native D3D11VA/HLSL texture output now permits even dimensions up to
3840×2160. Its existing three-texture shared-output pool remains bounded,
with normal device-loss and allocation-failure fallback. GPU mode switches
and paused-to-play transitions apply a changed texture size **before**
the realtime mixed-audio clock starts. Preview pressure measurements are
remembered for later output-size decisions, rather than tearing down a live
GPU render graph on every frame drop.

### Restrictions and performance implications

- Paused full-resolution stills can be more expensive than the realtime
  image; larger frames require more decoding time and temporary memory.
- Full-quality monitoring is still 8-bit SDR BGRA. This is **not** a native
  HDR output or an assertion of GPU-to-export pixel parity.
- Software realtime playback is deliberately unchanged at 960×540 to
  preserve bounded queues and existing audio/video timing. Raising that
  realtime resolution is a separate architecture and performance project.
- GPU display quality depends on the source and D3D11 video-processor
  support. Unsupported hardware or memory exhaustion must fall back safely.
- Aspect ratios outside 16:9 retain their established FFmpeg letterboxing.
  Native GPU FX has never been eligible for non-16:9 sequences.
- This change does not introduce pixel-perfect zoom or a separate
  output-monitor window.

## Manual Windows acceptance checklist

Build on Windows 10/11 with the current pinned FFmpeg installation. For native
output, build with the optional GPU module:

```powershell
dotnet build CrypticVideo.csproj -c Debug -p:BuildNativeGpuDecoder=true
dotnet run --project CrypticVideo.csproj -c Debug --no-build
dotnet run -c Debug --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj
```

1. Load a 4K, 16:9 source, turn GPU FX **off**, choose Auto, seek to an
   uncached frame. Verify the 960×540 frame appears quickly, then a sharp
   original-media 3840×2160 still replaces it after seeking stops.
2. Select Balanced: the paused still must be 1920×1080. Select Fast: there
   must be no separate high-resolution still render. Full restores 4K
   stills. Restart the application to verify the saved selection.
3. Rapidly scrub, step backwards/forwards, change an effect, toggle proxies
   and open a different project. No old high-quality frame may appear after
   the latest request. Playback must immediately return to the usual
   960×540 image path and clear the large temporary bitmap.
4. With GPU FX on for an eligible 4K/60 SDR timeline, use Full while paused,
   then press Play. Verify the GPU texture path renders at up to 4K, does not
   start a duplicate FFmpeg video pipe, and the soundcard does not restart
   merely because the quality is reduced for realtime monitoring.
5. Repeat with Auto and Balanced and resize the viewer. Verify native GPU
   surface-size changes, no stale overlays, and an exact paused seek after
   each rebuild. Monitor dropped frames and latency.
6. Test 1080p, portrait and square sequence settings with software preview.
   Confirm the same content and crop as final export, with correct
   letterboxing. Do not test native GPU FX for non-16:9 sequences.
7. Use multiple effects, titles, adjustment layers, missing media, simulated
   GPU loss and unsupported native plans. Confirm software fallback remains
   available and no application restart is required.
8. Compare export, audio samples, timeline frame stepping, proxies and
   lossless cache files before/after changing preview quality. None of their
   formats, sample clocks or content should change.

This PR adds local checks but **no CI workflow or automatic build checks**.
Device-dependent UHD texture import, performance and picture fidelity must be
tested on an actual Windows GPU; they are not claimed validated headlessly.
