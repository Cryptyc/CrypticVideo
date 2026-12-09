# PR3 — Rendering fidelity 2.0

The opt-in matrix extends (does not replace) the original eight-scene SDR GPU audit. It exercises actual production still decode, unsliced export reference graphs, actual software MP4 delivery, decoded pixels and project serialization. It is intentionally not run during playback or CI.

## Run on Windows

Build the managed application and native GPU module as described in [Rendering fidelity parity](RENDERING_FIDELITY_PARITY.md). Set CRYPTICVIDEO_FFMPEG_DIR to the folder containing the pinned ffmpeg.exe and ffprobe.exe. From the repo root:

```powershell
.\scripts\Test-RenderingFidelityV2.ps1 -Output C:\Bench\Fidelity
```

For a software-only developer run use -SoftwareOnly. It never produces a native acceptance status. Run the original Test-RenderingFidelity.ps1 separately for the eight required SDR native scenes. No workflows added.

| Scene | Coverage |
| --- | --- |
| SDR baseline | native baseline (required by default), decoded video and audio endpoints |
| Temporal history | motion trails + shutter blur and backward seeks |
| Tracked mask wipe | moving ellipse, entry/exit and wipe boundaries |
| Mixed rates | 24/60 fps sources, 60000/1001 timeline, cut and fractional source offset |
| Nested | 30000/1001 parent and nested sequence, overlay |
| PQ | 10-bit PQ source + SDR overlay, tone-mapped preview, HEVC delivery |
| HLG | 10-bit HLG source + SDR overlay, tone-mapped preview, HEVC delivery |

Fixtures are generated locally with moving test patterns; each run uses a unique output folder. Reports retain project, delivery and source fixtures for investigation. A summary and per-scene report record exact requested indices, SHA-256, independent unencoded reference/preview/encoded delivery errors, reload equality, frame count/rate, colour signalling and A/V endpoint measurements. Error paths write failure receipts and return nonzero. A native baseline without all requested actual captures cannot pass. Native comparison is intentionally not required for the advanced software scenes; existing native renderer support is unchanged.

Eight sampled timeline frame indices per scene include cut and transition boundaries (not every frame). Delivery is decoded sequentially by ordinal, not approximate seek. HDR is compared in tone-mapped Rec.709 BGRA; the actual HEVC stream must have the correct 10-bit format, transfer, matrix, primaries and range. HDR delivery is additionally compared against the actual unencoded HDR export graph as planar YUV420p10le, separately gating Y, Cb and Cr code values (provisional MAE ≤12, P95 ≤50). It does not measure physical HDR monitor presentation. Every decoded video frame must also have a strictly increasing presentation timestamp within one container timebase tick of the exact rational timeline clock. The provisional encoded limit is MAE ≤10, P95 ≤35, >30 channel delta pixels ≤10%; the pre-encode comparison retains MAE ≤3, P95 ≤10, severe ≤2%. No thresholds have been calibrated on Windows hardware yet.

The short audio scenes check stream start/end within one AAC packet (1024/48000 seconds); this is not evidence of zero long-run cumulative drift. The matrix forces the production still decoder's Full quality tier (adaptive downscaling would invalidate the pixel comparison). The reference uses the actual export input assembly, preserves sparse frame timestamps and never substitutes proxies. Reloaded source identities must match, and every sampled generated pattern must contain nonuniform content; matching black frames are not a pass. The native baseline also requires its independent software audit to pass. The matrix compares paused original-media pixels and project round-trip determinism, not actual Avalonia stale-frame publication, GPU memory residency or cross-vendor equivalence. The latter require separate live stress, hardware and long-duration measurements; PR1 validation remains independently required. Node compositing and OpenFX are out of scope.
