# PR 3 — Professional Source Media Workflow

## Architecture

Source settings belong to a MediaAsset ID rather than the filesystem path or
timeline clip. Immutable settings are replaced when edited. Capture resolves
the source settings into each RenderClip, including linked audio and nested
sequences. Source video correction and static ordered effects precede the
clip's preset/grade/stack and effects-mask split. Source audio channel mapping
precedes time remap, stereo resampling and source/clip/track audio filters.
The existing FFmpeg preview/export graph is authoritative. Unsupported native
HLSL/direct-decode source corrections and video effects are explicitly rejected
from those paths to use the established fallback. The ordinary source monitor shows raw footage, not the record composite.
The source workflow dialog provides debounced, cancellable draft stills using
the production composite graph, the active canvas and working colour space.
Draft stills decode a padded source-rate-aware window and select an output frame
at fixed preview resolution rather than slicing to one sequence frame.
Before shows the saved source processing; bypass shows unprocessed source.
Apply commits once; Cancel does not modify the asset. Preview is visual only. Automatic colour matching now
uses the same ordered source video filters before its existing isolated clip
appearance analysis. Loudness/noise analysis uses the same mapping, stereo
normalization and source audio FX as rendering.

The current source correction offers exposure, temperature and tint. The
ordered source effect list supports existing static video and audio filter
kinds (including bypass, amount and reorder), not animated keyframes, LUTs,
group presets, or VST3 source chains. Channel remapping supports confirmed
first-stream stereo swap and left/right-to-both; unknown, mono, or multichannel
layouts retain normal input routing.

Source markers and subclips are named ranges in source seconds. The latter
load marks into the existing source/record insert/overwrite transaction.
Deleting a subclip definition does not modify any timeline instance. Subclips
are stored with the parent asset rather than as separate imported media or
independent draggable bin objects. Camera make/model, creation date, reel,
scene and take are read from recognised stream/container tags on probe; older
projects without tags retain defaults until reprobed.

Sampled noise profiles and loudness gains carry independent source-audio
identities including a persisted recording generation. All active media switches
use one commit path; unverified recordings receive a new generation, clear sampled
analysis across sequences and prune incompatible timeline/attribute clipboard data.
A relink may retain its generation only if an existing content fingerprint matches
the newly hashed recording; full byte-preserving archives retain the generation.
Unverified switches with tracked masks, roto keys or stabilization are rejected
rather than silently losing analysis. Conform/original toggles conservatively
invalidate measured audio even when time ranges match. In-place external file
modification is not a verified switch and remains outside this generation contract. Source audio changes clear affected analyses across sequences;
render capture rejects stale results even if restored by older timeline undo.
Asynchronous analyses also check current clip/project revision, asset identity
and the source file's size/write time before applying results. Relink/conform
are revalidated against current ranges, settings and destination identity at
commit. Offline sources retain editable annotations but cannot be placed.

Project schema v23 persists the annotations, corrections, effects, channel
mapping and camera metadata. Older projects receive neutral defaults. Relink
and conform retain the source settings and reject incompatible layouts/ranges.
Archive trim preserves the full asset when source annotations or a non-default
channel mapping require it. Source replacement preflights stream compatibility,
rotation, actual used source ranges (including retiming and annotations),
affected track locks, multicam and source-dependent analysis. Shorter files
and static masks are allowed if all retained ranges fit. Replacement requires
confirmation and preserves the asset ID. Edit > Undo source edit / Redo source
edit provide a separate project-scoped history for annotations, processing and
replacement; ordinary timeline undo remains sequence-scoped. Timeline history
retains the contiguous compatible snapshots nearest the current cursor in each
direction, stopping at the first incompatible snapshot rather than skipping it.
Unsafe clipboard groups are removed when a physical source changes. Source
history replays revalidate ranges, source files and locks. If an unavailable
recording blocks replay, Edit > Discard source undo/redo history… can discard
that asset's dependent chain after confirmation without affecting current edits
or other sources' history. Collection refreshes preserve the selected unchanged
source's marks, record range and scrub position.
Metadata-only edits update the document/save generation and search without
invalidating preview caches.

Templates use a separate .crypticvideo-template file and the existing portable
project serializer. Layout-only templates retain sequence and track settings,
bins, smart collections and mixer settings but omit clips, media, time
automation (including track/master VST3 parameter keys), markers and multicam definitions. Content templates retain source
references and edits. Both omit review records and manual pre-render ranges.
Creating from a template opens an untitled project; the template itself is
never the target of ordinary Save. Templates are not media archives.

## Manual regression matrix (Windows)

- Set source corrections, add two ordered effects, bypass/reorder them, and
  verify two instances in different sequences update while clip-local grades
  and masks remain independent. Check export, proxy playback, render cache,
  nested sequences, scrub and native GPU fallback.
- Test a stereo clip with distinguishable left/right signals; swap and
  duplicate each side, including linked/unlinked audio, VST3 and export.
  Verify unknown/multichannel layouts cannot select unsupported mapping.
- Save named source markers and precise fractional In/Out ranges; reload the
  project, load a subclip and perform insert/overwrite. Verify deletion does
  not affect existing edits and range validation rejects invalid endpoints.
- Find usage across inactive sequences and navigate to a clip. Replace a
  compatible source, then try a short/incompatible file, locked track,
  multicam reference and source-dependent tracking/analysis.
- Save and reopen both template modes; confirm original project path,
  dirty state and media are unchanged, and normal Save asks for a new path.
- Verify relink, conform, autosave/recovery and full-media archive preserve
  source data; older projects open with neutral defaults.

Opt-in graph/model regression cases cover source settings, shared audio/video
filters, stale sampled analysis, partial repair, offline selection, destination
identity and rejection of oversized saves without replacing the previous
valid project, independent source history, shorter replacement compatibility,
GPU fallback planning, inherited preview workload and layout template round-trip.
Project save/read share the same 32 MB limit. Save serializes directly through a
bounded UTF-8 staging stream, before backup rotation or publication. Manual
pre-render region changes also advance the document save generation. For actual FFmpeg coverage run:

`dotnet run --project tests/PlaybackEffectsChecks -- --source-workflow-smoke`

This explicitly generates a 24fps fixture for 60fps draft preview and a four-second stereo/SDR fixture, checks channel
routing and gain, loudness/colour analysis, software preview versus production
export graph and encoded delivery, and nested source effects. No CI/build
workflow is added; compile and run the checks on the Windows development
machine before merging.
