# PR 9 — Unified native HDR rendering

## Implementation
- The confidence monitor now builds the same delivery-canvas, per-source raster geometry and transfer-encoded Rec.2020 composition graph as native Main10 export. It uses exact frame-clock requests and rejects fractional video edit boundaries.
- PQ remains PQ throughout composition. HLG remains HLG throughout composition and native delivery; only the HDR10 monitor converts the composited HLG signal to absolute PQ using the BT.2100 reference inverse OETF and nominal peak dependent OOTF (zero reference black). The display-adaptive shoulder is a separate final operation.
- HLG scopes receive a private GPU PQ snapshot using the identical reference transform without the display shoulder. No per-frame CPU pixels or export changes.
- Shared HDR admission checks original clip and asset colour metadata. The existing exact native decoder tag/precision checks and independent FFmpeg Main10 export validation remain in place.
- A new optional native monitor entry point prevents older DLLs from presenting a delivery HLG surface as PQ. The previous entry point remains for older clients.

## Limits and qualification
The main Avalonia viewer still uses SDR presentation and the confidence monitor is independent of the audio-master scheduler. Unsupported mixed profiles, stills, masks, grades, nested sequences, adjustments and other effects retain the existing software path. GPU HDR render-in-place, HDR historical scrub caching, additional native HDR effect parity and integrated main viewer presentation remain future work. The transfer-encoded composition policy deliberately matches the current software export contract instead of changing the appearance of existing projects; it is not a new scene-linear grading workflow.

Rebuild the native DLL and managed editor on Windows. Run the managed GPU advanced contract checks and native shader smoke tests. Compare equal frame IDs of PQ and HLG source ramps, opacity, dissolves and transforms at the same delivery dimensions against the independent unencoded FFmpeg reference. Check HLG black, 0.5 signal (approximately 50.7 nits at 1000-nit nominal peak), 0.75 signal (approximately 203 nits) and 1.0 (1000 nits); verify the scopes are unchanged when display peak changes. Test mixed/incorrect tags, fractional edits, device loss, moving to SDR, old DLLs, cancellation and native export fallback. Repeat with NVIDIA, AMD and Intel hardware. No Windows build or hardware validation was executed for this PR.
