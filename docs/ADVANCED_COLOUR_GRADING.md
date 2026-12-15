# PR 11 — Advanced colour grading

Four ordered HSL qualifiers with hue, saturation/lightness ranges, feather, selective adjustment, presets, bypass/reset and value-record persistence.

## Rendering
- Canonical SDR preserves 16-bit RGB and alpha. HDR applies weighted Rec.2020 NCL deltas directly to limited-range 10-bit YUV and bypasses out-of-gamut samples.
- The portable compiled `cvqualifier` kernel fuses up to four slots per pixel, with rounding between slots, and the FFmpeg wrapper uses slice threading. Stock FFmpeg retains the AVExpr reference path. The patched build is not bundled or enabled by default.
- Native ABI 25 retains 16-bit UNORM SDR ordered scratch/cache and adds wheel, natural cubic spline, tetrahedral 3D LUT, and complete animated endpoint programs. The advanced stages are opt-in SDR delivery-only and require native delivery parity. LUT payloads are content-addressed, validated before GPU upload, and source LUTs are leased during export. The software master curve uses `master=` rather than `all=` with explicit channels.
- Native HDR secondaries remain rejected: the current P010-to-RGB10 carrier clips extended values before the qualifier could preserve them. Live advanced preview and unsupported LUT domains remain software paths. Existing unified native HDR functionality remains unchanged.
- Source matte is a bounded 16-bit source-space diagnostic (not live composited HDR monitoring). It qualifies before display reduction and validates source, revision and playhead identity.

## Build the optional compiled FFmpeg filter
Use a separate FFmpeg 9.x source checkout and the project's required codec/filter configuration. Before configure:
```sh
python native/ColourQualifier/apply_to_ffmpeg.py /path/to/ffmpeg
```
Configure/build FFmpeg normally, enabling cvqualifier if using a restricted filter list. Supply the resulting matching ffmpeg.exe and ffprobe.exe in a directory using `CRYPTICVIDEO_FFMPEG_DIR`. Set `CRYPTICVIDEO_COMPILED_SECONDARIES=1` before launching CrypticVideo. A stock executable with this opt-in will fail to execute qualifier graphs; use the qualification script to verify the executable first. Do not distribute an unqualified custom build.

Advanced native SDR delivery additionally requires `CRYPTICVIDEO_EXPERIMENTAL_NATIVE_ADVANCED_GRADING=1` and the existing native export opt-in. No new automatic native preview admission is intended.

## Executed local validation
GCC C11 portable kernel compiled with -O3 -Wall -Wextra -Werror. Four randomized comparisons of 4096 pixels each against FFmpeg 7.1.5 equivalent expressions (SDR and tagged HDR, one and four ordered slots) were byte-exact, including alpha. Separate PQ/HLG selected-colour and out-of-gamut preservation checks passed. The master curve defect was reproduced and its corrected expression checked.

Illustrative local single-thread standalone C kernel timing, 960x540, five calls per case including array copies: SDR 19.58/70.87 ms per frame for one/four slots; HDR 15.95/30.08 ms. These are not integrated filter or Windows playback benchmarks. Earlier revised AVExpr timings of 573/2366 ms were measured using a different synthetic workload; do not interpret the ratio as an apples-to-apples end-to-end speedup.

## Windows acceptance
```powershell
.\scripts\Test-AdvancedColourGrading.ps1 -FfmpegDirectory C:\tools\patched-ffmpeg
```
The fail-closed script checks filter presence, managed build, native build and actual production HLSL compilation, GPU decoder/compositor smoke, compiled/reference pixel checks, 540p throughput (default 30 fps target), 1080p/4K throughput reporting, managed regression suite, and the native/software fidelity matrix including required advanced SDR delivery. Reports are under obj/advanced-grade-qualification by default.

Windows compilation, custom FFmpeg integration, real-device parity and playback throughput have not been executed in the review environment. The default bundled software path remains slow and native HDR/live advanced grading are incomplete. Keep the PR draft pending these P1 items.
