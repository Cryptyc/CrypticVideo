# Preview PR 6 — GPU HDR Monitoring and Professional Viewer Tools

## Scope and colour-accuracy boundary

This PR builds on the native GPU-first renderer, HDR colour-management
pipeline and PR5 predictive cache. CrypticVideo's **Avalonia/D3D11
shared output surface is BGRA8/Rec.709**, not an HDR10/PQ/HLG display
swap chain. Consequently this PR intentionally does **not** claim
calibrated HDR nits, Rec.2020 gamut display output, 10-bit OS HDR
presentation or native PQ shader parity.

Instead, the new **HDR → GPU SDR** action explicitly uses the existing
FFmpeg colour-managed renderer to tone-map the composited HDR working
graph into a high-bitrate **1920×1080 SDR Rec.709 reference**, then uses
the persistent D3D11VA/HLSL compositor to decode and present that
reference. Tone mapping is controlled by existing project settings:
Hable/Reinhard/Mobius, source peak nits and paper white. Source
interpretation remains driven by ffprobe tags/manual overrides.

The ordinary **Advanced: Prepare GPU** button retains the original
**960×540** profile. Both prepared profiles are separately
content-addressed, cancellation-safe and limited to five-minute
16:9 snapshots. Neither changes project colour settings, final export
profile, original media nor the master audio clock. A source/project/
effect/proxy change invalidates prepared playback through the
existing plan eligibility checks. If GPU preparation fails, the
original FFmpeg playback path remains available.

## Display-referred native HLSL diagnostics

The **Signal** viewer toolbar cycles **Clean**, **Zebra** and
**False colour** when the native GPU compositor is available.
The tools run on the GPU's existing pixel shader, after ordinary
compositing and any FFmpeg tone mapping. A previously reserved
`GpuLayerConstants.Additional` float4 is set on the **final active
stage only**, preserving the 352-byte native ABI and keeping the
entire render graph and every intermediate shader stage untouched.

- **Zebra**: diagonal amber hatch on Rec.709 display luminance above
  the adjustable **85%, 90%, 95% or 98%** threshold.
- **False colour**: seven display-referred luma bands:
  below 8%, 8–20%, 20–40%, 40–60%, 60–80%, 80–92%, above 92%.
- **Clean**: passes pixel RGB unchanged, including alpha.
- In software mode these GPU-only signal visualisations are disabled.
  The standard scopes still measure the existing SDR-composited bitmap.
- During native GPU monitoring, old software scope samples are cleared and
  the scopes panel explicitly reports that live GPU pixels are unavailable
  without readback. Frozen SDR plots are never mislabelled as HDR scopes.

These are **SDR signal aids** and cannot measure HDR clipping or
HDR10 mastering peak nits. No GPU readback, extra output surface,
new render queue or FFmpeg subprocess is created for the signal tools.
A paused native still is re-rendered in place after a toolbar change.
GPU-first playback continues on the same audio clock.

## Professional monitor guides

The **Safe guides** button cycles five viewer-only modes:

1. Off
2. Action-safe 90% and title-safe 80% rectangles
3. Rule-of-thirds grid
4. Centre crosshair
5. 2.39:1 cinematic matte reference

Guides are drawn by a transparent, non-interactive Avalonia overlay
**above either software or D3D11 image output**, but below editing
handles. Their image area uses the active sequence aspect ratio.
They are not included in snapshots, FFV1 cache, project files,
automated graphics or final exports. Existing A/B split, viewer
transform, masks and key-colour controls remain interactive.

The toolbar also reports current project working profile,
HDR-to-SDR monitor path, selected tone-map curve and the
configured HDR source peak (explicitly identified as a *source
setting*, not a calibrated measurement). An HDR-tagged source
in a Rec.709 working project is identified separately.

## Testing

The opt-in headless PlaybackEffectsChecks suite adds assertions for
PQ/HLG/Rec.709 and tagged source classification, truthful SDR/ GPU
monitor labels, threshold clamping, display-referred luma bands, the
last-active-stage shader constant invariant and the two explicit
FFmpeg preparation profiles.

On Windows:

```powershell
dotnet build CrypticVideo.csproj -c Debug -p:BuildNativeGpuDecoder=true
dotnet run -c Debug --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj
.\scripts\Generate-RenderBenchmarkMedia.ps1
.\scripts\Build-GpuDecoder.ps1 -SmokeTest -SmokeVideo .\benchmark-media\phase0-a-1080p30.mp4
```

Manual acceptance:
- Open PQ HDR10 and HLG sources in Rec.2020 working timelines;
  confirm source tags, HDR-to-SDR tone map and SDR status are explicit.
- Use **HDR → GPU SDR** for an eligible <=5-minute 16:9 sequence;
  verify separate 1080p preparation, playback, seek and audio sync.
- Switch Hable/Reinhard/Mobius or source metadata and ensure
  old prepared GPU output is never treated as a current plan.
- Cycle GPU Zebra/False colour/Clean during playback and while paused;
  confirm intermediate effects and final export remain unchanged.
  The optional native compositor smoke renders a known WIC test pattern,
  confirms clean BGRA parity, and verifies false-colour and zebra pixels.
- Cycle all five safe-guide modes with GPU FX enabled and disabled,
  and use the existing transform, keyer and A/B comparisons.
- Simulate GPU device loss, pause, seek, resize and switch projects;
  confirm FFmpeg fallback and no dead textures or old monitor state.

**Validation limitation:** The source-level tests cannot prove
colourimetry or GPU hardware performance. Native shader compilation
and GPU/monitor fidelity must be checked on supported Windows hardware
with an appropriately configured reference display and test patterns.
This PR does not implement a true HDR output swapchain, hardware
metadata signalling, 10-bit final display or calibrated HDR scopes.
Those require a separate OS/DXGI/colour-managed presentation project.
No CI/build workflows are added.

## Review corrections

- Handover stops obsolete audio and software seek generations, validates the request after native teardown and restores the paused still or active transport on failure/cancellation.
- HDR classification walks visible nested video branches and honours effective source interpretation, cached by project/sequence/edit revision. Actual GPU output and prepared resolution are distinct status values.
- Scope updates and late software presentation are gated by current native eligibility. Returning to software clears the old sample state.
- False colour includes empty native frames, zebra hatching uses output pixels, and monitoring changes invalidate duplicate deadline identity without restarting the audio clock.
- Cinema guides support both horizontal and vertical mattes. Prepared cache reuse probes stream format, dimensions, duration and SDR tags, reserves disk space and protects the current prepared path during pruning.
- Windows validation: test paused cancellation after teardown, project changes during startup, late software stills, gap and multilayer diagnostics, repeated deadlines, ultrawide guides and deliberately damaged cache files. Validate end-to-end PQ/HLG tone-map colour parity on actual GPU hardware; headless checks alone cannot establish that parity.
