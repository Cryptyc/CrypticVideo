# PR 13 — Advanced motion graphics

Grouped titles insert a single editable timeline clip or expand to separate
tracks. The dedicated composition canvas supports layer selection, scrub,
dragging, private draft Apply/Cancel and undo. Shared typography, shape layers,
stagger, entrance/exit presets, easing, independent transforms, opacity,
visibility and all blend modes are editable. The layer curve dialog supports
128 normalized transform keys, including Bézier controls and velocity.
Template package v7 imports v1–v6.

Rectangle/ellipse masks have inversion, feather and up to 48 ordered animated
centre points in normalized layer time. Normal-sized masks use the shared
clip-mask coverage engine and preserve unmasked vector artwork. Very small
legacy hard masks keep the original raster representation.

Windows ICU resolves paragraph bidi embeddings/isolates where available;
Uniscribe supplies script boundaries and legacy bidi fallback. System font
fallback and HarfBuzz shape visual runs while preserving logical UTF-16
clusters through wrapping. Formatting controls do not consume visible
animation units. Bitmap-only or missing outlines use the ordinary PNG
reference, not fabricated GPU outlines. Installed fonts and platform text
conformance still require Windows qualification.

The browser's low-resolution animated mode uses the 12 non-normal FFmpeg
channel arithmetic formulas and backdrop-alpha correction. The browser and
composition editor additionally offer an explicit exact full-resolution
frame inspection through the production transparent graph. It returns an
alpha-preserving PNG at the authored resolution, cancels stale requests,
and rejects canvases beyond 33,554,432 pixels rather than silently downscaling.
The animated thumbnail remains an approximation for interactive speed.

## Experimental native paths

- CRYPTICVIDEO_EXPERIMENTAL_NATIVE_VECTOR_RASTER=1: Direct2D renders bounded
  embedded vector/glyph paths and shadows into same-device D3D11 textures,
  followed by GPU straight-alpha conversion. Unsupported vector recipes and
  bitmap-only glyphs use ordinary PNG upload.
- CRYPTICVIDEO_EXPERIMENTAL_NATIVE_MOTION_COMPOSITION=1: neutral full-duration
  groups flatten to ordered native stages (older experimental path).
- CRYPTICVIDEO_EXPERIMENTAL_RESIDENT_MOTION=1: the native stage binding
  explicitly identifies child/parent boundaries. Each group uses an isolated
  transparent SDR GPU scratch pair and is sampled once by its parent in the
  root compositor. In PQ/HLG, transfer conversion happens at the parent edge
  after SDR child blending. No intermediate file or CPU readback is required
  for these group passes. Supported parent effects/masks use existing
  native shader admission. Trim/split clocks are preserved. Live SDR and native H264/HEVC delivery are integrated; resident HDR confidence monitoring requires separate per-session proof. Native
  delivery retains independent decoded output parity validation before
  publication. Source topology changes require a fresh compositor;
  group-aware prefix/scrub caches and rolling cache mixing are not admitted.
- CRYPTICVIDEO_EXPERIMENTAL_NATIVE_ISOLATED_MOTION=1: fallback native staging
  renders an independent RGBA intermediate with full-resolution sampled
  colour and exact alpha proof; the unchanged software parent graph consumes
  it. Unsupported staging falls back to the original software graph.

Resident admission is deliberately bounded to matching 16:9 canvases up to
3840×2160, 4 groups and 12 total native stages, frame-aligned edits,
SDR title children and supported source/parent shader operations. Arbitrary
nested timelines, retimed groups, unusual canvases and unsupported effects
retain existing software/hybrid fallback. Staging retains its 1 GiB disk
budget and temporary-file cleanup. All new native paths remain opt-in.

## Qualification

Run the managed and native builds on Windows with the pinned FFmpeg tools,
then PlaybackEffectsChecks. Use:

    dotnet build CrypticVideo.csproj -c Release -p:BuildNativeGpuDecoder=true
    dotnet run --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj -c Release -- --motion-graphics-smoke C:\ffmpeg\bin\ffmpeg.exe --native

