# GPU-native Rendering — Phase 2: Typed Execution Graph

## Summary

Phase 2 introduces a **backend-neutral, typed render execution DAG**
built from the current immutable `RenderSequence` snapshot. The graph is
validated before compilation by the production renderer, which **continues
to use the existing FFmpeg filter builder** for preview, export, background
preview caching and fixed-frame benchmarks.

This is an architectural migration, **not a new GPU compositor**. The
Phase 1 D3D11 test-pattern preview is unaffected; FFmpeg continues to be
the production video/audio pipeline until later phases.

## Data flow

```text
EditorProject
    |
    v
TimelineRenderService.Capture(project)
    | immutable RenderSequence (nested clips, effects, tracks, HDR, timebase)
    v
RenderExecutionGraphBuilder.Build(snapshot, request)
    |-- source-slot planner (DFS, same order as FFmpeg leaf inputs)
    |-- nested sequence subgraphs, recursively scoped/stably named
    |-- video: canvas -> input/time -> input-colour -> fit -> ordered
    |          effects -> key -> clip mask -> transforms -> transitions
    |          -> track compositing / adjustment layers -> output colour
    |-- audio: input/time -> FX -> placement -> per-track bus/effects
    |          -> sidechain ducking -> master / silence -> output
    |-- topological, stream-type, and output-port validation
    v
RenderExecutionGraph (typed nodes, dependencies and format/colour metadata)
    |
    v
IRenderGraphBackend<string>
    |
    v
FfmpegRenderGraphBackend.Compile(graph, exportSettings)
    |
    +-- existing BuildPlainFilterGraph or TimelineNestedGraph.Build
         (FFmpeg syntax / labels / trims / audio / masks unchanged)
    |
    v
ffmpeg -/filter_complex ...
```

## Types and contracts

`Services/RenderExecutionGraph.cs` defines:

- `RenderStream` (Video or Audio) and `RenderPixelFormat`
  (Unknown, RGBA8, planar 10-bit working pixels, 8-/10-bit final pixels).
- `RenderStreamFormat` (pixel format, declared working/output colour
  profile, video dimensions or audio sample rate/channel count).
- `RenderStage` (video source, time remap, input colour, canvas fit,
  ordered effects, keying, visibility masks, transforms, transitions,
  compositing, adjustment clips and final output; separate audio
  routing/effect, delay, track mix, ducking, master and output stages).
- Typed operation payloads: `RenderSourceOperation`,
  `RenderClipOperation`, `RenderSequenceOperation`,
  `RenderTrackOperation`, and `RenderOutputOperation`.
- `RenderGraphNode` (stable path-scoped ID, typed stage, output stream
  format, dependencies and typed payload).
- `RenderExecutionGraph` (validated topological node list, root video
  and audio output IDs, original immutable snapshot, FFmpeg-compatible
  *physical source input order*).
- `RenderGraphRequest` (width/height, SDR/HDR output, whether video/audio
  are requested, and whether silence should be padded).

Graph planning does **not** execute media, open files or generate FFmpeg
filter expressions. Project metadata and media paths stay in the
original snapshot; redacted diagnostic exports include only structural
information.

### Sequencing rules

- **Video:** Lower tracks underneath upper tracks; within a track, regular
  media before adjustment clips, then ascending clip start time and
  original clip index. Each adjustment node depends on the accumulated
  canvas so effects are applied at the correct layer.
- **Audio:** Suppress embedded video audio if its linked A1/A2 clip exists.
  Respect per-track mute/solo, preserve original source order, mix
  per-track buses, apply track processing and the existing ducking
  detector/music target ordering, then the master bus. Audio-only and
  black/silent windows can produce a silence output where required.
- **Nested sequences:** A child is its own video/audio DAG (with its own
  per-track composition and colour output), consumed by the parent as
  a single typed input. Nested child output is in its working profile;
  only the root applies delivery colour conversion/tone mapping.
  Source indices remain DFS global input indices even if a child is
  currently not visible/audible. Duplicate nested references receive
  unique scoped IDs. Cycles and depth >32 are rejected.
- **Graph validation:** Every dependency must exist *earlier* in the
  list, carry matching stream media, and be unique; source slots must
  be in range, nested inputs must depend on a child output and render
  outputs must have precisely one upstream stream.
