# Professional Project Interchange — CrypticVideo

CrypticVideo's **native project format** remains the only full-fidelity source
of truth. Interchange exports contain portable editorial timelines; effects
which other editors cannot interpret are **reported, not silently claimed to
be transferred**. The File menu offers five distinct formats.

## Supported interchange formats

| Format | Import | Export | Tracks / media | Transition support |
| --- | --- | --- | --- | --- |
| **OpenTimelineIO** (`.otio`) | Yes | Yes | Named video/audio tracks, media paths, gaps, markers, nested stacks, constant speed/freeze | Standard overlapping dissolve via `Transition.1` with rational `in_offset`/`out_offset` |
| **Final Cut Pro 7 XML** (`.xml`, `.xmeml`) | Yes | Yes | FCP7 `xmeml` v1–v5, named video/audio tracks, media `file/pathurl`, clip in/out/start/end, markers and constant forward speed | Video Cross Dissolve and audio Cross Fade `transitionitem`; advanced transitions reported |
| **Modern Final Cut Pro FCPXML** (`.fcpxml`) | Yes (media cuts) | Yes (connected media lanes) | Rational times, source timecode, original media references, markers, explicit picture/audio | Basic static transform/opacity/gain and linear retime; transitions require manual conform |
| **Linked-media AAF** (`.aaf`) | Optional | Optional | OTIO adapter for referenced media | Adapter-dependent; effects and retime export not supported |
| **CMX3600 EDL** (`.edl`) | Yes | Yes | One V1 picture track, cuts, file-path comments, clip names and timecode; `B` events carry linked source audio | `D NNN` dissolve duration, compatible `M2` speed lines; wipes are imported as cuts with warnings |

**Not supported:** embedded AAF essence, FCPXML bundles/compound and multicam edits, Premiere's proprietary XML extensions, native effect plugins,
masks, grading, most advanced transitions, nested FCP7 XML references and
round-tripping complex titles/graphics without a rendered intermediate.

For more than one video layer or complex audio, **prefer OTIO or FCP7 XML**.
For colour grading handoffs and simple picture conform, **EDL** is useful but
cannot represent the full timeline. Editing speed ramps are approximated
as constant speeds for portable formats and reported.

## Export

1. Open the sequence to hand off.
2. Choose **File → Export Timeline (OTIO / FCP7 XML / FCPXML / AAF / EDL)…**.
3. Select `.otio`, `.xml`/`.xmeml`, `.fcpxml`, or `.edl` in the save picker.
4. A compatibility report appears if unsupported material is detected.
   It is also written to `<export_filename>.report.txt`, next to the
   exported file, when writable.

Notes identify lost/approximated animations, grades, stack effects,
transforms, masks, titles, adjustment layers, unsupported transitions,
track mixer operations, missing media, overlap splits, unsupported source
retimes and EDL clips not present in V1. The export never changes the
native sequence or its project file.

The timeline can have **multiple overlapping clips on one CrypticVideo
track**. OTIO and FCP7 XML receive separate extra tracks for unrelated
overlaps to keep their edit graph valid. Supported adjacent dissolve
overlaps stay in the same track with a native dissolve element.

## Import

1. Choose **File → Import Timeline (OTIO / FCP7 XML / FCPXML / AAF / EDL)…**.
2. Choose a file. Imported edits become a **new sequence**, never replace
   your active sequence.
3. Existing project media are reused by path; supported online sources
   are probed/imported. Missing sources are represented as **offline media**
   and can be relinked in the Media panel.
4. Confirm the compatibility report and inspect the imported sequence
   before using it for final output.

Both OTIO and FCP7 XML use percent-encoded file URIs. Relative media
paths are resolved relative to the interchange file's folder. Network
URLs are **not downloaded**. CMX3600 identifies media from
`* SOURCE FILE:` or `* FROM FILE:` comments; if none exists, a
filename-style `* FROM CLIP NAME:` may be resolved relative to the
EDL folder. **Reel names such as `AX` are never guessed as filenames.**

