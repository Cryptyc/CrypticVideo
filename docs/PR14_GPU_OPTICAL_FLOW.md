# PR 14 — GPU optical flow (experimental)
 
## Architecture
- ABI 28 (60,736 bytes) adds independent reconstruction timing, controls and two sets of sample offsets. All 32 ordered effect slots remain available.
- D3D11VA retains and copies actual adjacent presentation frames, checks timestamps, holds a confirmed final frame, fences keyed ownership and caches certified pairs. The reverse CFR software path uses a microsecond timestamp timebase to include its source anchor. VFR and fractional-anchor reverse retain software because FFmpeg reverse does not preserve reversed nonuniform PTS gaps.
- Half/quarter pyramids and ±64 px bounded search initialize independent per-pixel refinement in compact FP16 forward/backward fields. Full-resolution synthesis uses these fields and forward/backward consistency; tracking reads only compact grid data.
- Nine trailing samples are scheduled through the clip time map, including speed ramps and reverse. Animated shutter blends two GPU endpoint exposures with the existing automation semantics. Pending cut classification is consumed before replacing a pair; an uncertified interval gap resets exposure. Workspace publication is atomic and texture admission includes dense, exposure and animation storage.
- Optical reconstruction precedes normal grade, transform and ordered effects; multiple retimed sources are admitted within the existing decoder budget. A shutter must remain the first effect with neutral upstream grade/preset, because it reconstructs original source frames rather than re-running arbitrary upstream effects for each exposure sample.
- SDR software uses 4x motion interpolation; HDR software retains 10-bit temporal accumulation. A sampled whole-frame difference mask bypasses the entire blurred appearance within a detected cut's trailing window. The original input owns output duration/alpha. Nested labels and adjustment clock origin are preserved.
- SDR shutter prerender accepts padded history windows and sends only requested indices to the isolated worker. Existing unified HDR monitor uses the delivery-raster plan. Native HDR shutter tile admission remains restricted.
- Export parity uses structural boundary/curve samples and bounded actual ffprobe source PTS witnesses instead of assuming sequence cadence. Existing independent pixel gates are still mandatory.
- GPU tracking participates in the offline admission scheduler, uses preemption and native retirement quarantine, and retains CPU verification/fallback.

## Qualification
Enable with `$env:CRYPTICVIDEO_EXPERIMENTAL_GPU_OPTICAL_FLOW = "1"`. Rebuild the app and native DLL together. Run ` .\scripts\Test-WindowsIntegration.ps1 -Profile short -RequireHardware ` from a clean checkout. The suite contains managed contract tests, production FFmpeg graph tests, HLSL compilation, WARP exposure/cut/dense tests, VFR native smoke and 1080p/4K compute benchmarks.

Actual local checks in this fix cycle: isolated FFmpeg 7.1.5 graphs at 30 and 30000/1001 fps, 8-bit and 10-bit, preserved 1/2/7/8/12 frames with passthrough output timestamps; synthetic four-dark/four-bright hard cuts retained the cut position with no mixed frames after correcting padded PTS. A synthetic 30 fps ramp confirmed the inclusive reverse anchor with microsecond trim timebase. These were handwritten equivalent filter/fixture checks, not execution of the compiled application's test project.

## Remaining gates and limitations
- Windows managed/native build, HLSL, WARP, driver execution, pinned FFmpeg and end-to-end export/cache quality and performance are not run here. Keep draft and opt-in.
- VFR/fractional-anchor reverse parity, native HDR shutter render-in-place, arbitrary effect ordering/upstream grading before shutter remain incomplete. Native/software shutter use different estimators; cut guard is heuristic and suppresses the full trailing blur window after a detected cut. Actual PTS witnesses remain bounded, not exhaustive cut/EOF coverage.
- The dense field substantially increases compute and memory cost; per-frame latency, especially 4K and animated dual exposures, needs physical GPU qualification against the existing native fence budget. Tracking cancellation cannot forcibly interrupt a stalled synchronous driver call; quarantine and retirement must be tested.
- No CI workflow added; do not merge until Windows qualification and remaining correctness work are complete.
