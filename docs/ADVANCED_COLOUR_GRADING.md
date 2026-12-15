# PR 11 — Advanced colour grading

Four ordered HSL qualifiers with hue, saturation/lightness ranges, feather, selective adjustment, presets, bypass/reset and value-record persistence.

## Rendering
- Canonical software SDR uses 16-bit RGB+alpha; early rejection skips hue/correction work where possible. HDR applies a weighted Rec.2020 non-constant-luminance delta directly to limited-range 10-bit YUV, preserving zero-weight and out-of-gamut/extended-range samples. Out-of-gamut pixels are conservatively bypassed even when their clipped hue would qualify; selected in-gamut samples are corrected.
- Native SDR ordered shader fuses up to four consecutive qualifiers in a draw, explicitly quantizes each slot to 16-bit UNORM and uses uniform 16-bit UNORM ordered scratch/cache textures. SDR ordered scratch and delivery budget caps are doubled to account for bytes/pixel; the optional effect-cache cap and HDR budgets remain bounded. Native ABI 23. Existing ordered effects also use the higher-precision SDR intermediates; hardware regression testing is required.
- Supported basic primary grades and static Colour Look secondary slots run in native order. Combined wheels, curves, LUTs, shadows/highlights, animated secondary looks and HDR secondaries retain the colour-managed software fallback. The newly merged unified HDR renderer is preserved and explicitly rejects secondary opcodes until independently qualified.
- Source matte uses the delivery canvas scale and 16-bit pre-qualifier RGB raster. The compiled diagnostic qualifies before display reduction; source identity, playhead and revision are checked before committing. It is still a source-space SDR diagnostic, not a live composited or HDR matte. The sampler rejects remapped/stabilized clips and preflights a 16-megapixel raster budget. Ordinary source seeking still requires frame-clock equivalence testing.

## Validation
Local FFmpeg 7.1.5 equivalent-expression checks: selected red->green and ordered SDR red->green->blue; PQ/HLG unselected and extended-range YUV fixtures preserved byte-for-byte, selected red->green and unchanged alpha. PAM RGBA64BE filter-file decode was checked on local FFmpeg. These are standalone reproductions, not a managed application build.

Synthetic 960x540, three frames, four filter threads: original equivalent expressions approximately 909 ms/frame for one qualifier and 3557 ms/frame for four; revised equivalents 573 and 2366 ms/frame. Software real-time performance remains inadequate. Do not claim the CPU P1 is closed.

Managed/native build, Windows HLSL and device smoke, combined-grade pixel fidelity and throughput remain unexecuted. Use:
```powershell
dotnet run --project tests/PlaybackEffectsChecks -- --secondary-colour-smoke C:\tools\ffmpeg.exe
dotnet run --project tests/PlaybackEffectsChecks
dotnet build -p:BuildNativeGpuDecoder=true
```
The native smoke and fidelity matrices now cover ordered slots, sub-8-bit threshold, all fused descriptor positions, cache edits, SDR combined primaries, PQ/HLG software delivery and project reload.
