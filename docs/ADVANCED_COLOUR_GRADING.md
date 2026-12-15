# PR 11 — Advanced colour grading

Four independent ordered HSL qualifiers, each with hue centre and circular width, saturation/lightness limits, feather, hue rotation, saturation, lightness, bypass and reset. Slots are immutable value records; old single-secondary JSON remains slot 1. Primary presets retain all slots. The colour workspace has interactive range ramps and skin/sky/foliage/red starting presets (not automatic skin detection).

## Rendering contract

- Shared FFmpeg lowering applies primary correction, wheels, RGB curves, secondary slots 1–4, then LUT. Each qualifier sees the preceding result. Stack colour-look strength scales secondary correction values; clip and adjustment grading reuse the shared builder.
- 16-bit RGB+alpha intermediate, qualifier in encoded working RGB, circular hue and linear feathers. The secondary copies alpha.
- Native SDR ordered raster shader opcode 32 implements the same HSL weight and correction; parameters occupy existing ordered-effect slots, capped at 32 combined. Native ABI 22 rejects old DLLs. Cache comparisons already include the ordered descriptor bank.
- Native admission is intentionally conservative: original SDR, neutral preceding grade and no legacy preset, no temporal history with a non-neutral grade, bounded stack and existing geometry/mask restrictions. HDR, stacked secondary looks and combinations with active primary/wheels/curves/LUT use canonical software. Native GPU parity and performance are not yet qualified.
- Source eyedropper dialog decodes an upstream-corrected SDR source thumbnail at the mapped playhead. Shows matte or isolated source colours without changing delivery or main preview caches. It is source-space diagnostic only, not a composited/HDR or full-resolution matte. Does not support source effect stacks, adjustment layers or HDR. Selection/revision checks discard stale samples.

## Validation

```powershell
dotnet run --project tests/PlaybackEffectsChecks -- --secondary-colour-smoke C:\tools\ffmpeg.exe
dotnet run --project tests/PlaybackEffectsChecks
dotnet build -p:BuildNativeGpuDecoder=true
```

Run Windows shader smoke, actual native SDR pixel parity (including multiple slots, edge selection, alpha, masks, cache edits and export), HDR software PQ/HLG output precision, project save/reopen and real UI interaction, and 1080p/4K throughput before release. No Windows build or device qualification claimed.