EDLs rarely declare an exact rational frame rate. The importer uses
the active sequence rate, with standard 29.97/59.94 selection for
drop-frame mode where possible. If handing off 25fps, 23.976fps or
59.94fps, **set the project's active sequence rate accordingly before
import**, and verify first/last source and record timecodes. EDLs
with a record timecode start of `01:00:00:00` are rebased to local
sequence zero.

### OTIO transition semantics

A regular overlapping dissolve is serialized as `Transition.1`, with
`transition_type = "SMPTE_Dissolve"` and `in_offset + out_offset`
equal to the overlapping duration. During import the incoming clip
begins at the previous end minus the transition overlap, with its
video fade-in reconstructed in the editor. An unsupported transition
keeps the edit timing but emits a warning, rather than pretending to
reproduce a specialized wipe/shader.

### FCP7 XML transition semantics

The exporter uses `xmeml version="5"`, a standard `file/pathurl`
reference, clip `start/end/in/out` frames, and `transitionitem`
with a Cross Dissolve or audio Cross Fade effect. Old `<!DOCTYPE xmeml>`
declarations are ignored **without resolving external entities**.
The importer recognizes transition-boundary `start=-1` values where
enough timing information is available. Complex filters and camera
time-remap data require manual reconstruction.

### Security and limits

- 64 MiB file cap for text-based interchange; no network downloads.
- Secure XML parsing without external entity resolution or DTD processing.
- Bounded import traversal/clip event counts, existing project sequence
  and track limits, explicit path validation and rejection of unknown
  XML/JSON structures.
- Files are not extracted/executed; referenced media is probed through
  the existing safe media ingest path.

## Regression and manual acceptance

Run the existing opt-in console harness from the repository root:

```powershell
dotnet run -c Debug --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj
```

The harness now has **24 checks**, including interchange cases:
- URL encoding for source filenames with spaces and `#`.
- OTIO multi-layer/marker/dissolve export → import → native sequence build.
- FCP7 XML 29.97 DF, source URLs, multi-track and dissolve round-trip.
- External FCP7 XML DOCTYPE, reused `file id` and unknown filter warnings.
- CMX3600 dissolve/media-path/`B`-channel audio round-trip.
- Safe rejection of EDLs with no path or modern FCPXML as legacy xmeml,
  plus explicit warnings for non-portable grading and animation.

**Manual Windows test matrix:**

1. Create a 25fps and a 29.97 DF test project with 2 video tracks,
   an independent dialogue/audio track, linked source audio, markers,
   gaps, 15-frame cross dissolve and 2 other effect clips.
2. Export OTIO. Open the text in an OTIO-compatible editor; verify
   `Timeline.1`, `Track.1`, `ExternalReference.1`, `Transition.1`,
   timings, media URLs and stack order. Import it back into a clean
   CrypticVideo project, relink files, compare frame boundaries.
3. Export FCP7 XML and import in an XML-interchange-capable NLE
   (Final Cut Pro 7 or a tool that supports `xmeml` v5, not FCPXML).
   Verify 2 video/1 audio layers and transitionitem semantics.
   Import the same file back into CrypticVideo.
4. Export CMX3600 EDL for V1, import back. Check that gaps, source
   start/end, speed M2 annotations, dissolve D lengths and record
   timecode rebasing are correct; note non-V1 omissions.
5. Export an intentionally unsupported keyframed Gaussian blur,
   HDR grade and nested title. Confirm the loss report is displayed
   and written beside the export and identifies the missing effects.
6. Import offline media and a path with `#`, spaces and non-ASCII
   characters. Confirm placeholders can be relinked and existing
   media with matching paths is reused.
7. Test audio-only events, B-channel events, linked audio and embedded
   audio in each format. Verify no duplicate sound appears on playback.
8. Import malformed OTIO, non-XML text, modern FCPXML, files over 64 MiB,
   and FCP7 XML with a DOCTYPE referring to a remote entity. Nothing
   should fetch a network resource or corrupt the active sequence.
9. Inspect the imported frame boundaries at 23.976, 25, 29.97 DF,
   30, 50, 59.94 DF and 60fps; check for cumulative one-frame drift.
