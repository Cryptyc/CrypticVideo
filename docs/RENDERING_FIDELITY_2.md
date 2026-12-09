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
| Fractional rates | 24000/1001 and 30000/1001 sources on 60000/1001 timeline, fractional source trims |
| Fractional downsample | 30000/1001 source on 24000/1001 timeline |
| Mixed-rate nested | 30000/1001 child on 60000/1001 parent |
| Known mask/wipe | Independently authored gray/white source patches, tracked visibility and clip boundaries |
| PQ | 10-bit PQ source + SDR overlay, tone-mapped preview, HEVC delivery |
| HLG | 10-bit HLG source + SDR overlay, tone-mapped preview, HEVC delivery |

Fixtures are generated locally with moving test patterns; each run uses a unique output folder. Reports retain project, delivery and source fixtures for investigation. A summary and per-scene report record exact requested indices, SHA-256, independent unencoded reference/preview/encoded delivery errors, reload equality, frame count/rate, colour signalling and A/V endpoint measurements. Error paths write failure receipts and return nonzero. A native baseline without all requested actual captures cannot pass. Native comparison is intentionally not required for the advanced software scenes; existing native renderer support is unchanged.

Eight sampled timeline frame indices per scene include cut and transition boundaries (not every frame). Delivery is decoded sequentially by ordinal, not approximate seek. HDR is compared in tone-mapped Rec.709 BGRA; the actual HEVC stream must have the correct 10-bit format, transfer, matrix, primaries and range. HDR delivery is additionally compared against the actual unencoded HDR export graph as planar YUV420p10le, separately gating Y, Cb and Cr code values (provisional MAE ≤12, P95 ≤50). It does not measure physical HDR monitor presentation. Every decoded video frame must also have a strictly increasing presentation timestamp within one container timebase tick of the exact rational timeline clock. The provisional encoded limit is MAE ≤10, P95 ≤35, >30 channel delta pixels ≤10%; the pre-encode comparison retains MAE ≤3, P95 ≤10, severe ≤2%. No thresholds have been calibrated on Windows hardware yet.

The short audio scenes check stream start/end within one AAC packet (1024/48000 seconds). Stereo fixtures also contain different tones and time-coded on/off markers in each channel. Decoded PCM is checked against original media for correlation, gain, leakage and onset/end (25 ms tolerance); this is not evidence of zero long-run cumulative drift. The matrix forces the production still decoder's Full quality tier (adaptive downscaling would invalidate the pixel comparison). The reference uses the actual export input assembly, preserves sparse frame timestamps and never substitutes proxies. Reloaded source identities must match, and every sampled generated pattern must contain nonuniform content; matching black frames are not a pass. The native baseline also requires its independent software audit to pass. The matrix compares paused original-media pixels and project round-trip determinism, not actual Avalonia stale-frame publication, GPU memory residency or cross-vendor equivalence. The latter require separate live stress, hardware and long-duration measurements; PR1 validation remains independently required. Node compositing and OpenFX are out of scope.

## Additional review gates

- Fractional clocks quantise clip-local PTS on the rational destination grid before fps conversion. Nested references, actual fixed-30fps proxies and detected variable source cadence select the stable path. Import samples up to 128 video packets at the beginning and (for longer media) near the midpoint; nominal/average disagreement or observed irregular cadence triggers it. Sampling is bounded to eight seconds and cannot prove full-file CFR. Unknown/legacy evidence remains explicit and uses the metadata fallback.
- Original mixed-rate or detected VFR media is refused by the native preview plan until phase-equivalent native sampling is implemented; FFmpeg preparation or software is used instead. Native export also rejects detected VFR. This is a deliberate safety fallback, not native parity certification for those clips.
- Each BGRA comparison (including native readback in the V2 audit) also gates 8×6 local tiles (provisional mean ≤2× global limit, severe pixel percentage ≤3× global limit + 2 points). Failed tiles produce amplified RGB PPM diff maps. Known mask patches check independent expected visible/hidden values; temporal history must differ from its effect-free reference.
- HDR fixtures directly author a 10-bit limited-range code ramp, high-luminance moving patches and distinct chroma regions. Frame-zero ramp and patch values must remain within 32 code values of independent expectations, before and after encoding; physical luminance is not measured.
- Cold still latency and an eight-frame bounded burst versus independent cold seeks are reported. Adjacent frames use the existing production burst/scrub decoder rather than separate lead-in decoding. Performance timings are diagnostic pending Windows calibration.
- Summary records app, FFmpeg, ffprobe and staged native DLL SHA-256 hashes, process architecture, renderer configuration and Windows adapter/driver inventory. The required native baseline also records the actual D3D11 compositor adapter identity; an old native module without the diagnostic export cannot pass this new gate. DXGI driver version may be unavailable on some drivers and is reported as null; inventory is not a claim that every adapter was used.