The native smoke requires actual resident preview frames, HDR monitor
refusal before qualification, native SDR/PQ/HLG delivery (with the established independent
delivery parity gate), isolated staging and cleanup, and reports wall times.
It fails rather than accepting software fallback. The GPU and hardware HEVC
encoder must be available. Without --native, the smoke checks software
SDR/PQ/HLG, sliced clocks and exact transparent full-size inspection.
Contracts include bidi controls, mixed-script shaping, normalized mask clocks,
resident topology and source-clock gating.

A previous standalone Linux FFmpeg gray-plane check compared 786,432 channel
pairs over all 12 non-normal blend modes, with zero mismatches. This is not
full-frame editor parity. Windows managed/native compilation, UI verification,
Unicode conformance, hardware parity and performance measurements have not
been executed in the Linux implementation environment. Keep experimental
paths opt-in pending actual qualification. No CI/workflow changes.

## Review fixes

Package v7 persists stable shape/override identities and explicit animation-lane
replacement (including an empty lane). Legacy positional overrides are migrated
when edited; changed segmented wording retires ambiguous text overrides rather
than moving them to unrelated glyphs. Title style changes preserve structural
metadata. Recipe validation no longer assumes 30 FPS. Exact inspection slices
to one rational frame with original animation and mask clocks. Invisible
compositions retain their real authored sources at zero opacity. Hidden tracks
emit no unused child graph. Resident groups reserve FP16 scratch plus an explicit
SDR boundary; temporal/flow root combinations remain excluded. Vector artwork
is restricted to the generated cache namespace and must pass independent WIC
reference comparison at load. This may reject vector acceleration on particular
fonts/drivers. Native HDR confidence monitoring refuses resident groups unless the exact session passes independent hardware qualification; offline native HDR delivery
still requires its independent parity gate. The smoke asserts that refusal.

Project validation and frame-rate changes now check the actual sequence lattice. Native resident child mask rasters participate in mandatory pre-draw scratch allocation and the group aggregate budget. Failed staging directory cleanup blocks subsequent staging admission until cleanup succeeds.

## Remaining P1 remediation

Hybrid staging requires the full final parent graph to match the original at
bounded root and nested source-clock witnesses. This proof uses the production
output colour profile and exact output bytes; rejection keeps the authoritative
software composition. Both original and accepted candidate files are leased
through consumption. The additional proof is bounded to 120 seconds, 32 sample
frames, 1 GiB scratch and a three-minute timeout. Trimmed fade witnesses use
authored lead and visible intervals. Artwork raster limits are 8192 per side
and 128 MiB aggregate raw RGBA for twelve layers; logical text/shape layout
stays in the authored coordinate system.

Resident HDR monitor opt-in: CRYPTICVIDEO_EXPERIMENTAL_RESIDENT_HDR_MONITOR=1
(in addition to resident motion). A bounded still-artwork-only session must
pass an independent 10-bit Rec.2020 output proof on the actual opened GPU
compositor before presenting. The pre-display packed RGB capture is converted
to YUV420 using independent CPU code and compared against FFmpeg. The exact
snapshot and source leases remain bound to that session; resize requalifies.
No saved or blanket adapter approval. Failure uses the existing viewer path.
The native smoke requires the proof for PQ and HLG. Windows hardware remains
unexecuted in this environment; keep opt-in until qualified.

Typography fixtures independently shape known whole Arabic and Indic runs
and explicitly ordered mixed-direction runs with HarfBuzz, then compare
production glyph IDs, clusters, positions and rendered alpha against direct
reference blobs. They require Windows Arial and Nirmala UI and ICU, and do
not silently treat missing fonts as conformance. This checks the application
layout wrapper, not an independent implementation of HarfBuzz itself or the
full Unicode conformance corpus.

Follow-up review hardening: source-lease failures before staging fall back to the unchanged software graph. HDR proof additionally evaluates the union of active luma/chroma samples, preventing sparse artwork errors from being diluted over a black canvas. A standalone Linux FFmpeg 7.1.5 zscale check of seven uniform Rec.2020 RGB patches matched the new conversion formula exactly; this is not a Windows GPU test.
