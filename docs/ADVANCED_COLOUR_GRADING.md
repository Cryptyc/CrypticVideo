# PR 11 — Advanced colour grading

Adds a non-destructive HSL secondary to the existing clip grade. The Colour workspace exposes circular hue selection, saturation and lightness limits, independent hue and range feathers, selective hue rotation, saturation and lightness correction, bypass and reset. Existing primary presets preserve the secondary. The complete grade reset clears it.

## Rendering contract

- The shared FFmpeg grade builder applies primary correction, wheels, RGB curves, the secondary, then the creative LUT. Existing clip, stacked colour-look and adjustment-layer paths consume the same builder.
- Secondary qualification uses encoded working RGB, not scene-linear or perceptually uniform lightness. The selected interval has full weight; the linear feather extends outside it. The product of hue, saturation and lightness weights blends the original and corrected pixel. Hue is circular across 0/360 degrees.
- An RGB+alpha 16-bit intermediate avoids deliberately reducing HDR/10-bit input to 8-bit. Alpha is copied unchanged through the secondary itself. Colour-managed HDR conversion and Windows-device fidelity still require independent qualification.
- Native GPU lowering rejects an active secondary rather than silently rendering a primary-only grade. Neutral or bypassed secondaries leave the existing GPU eligibility unchanged. Do not interpret software fallback as GPU parity or a real-time performance guarantee.
- The optional immutable model field is backward-compatible with old project JSON. Existing grade snapshot/undo, validation and preset paths are reused.

## Validation

Run the existing PlaybackEffectsChecks suite and the actual generated FFmpeg graph smoke:

```powershell
dotnet run --project tests/PlaybackEffectsChecks -- --secondary-colour-smoke C:\tools\ffmpeg.exe
```

Check actual project save/reopen, undo/redo, preset preservation, locked clips, preview/export/adjustment layer parity, HDR PQ/HLG precision and performance on Windows before release.

This initial implementation supports one qualifier per grade; multiple independently managed qualifiers, interactive eyedropper/matte monitoring and native GPU acceleration are not implemented. Node compositing and OpenFX remain outside this milestone.
