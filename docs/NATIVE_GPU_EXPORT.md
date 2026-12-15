# PR 8 — Native GPU export 2.0 (experimental Windows path)

The previous NVIDIA-only native delivery path is extended to select the encoder on the compositor's actual DXGI adapter: NVIDIA NVENC, AMD AMF, or Intel Quick Sync. H.264 and HEVC use same-device D3D11 video processor conversion; Quick Sync derives a device and frame context from D3D11 and requests direct hardware mapping. No CPU video-frame transfer is introduced in the encoding loop. The worker reports the selected backend only after successful encoder initialization. Older export ABI 2–7 libraries fall back (preview ABI is unchanged).

MP4 stereo and 5.1 AAC delivery use the existing audio graph. The final stream-copy mux and independent metadata gate check channel count and surround layout. Native HDR remains separately opted in, subject to driver support and existing metadata/parity gates. Unsupported combinations fall back to the established FFmpeg coordinator. No default opt-in change.

## Validation status

Code changes are experimental until Windows managed/native builds and hardware tests pass on NVIDIA, AMD and Intel. Test both codecs, 1080p/4K, fractional frame rates, 5.1 channel identity, SDR/PQ/HLG, cancellation, stale DLLs and hybrid systems. The native smoke tests stereo and 5.1 for both codecs, reports the real backend and rejects fallback. Set `CRYPTICVIDEO_NATIVE_EXPORT_EXPECT_BACKEND` to `nvenc`, `qsv` or `amf` on each hardware test machine to assert the intended adapter. Measure total wall time including parity validation, video engine activity, CPU transfers and VRAM before claiming speed improvements. Direct mapping may fail on older Intel runtimes; the existing fallback remains authoritative.

## Original architecture and acceptance matrix

### Original NVIDIA implementation

## What this changes

The existing FFmpeg exporter is still the production default. An explicitly opted-in foreground export may execute the same immutable typed video plan used by the native HLSL viewer, without downloading decoded or composited video frames to system memory:

1. Original-media D3D11VA decoders and the HLSL compositor execute each exact rational timeline frame in order at **delivery resolution** (not the 960x540 preview).
2. A D3D11 video processor converts the keyed BGRA8 texture to limited-range Rec.709 NV12 on the **same D3D11 device**. The compositor fences the conversion before recycling its output key. Encoder-owned NV12 textures remain independent of the three viewer-compatible output slots.
3. The pinned FFmpeg 9 shared runtime feeds D3D11 hardware frames directly to **NVIDIA NVENC** (H.264 or HEVC). Lookahead and B-frames are disabled; the encoder surface count is bounded. The native MP4 muxer writes a temporary video-only file. Every frame index is submitted exactly once; busy frames are retried, not dropped. Packet timestamps are rescaled from the exact rational timebase.
4. The existing FFmpeg audio-only graph mixes the same prepared VST3 clips, track buses, automation and master effects as production export, encodes AAC and stream-copies the native video into a second temporary MP4 with faststart. It never re-encodes native video.
5. An independent FFprobe check requires the requested codec, one video stream, expected audio presence, dimensions, YUV420p, exact rational rate/count, duration/start and limited-range Rec.709 metadata. Up to 32 decoded delivery frames at actual output resolution are compared with the production FFmpeg graph, covering the beginning, middle, end, edit boundaries, fade midpoints and clip keyframes. Plans exceeding this budget fall back before encoding. Reference frames are staged in an automatically deleted scratch file; only two full-resolution pixel buffers are retained. Only after both gates pass is the destination replaced.

If a capability, render, encoder, mux, metadata or sampled parity check fails, delete temporary files and retry the existing FFmpeg hardware/software policy. Cancellation propagates rather than retrying; it must leave an existing destination intact. The UI reports native D3D11/HLSL separately from CUDA-assisted and CPU compositing.

The export-only native entry points now require additive ABI 2 (strict source timestamps). Existing compositor ABI-7 DLLs still support preview, but older export ABI-1 DLLs cannot enter native export. The editor launches a headless copy of itself using a bounded request/acknowledgement pipe; only paths, exact source timestamps and HLSL uniforms cross the process boundary. Open, frame, finish and disposal are supervised, with 45-second operation deadlines and process termination on cancellation or timeout. No default build dependency, workflow or CI change.

## Scope and known limitations