10. Save/reopen the imported project, play through overlaps and render
    an export; compare source ranges and audio placement with the
    original project.

No CI workflows or build checks were added. Run Windows/.NET compilation
and the above manual tests on a real workstation before merging; the
source-only changes cannot guarantee 1:1 interpretation by every NLE.

## Modern FCPXML (PR 18 initial implementation)

The new adapter targets the media-cut subset of FCPXML 1.10. It reads original-media URLs (and legacy asset src), rational source and record times, nonzero sequence timecode, connected asset-clip offsets, media component selection and markers. Export uses a gap-based spine with separate connected picture and sound lanes, with compatibility notes. It does not claim a faithful native FCP magnetic storyline, nonlinear retiming, dissolves, compound clips, multicam, roles or arbitrary effect mapping. Inspect every reported loss. The optional AAF adapter is externally installed, not bundled. The new tests exercise a rational-frame round trip and independent external XML coordinates; Windows compilation and real Final Cut Pro/Resolve exchange are still required.


## Optional linked-media AAF
Install into a dedicated trusted Python environment on Windows:
~~~powershell
py -m venv C:\Tools\CrypticAaf
C:\Tools\CrypticAaf\Scripts\python.exe -m pip install opentimelineio otio-aaf-adapter
$env:CRYPTICVIDEO_AAF_PYTHON = "C:\Tools\CrypticAaf\Scripts\python.exe"
~~~
Launch CrypticVideo from that environment. The adapter is invoked without a shell, with a two-minute conversion limit and 64 MiB input/output checks; no installation or media copying is automatic. AAF output is a binary linked-media reference, not embedded audio essence. Generated MobIDs require destination conform; validate in Avid/Pro Tools/Resolve. See https://github.com/OpenTimelineIO/otio-aaf-adapter for supported features. Actual adapter compatibility, source IDs and cross-NLE round trips are qualification work, not guaranteed.

Offline conform uses an exact basename, nonzero source timecode, stream compatibility and adequate duration; ambiguity retains an offline placeholder. CMX EDL exports now include a rational rate comment (ignored by other editors) and per-file eight-character reel identifiers. FCPXML translates static normal-blend opacity and audio gain; animations, asymmetric transforms and compound edits still require manual recreation.

The FCPXML adapter now maps simple two-point linear time maps (including reverse/freeze) and static normal opacity and audio gain; nonlinear maps are reported. Explicit video-only clips suppress implicit sound. FCP7 source in/out are interpreted using the clip/file rate for mixed-rate sequences. Regression contracts exercise mixed-rate XML, static adjustments, linear retiming, silent picture-only edits, ambiguous conform and binary AAF signature rejection. These are source-level tests pending execution.

Static uniform transforms now map through FCPXML frame-height percentages and Y/rotation conventions. Non-uniform, anchored or animated transforms are explicitly reported. The regression harness also checks portable cut geometry at every supported standard frame rate across OTIO, xmeml, FCPXML and CMX EDL; EDL record origin is intentionally rebased.

## P1 review corrections

Interchange imports stage all compositions and media before synchronous publication. Failed imports roll back only their own collection mutations. Existing media must cover source length and required streams; offline media expands without changing its stable ID. AAF missing references retain source MobID/name in offline placeholders; without a known identity each offline edit stays separate rather than guessing a match. AAF/OTIO collections import all compositions. FCPXML handles split audio source/record ranges, asset-default duration and numeric blend mode, retains unsupported primary story intervals as gaps and conservatively leaves unrepresentable component selections muted with warnings. Source timecode is interpreted at the native nominal rate before conversion. New regressions cover these paths; real AAF conversion and Windows UI transaction tests remain necessary.

### Verified placeholder relinking

Offline interchange status, source identity and unresolved EDL timecode coordinates persist in project files. A file reappearing at its original path does not implicitly promote provisional metadata. Relink it through the media panel, which probes the file and verifies all existing source intervals before committing. For offline EDL imports the original absolute timecode coordinates are retained until relink, when the verified native source origin is subtracted once, preserving timeline placement. The operation rejects incompatible streams, timecodes, locked tracks or source annotations that cannot safely be rebased, and drops incompatible undo/clipboard snapshots. Direct path resolution rejects ambiguous matches, including active/original aliases. AAF sources without a locator remain explicitly offline until manually relinked.