- **Bounds:** 8192 nodes maximum to avoid runaway expansion; no
  unbounded global graph cache is introduced.

These rules model the current FFmpeg renderer rather than replacing its
filter syntax. Backend capability classification and GPU-specific
resource lifetimes are intentionally postponed to native engine phases.

## FFmpeg compatibility (deliberate migration strategy)

`TimelineRenderService.BuildFilterGraph` now compiles a typed graph and
hands it to `FfmpegRenderGraphBackend`. All existing callers therefore
use the new planning/validation layer:

- Timeline video/audio preview workers;
- fixed-frame Phase 0 benchmark;
- six-second lossless background preview cache;
- MP4 deliver/export, including CUDA-assisted FFmpeg rendering;
- professional delivery formats; and
- nested-sequence compositing.

The adapter deliberately calls the **unchanged** existing
`BuildPlainFilterGraph` / `TimelineNestedGraph.Build` after checking
request consistency. As a result, it emits the same text before and after
this phase: an effect, mask, HDR grade, transition or linked audio branch
is not silently reinterpreted during migration.

**Important:** The FFmpeg serializer still uses the captured source
snapshot for filter details. The typed DAG already describes execution
order, media boundaries and dependencies, but lowering each individual
effect into a backend-independent instruction implementation will be
incremental work alongside later D3D11 rendering phases. The current
compatibility adapter is an explicit, testable boundary, not a claim
that native GPU effects are implemented.

## Manual graph verification

Open **Options → GPU Rendering Diagnostics & Benchmarks…**, then click
**Inspect / validate typed graph**.

1. Built-in contract scenarios verify stable IDs, source-index agreement,
   video-only/audio-only outputs, linked audio suppression, multiple
   video tracks, adjustment layers, stack effects, muted tracks, nested
   sequence video and audio, HDR and missing-edge rejection.
2. Each scenario compiles through the typed graph and directly through the
   previous FFmpeg serializer; filter strings must match **exactly**.
3. With media loaded, the diagnostics window displays the current
   project graph: node counts by stage and the first 125 nodes and edges.
   Paths are deliberately not shown.
4. **Export graph (.json)…** writes a redacted structural graph report
   containing stage names, output formats, dependencies and operation
   type names. The export never includes source media paths or effect
   text.
5. The existing Phase 0 benchmark and the Phase 1 D3D11 proof remain
   independently usable.

### Windows acceptance checklist

1. Build CrypticVideo on Windows with the existing local .NET 8 SDK;
   no added CI/build checks.
2. Open the diagnostics window with no media, click Inspect and confirm
   all built-in contract checks pass.
3. Import one video clip; inspect its graph and confirm source/time,
   effects, transform, composite and video output nodes.
4. Overlap clips across video tracks; confirm descending track order
   and position on the accumulated canvas. Add an adjustment layer and
   confirm it has no physical decoder slot.
5. Split/link video and audio; mute, solo, pan, apply ducking, and check
   the audio output/track bus topology against audible results.
6. Test nested sequences (including two references to the same child),
   an audio-only nested sequence, and a nested HDR sequence in an SDR
   project. Verify video and audio output parity.
7. Toggle effects, transitions, masks, blur keyframes, HDR colour, crop
   and time remap; confirm playback/seek/output still match `main`.
8. Render cached and uncached previews; compare hash/fingerprint and
   watch for stale/empty filter graphs.
9. Export MP4 (software/hardware), ProRes, DNxHR and image sequences
   using existing export options. Existing audio and image behaviour
   should not change.
10. Toggle Phase 1 D3D11 pattern on/off while playback runs; the typed
    graph has no ownership of D3D11 textures or existing UI state.
11. Export the typed graph JSON and ensure no local media paths, title
    text or effect expressions have been included.
12. Use existing Phase 0 timing telemetry to check DAG construction
    adds no unacceptable startup, seek or export overhead.

## Boundaries and limitations

- No new GPU decoding, hardware buffer lifetime manager, shaders or
  FFmpeg changes in this phase.
- The FFmpeg backend remains the only production backend; the D3D11
  interop test is a viewer composition prototype.
- No project file format changes, background CI, build workflows or
  automated package publishing.
- In-source contract checks and static validation are provided, but
  **Windows compilation and render parity remain to be verified
  locally** in the absence of a .NET/Windows runtime here.