- Windows, rebuilt optional native GPU DLL and its pinned FFmpeg shared runtime; same-device NVENC support required. AMD/Intel and incompatible multi-adapter configurations use the existing exporter (which may still use hardware encoding). This is **not** a claim of cross-vendor zero-copy encoding.
- Foreground Automatic / Hardware only MP4, H.264 or HEVC, 8-bit Rec.709 SDR, frame-aligned standard frame rates, even 16:9 output up to 3840x2160. Source video must be unrotated, original-media, SDR, at sequence cadence. All video edits, source in-points and durations must be frame-aligned. Every requested source frame must have a real PTS matching its rational request within stream timebase quantization (capped at 2 ms); missing, early/late, ambiguous-stream or mismatched-origin frames reject native export. Non-square pixels and non-8-bit frames reject the path. Windows read-sharing leases prevent source edits/replacement during native encoding, audio mux and validation.
- Existing native plan limits and unsupported effects still apply. Nested, proxy, remapped, high-bit-depth/HDR, incompatible effects and other professional deliveries retain FFmpeg. Manual/Software only encoding choices, background jobs, two-pass and subtitle delivery are untouched.
- Native encoding avoids CPU video frame transfers in its main loop; audio, encoded packets, metadata and **bounded decoded parity samples** still use CPU memory. No performance numbers have been measured.
- A passing runtime gate samples the whole delivery and important edit points, **not** every frame, preview/display, chroma precision, full A/V sync or codec quality certification. The reference pass must traverse the full software video graph to reach the final sample, so it can dominate export time; no speedup is promised. A hung or crashing driver is isolated in the worker, which is killed and joined before fallback or staging cleanup. Do not enable by default before the hardware acceptance matrix passes.

## Local validation

On Windows 10/11 with Visual Studio C++ workload, optional native SDK and NVIDIA GPU:

```powershell
dotnet build CrypticVideo.csproj -c Debug -p:BuildNativeGpuDecoder=true
dotnet run -c Debug --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj
```

Headless checks cover eligibility, fractional-frame edit fallback, exact 59.94 frame counts, whole-delivery sample coverage and budget rejection, shared input numbering, audio timing and malformed metadata, and worker protocol serialization and malformed-handshake termination. These do not execute native GPU code.

To opt in for the app session, set:

```powershell
$env:CRYPTICVIDEO_EXPERIMENTAL_NATIVE_GPU_EXPORT = "1"
dotnet run --project CrypticVideo.csproj -c Debug --no-build
```

Unset the variable to return to the unchanged production default. Choose Automatic or Hardware only for an eligible MP4. A successful native export reports **native D3D11/HLSL GPU compositing** and the actual encoder name. A successful ordinary export after rejection is a fallback, not evidence that native worked.

The strict opt-in hardware smoke mode accepts a moving 1080p30 H.264 Rec.709 SDR clip with audio (at least three seconds). Make the optional gpu-native folder available beside the test executable and configure CRYPTICVIDEO_FFMPEG_DIR to the app's FFmpeg executable folder if needed. For example, generate a fixture with:

```powershell
ffmpeg -f lavfi -i "testsrc2=size=1920x1080:rate=30" -f lavfi -i "sine=frequency=997:sample_rate=48000" -t 4 -c:v libx264 -pix_fmt yuv420p -color_range tv -colorspace bt709 -color_primaries bt709 -color_trc bt709 -c:a aac native-fixture.mp4
dotnet run -c Debug --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj -- --native-export-smoke native-fixture.mp4
```

The smoke requires actual native H.264 and HEVC success (fallback fails the test), tests software-only bypass, and cancels a real native session against an existing destination sentinel. It checks temporary MP4 cleanup. Neither the native build nor hardware smoke has been run in the implementation environment.

### Before enabling by default

- Test 1080p and 4K at 23.976, 25, 29.97, 30, 50, 59.94 and 60 fps, including cuts, source-in offsets, frame-aligned last frames, gaps, multi-layer opacity, titles, transforms, masks, transitions and supported keyframes. Compare decoded full-resolution frames at start, middle, end and every edit boundary to the authoritative FFmpeg path, and compare to preview.
- Test known Rec.709 limited-range colour bars, gradients, chroma patterns and shadow/highlight ramps. Check both codecs and low/high bitrate. Measure A/V sync and audio waveform against FFmpeg for linked and unlinked tracks, mute/solo and VST3.
- Test missing/older DLLs, unsupported NVIDIA encoders, Intel/AMD systems, hybrid adapters, device loss, busy texture pool, canceled mux/validation and destination overwrite failures; ensure no partial file, leaked resource leases or fallback after cancellation.
- Confirm HDR PQ/HLG, 10-bit SDR, non-native effects, nested clips, explicit software/manual choices and professional masters all retain the previous backend.
- Benchmark identical 4K60 two/four-source timelines with the opt-in off/on: wall time including mux/validation, CPU load, GPU copy/decode/3D/encode engines, VRAM peak, and no per-frame CPU video readbacks. Repeat long exports and repeated cancellation; do not report a speedup until measured.