### Media availability and editorial audio safeguards

Interchange placeholders remain offline until verified relink; media analysis, conform and Explorer placement now observe that state. Direct path reuse and probing check every declared nonzero source origin in addition to stream and range coverage; conflicting declarations are rejected. Zero-valued file-relative ranges are not assumed to be physical zero timecode. Picture-only EDL edits suppress embedded audio, and relinking a provisional picture-only source to footage with audio preserves silence, including old clips and history snapshots. Locked clips requiring a mutation block the relink until unlocked.

### Sequence graph integrity and large imports

Before resolving media or constructing sequences, validate every normalized nested definition, rejecting cycles, conflicting identifiers and excessive depth or event count. Repeated identical keyed definitions are shared even when their instance names differ. Audio/video pair matching indexes record geometry, source identity and speed, and uses sorted source positions with a successor index so repeated or consumed candidates do not cause quadratic scanning. Parsing and sequence construction use detached worker data; media aliases and fallback conform identity are revalidated before publication. All interchange exports, including AAF through OTIO, block unresolved absolute EDL source timecodes in reachable sequences until relink. Native project saves remain supported.

Imports also undergo native project admission (total clip/media/sequence limits, combined save-document validation and bounded serialization) before publication. Nested references that cannot be represented by the native clip-derived child duration are explicitly rejected, rather than creating unrenderable sequences. Media collection notifications are batched through the synchronous publication transaction, then restored before any compatibility dialog. The project revision and freshly probed file stamps are checked before commit.

### Composition and source selection safeguards

FCP7 XML imports all top-level timelines, including project/bin children, with independent sequence timebases and a shared file definition table. Nested XML sequence definitions are not treated as independent compositions. Conflicting file identifiers and ambiguous OTIO media selections are rejected; a valid explicitly active reference is never replaced by another source. Nested audio references to silent built sequences are reported and omitted without shifting later edits. Regression fixtures exercise all three cases. The single-plan FCP7 API explicitly reports when it selects only the first composition.

### Nested audio ownership and FCPXML audio-stream safety

Nested picture references with a separate overlapping audio reference to the same child default to picture-only, including split edits that cannot be linked. Nonoverlapping uses retain embedded audio unless explicitly suppressed. Explicit OTIO instance ownership is preserved, and embedded nested sound is exported as a separate audio track. Native render capture and preview honor suppression. FCPXML declared multi-source or unsupported source selections are muted with compatibility notes, and the builder checks verified stream counts rather than equating HasAudio with one source. Legacy online media are re-probed during import if required. Offline FCPXML audio placeholders retain a single-stream requirement and cannot be promoted to a multi-stream recording. FCPXML export omits multi-stream or unverified audio rather than implying the native first-stream playback represents every source. Relink/reimport legacy media to verify stream counts before exporting audio. No new arbitrary audio-stream routing is claimed.

### Dissolve identity and channel validation

EDL paired dissolve comments distinguish outgoing FROM FILE and incoming TO FILE/SOURCE FILE. Outgoing clips are extended only when an indexed match agrees on path, record endpoint and unity-speed source endpoint; otherwise the explicit outgoing handle is represented separately. Unresolved or incompatible handles are warned cuts. Required handle ranges are checked during media resolution and sequence construction. FCPXML carries declared single-stream channel counts through planning and compares them against the probed physical first stream. Mismatches or unverified counts leave audio muted. Offline constraints survive project save and relink, and incompatible declarations are rejected rather than overwriting prior requirements.

Explicit reordered or separately routed audio components are not treated as native channel order, even when the total channel count agrees.

Verified first-stream channel topology also survives later source switches, conform and trimmed archive validation. A previously verified single stream cannot become multiple streams without importing the recording as separate media. Legacy unknown counts remain unasserted.