## Implementation boundaries

`NativeGpuExportService` owns eligibility, source leases, staging, audio stream-copy mux and independent validation. `NativeExportWorker` owns the isolated encoder lifetime and bounded frame protocol. `GpuCompositePlan.EvaluateExport` evaluates integer frame boundaries separately from interactive preview. `NativeGpuCompositor` owns the optional managed ABI. `GpuExportEncoder.h` owns D3D11 video processor and pinned FFmpeg encoding/mux resources. `TimelineRenderService` remains the sole export coordinator, retaining its existing candidate list, VST3 preparation, resource admission and FFmpeg fallback.

## Native GPU export 2.0 follow-up

- SDR AV1 MP4 is available through the export and delivery interfaces, with NVENC/QSV/AMF native attempts and same-codec FFmpeg hardware/software candidates. AV1 hardware availability depends on the GPU generation and bundled runtime. HDR continues to require HEVC Main10.
- Native delivery supports even canvas-matched portrait, square and landscape outputs within 3840x2160. The P1 follow-up below adds mixed-aspect original media, Fit/Fill/Stretch and output letterboxing, with explicit conservative admission for complex effects. The interactive preview admission rules are unchanged.
- Exact parity coverage and thresholds are retained. Small proof sample sets (up to 64 MiB) avoid temporary disk I/O; larger proofs retain bounded scratch storage. Full software reference traversal still costs time. Encode, mux and parity timings are recorded separately.
- Professional MOV/PNG output uses the established software encoder path. This milestone does not claim direct hardware ProRes/DNxHR encoding or native GPU PNG sequence delivery.

### Windows hardware qualification and 4K benchmark

From a clean checkout of the PR on Windows x64 PowerShell 7.2+, with the Visual Studio C++ workload and .NET SDK:

```powershell
pwsh -File scripts/Test-WindowsIntegration.ps1 -Profile short -RequireHardware -NativeExportMatrix -ExpectedNativeEncoder nvenc
````

Repeat on physical Intel (`qsv`) and AMD (`amf`) systems. Add `-NativeExportAv1` on AV1-capable hardware. The matrix generates tagged portrait, square, 4K59.94, PQ and HLG fixtures, checks native delivery without fallback, and measures identical ordinary/native automatic exports at 4K including all validation. The benchmark writes machine-readable `NATIVE_EXPORT_BENCHMARK` JSON lines to the step stdout log, with wall time, fps, encoder, bytes, CPU/working-set profiler data, phase timings and sampled process-attributed GPU memory/engine counters (null when unavailable). GPU sampling is approximate, not a driver-level peak or a zero-copy proof. Report results separately by vendor, driver and codec; do not interpret an unavailable counter as zero.

Physical GPU tests and Windows builds have not been run in the implementation environment. Keep the opt-in until qualification passes. HDR fixture tags and the runtime parity gate test encoded signalling/fidelity. Surround acceptance decodes 48 kHz PCM from a middle window, checks programme energy is confined to rear-left and compares the waveform to ordinary software delivery. The P1 follow-up adds independent digital HDR and long-run sync checks; physical execution, full six-channel routing permutations and driver/device-loss tests remain acceptance tasks.

## P1 geometry and physical acceptance follow-up

Native export now uses export-only, per-stage D3D11 source rasters for mixed-aspect Fit, Fill and Stretch, plus sequence-to-output letterbox geometry. The raster is scaled directly from the original decoded surface (or WIC still); it is not upscaled from an already letterboxed preview texture. The shader samples only the visible layer footprint and preserves lower layers outside it. Pan and zoom use the sequence position space. The decoder and compositor enforce a 33,554,432-pixel per-raster and 67,108,864-pixel aggregate custom-raster budget, refuse changing source dimensions, and keep the dedicated decoder outside preview pools. Export ABI 8 and the CVED worker handshake require rebuilding the optional DLL; preview ABI is unchanged.

Mixed-aspect SDR source rasters now execute supported ordered effects and basic grades, then source-space effect/visibility masks, before pixel-space rotation, zoom and professional transitions. Mixed-aspect corner pin and temporal-history effects, complex grades, HDR effects and letterboxed adjustment layers still use the established fallback. A 128 MiB aggregate source-effects scratch budget limits all raster sizes; size-keyed workspaces prevent per-layer reallocation. Exact parity is still required for all admitted geometry. Very large Fill rasters fall back rather than exceed the resource budget.

The Windows `-NativeExportMatrix` suite now also requires mixed-aspect video Fit/Fill/Stretch, mixed-aspect PNG Fit, pan/zoom and letterbox cases, digital PQ/HLG neutral/chroma patch fidelity, and a 600-second NTSC flash/tone sync soak (override with `-NativeExportSyncSeconds 60..7200`). The sync proof checks independently decoded video flashes and PCM tone onsets at early/middle/late markers; it does not infer synchronisation solely from metadata. The HDR proof compares known 10-bit code values, including PQ luminances from black to 1000 nits, and chroma patch interiors. It is a digital signal check, not calibrated physical monitor measurement. Full six-channel routing permutations and physical display/device-reset tests remain local acceptance tasks.

Local fixture verification (FFmpeg 7.1.5, Linux): tested the portrait 608×1080 Fit and 1920×3414 Fill scale results, the eight PQ and eight HLG digital luma patches and both chroma patches, and 60 seconds of the source flash/tone fixture with zero detected onset offset at three markers. These checks validate fixture construction only, not the Windows native export, pinned FFmpeg 9 runtime, or hardware acceptance results.

### Follow-up review fixes

Export ABI 7 opens the complete raster table during compositor construction, instead of opening the source twice. The CVED wire format is unchanged; existing lossless, alpha and playback contract tests now assert independent magic and payload layouts. Fit/Fill uses FFmpeg-equivalent positive rational rescaling with the divisor included before rounding. The audio acceptance gate counts actual 48 kHz PCM samples from a separate execution of the production audio graph, and compares AAC duration to this measured programme rather than a full-duration flag. The additional audio-only pass is included in export validation cost. Local FFmpeg 7.1.5 comparisons matched all 20 Fit/Fill cases including odd source sizes, 4K portrait Fill and near-matching aspects. Windows compilation and physical qualification remain required.

The re-review also extends bounded parity sampling to visibility/effect mask tracking keys and authored polygon poses, including shutter boundaries, and lets the foreground export UI attempt the installed opt-in native runtime even when CLI encoder enumeration has no matching candidate. Over-budget mask animation uses the ordinary FFmpeg path rather than skipping required proof frames.

## HDR delivery and adaptive mask parity (ABI 8)

HDR delivery preserves the established FFmpeg transfer-encoded Rec.2020 YUV source-over contract. The separate `PSHdrDelivery` shader blends encoded RGB (the Rec.2020 non-constant-luminance matrix is affine), with FP16 intermediate rasters and final RGB10-to-P010 conversion. All HDR export sources use explicit source rasters. For HLG, decoder and encoder video processors use the same PQ-labelled matrix carrier with top-left chroma siting; no HLG-to-PQ transfer conversion is requested. Actual source tags are validated and encoded HLG metadata is unchanged. The native viewer retains its original linear-light PQ display path. Driver matrix-carrier fidelity, clipping and chroma reconstruction are subject to the existing strict per-plane sampled proof and physical qualification; unsupported drivers fall back. Software HDR opacity uses a 10-bit alpha LUT without an unnecessary RGB round trip. Ordinary dissolves use the linear production alpha clock. Same-aspect SDR transforms now use pixel-space source geometry too.

The strict HDR fixture suite includes overlapping bright/dark and chroma patches at opacity/dissolve weights 0, .25 and .5. The general HDR matrix now performs real Rec.709-to-Rec.2020 conversion and explicitly signals left PQ/top-left HLG chroma siting. Local Linux FFmpeg 7.1.5 reference checks compared 48 patch values with maximum error one 10-bit code; physical GPU results are still unrun.

Dense mask tracking uses deterministic residual-based splitting in delivery-pixel units (two pixels at the conservative raster bound). Authored polygon keys, sparse tracks and significant trajectory/handle/feather/projective deviations retain their required frame neighborhoods and shutter boundaries. Trimmed endpoints are interpolated; interior poses are added with spare capacity. The 32-frame limit remains a hard bound; geometrically complex motion that cannot be represented falls back. This is a geometric sampling heuristic, not exhaustive pixel certification. A local independent algorithm reproduction selected seven samples for 120 smooth keys and fourteen for a single short excursion, including the excursion's adjacent frames; an alternating high-error track was rejected. Managed checks and strict dense-mask native acceptance are added but not executed on Windows.
