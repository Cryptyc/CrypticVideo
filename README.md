# CrypticVideo — dedicated audio workspace milestone 0.25.0

Windows-focused video-editor shell built in C# / Avalonia 11.3.22 (.NET 8).
The preview monitor supports GPU compositing of overlapping video layers
through FFmpeg CUDA on supported NVIDIA hardware, plus optional D3D11VA
video decoding, with automatic CPU fallbacks and clip-local animated effects.
The preview now composites V1–V3 video layers and mixes A1/A2 audio in realtime,
with individual track processing and a master stereo bus; project saving, linked editing,
filmstrips, waveforms, full MP4 export and lightweight proxies are supported.

## Advanced timeline editing — PR A (0.14)

The timeline has a tool chooser beside **TIMELINE**; the standard Select tool
still uses the original drag-to-move and edge-to-trim gestures.

- **Track locking:** click the **L** button on any track header. It becomes
  a red **X** when locked. Locked tracks cannot receive imported or pasted
  clips, lose clips through delete/split/ripple delete, or be affected by
  linked or advanced edits. Locks are undoable and saved in the project.
- **Timeline markers:** press **M**, choose the Marker toolbar button, or
  use Edit → Add/remove marker. Add at the current frame; press again at
  that frame to remove. Drag a gold ruler marker to reposition it, or
  double-click it to change its name. Markers participate in snapping
  and edit-point navigation, are saved in the project, and undo normally.
- **Ripple tool (R):** drag a clip's *left or right edge*.
  The edited clip keeps its start time for a left ripple; its source in
  and duration change, and following clips across all tracks shift in time
  to keep the cut closed. Markers after the edited clip follow the shift.
  A locked downstream clip rejects the entire operation.
- **Rolling tool (T):** drag the shared cut between two adjacent clips.
  The left clip grows or shrinks while the right clip's start, duration and
  source-in move in the opposite direction. Total duration is unchanged.
- **Slip tool (Y):** drag a clip body to change which source frames/samples
  it displays *without changing its start or length*.
- **Slide tool (U):** drag a clip body between two touching neighbours.
  Its start changes while the preceding clip's end and following clip's
  in-point adjust to keep the covered timeline interval unchanged.
- **Select tool (V):** restore ordinary move/trim. The advanced tools preserve
  link-group geometry, respect source handles and minimum one-frame clips, and
  reject partial edits of linked or locked groups. Shift bypasses snapping.

**Keyboard:** Left/Right move one frame; Up/Down jump to previous/next clip
edge or marker; PageUp/PageDown jump between named markers; **J** starts
reverse still-frame shuttle, **K** stops, and **L** plays forward. Space still
toggles playback; existing Ctrl+K split, Ctrl+Z/Y undo/redo, and other
shortcuts are unchanged. Reverse shuttle is an image-seek mode (no reverse
audio), not a realtime FFmpeg reverse-audio transport.

Project files are **version 3**. Version 1 and 2 projects still open with
all tracks unlocked and no markers. Audio settings and clip automation
remain unchanged. The full model and marker/lock state participate in
the existing undo history and autosave.

### Advanced editing manual regression checklist

1. Lock A1, then select its linked V1 video: split, delete, and move should
   refuse to modify either partner. Unlock A1, repeat, and undo both edits.
2. Lock A2 with a future clip and attempt to ripple trim or ripple delete
   an earlier V1 clip. Neither the audio nor the video should shift.
3. With adjacent compatible source clips on V1 and A1, roll their shared
   cut in both directions; verify the two tracks remain aligned, source-in
   is correct, and sequence end time is unchanged.
4. Right ripple a clip by a second and then left ripple by a second:
   subsequent clips and markers should move; source-in must never go
   negative or past source length. Undo/redo should restore the markers.
5. Slip a source with extra handles: only content in/out changes. Slide
   a clip between two contiguous neighbours: the neighbours' trims change
   while the occupied timeline span remains constant. Check keyframes and
   audio fades still work after releasing a drag.
6. Add, drag, rename and remove markers; save/reopen and verify labels,
   positions, locks, audio controls, and keyboard navigation. Open a
   version-2 project and check all tracks start unlocked.
7. Try importing media, a title, and pasting onto locked tracks; none
   should partially insert a video/audio link pair. Test J/K/L transport,
   frame stepping, edit-point/marker navigation and seek cancellation.

## Drag files directly from Windows File Explorer onto the timeline

Drag local media files from **Windows File Explorer** and drop them directly
onto an unlocked timeline track at the intended time. You do not need to
import them into the Media Bin first.

- Video and images go onto **V1–V3**. Audio goes onto **A1–A2**.
  Video containers with audio can also be placed on audio tracks when they
  contain a usable audio stream.
- The timeline highlights the potential position while dragging. Drop
  location is **frame-aligned**, respects track locks and supports gaps and
  intentional clip overlaps. Unprobed media uses a five-second placement
  placeholder; its actual length is used after FFprobe finishes.
- A dropped file is **probed and imported automatically**. Previously imported
  files are reused rather than duplicated. Video with embedded audio creates
  the same linked video/audio pair as a Media Bin drop.
- Multi-file drops are placed **sequentially** on the chosen track. Unsupported
  files and incompatible media streams are skipped with a status message.
- Placement is undoable as a timeline operation. Undo removes the placed clips
  but leaves newly imported assets available in the Media Bin.
- Drops on the Media Bin or elsewhere in the main window retain the existing
  **import-only** behaviour.

### Explorer drop regression checks

1. Drag a new MP4 from Explorer to an empty V1 location and confirm a new
   video clip plus linked A1 audio, at the correct frame. Check Media Bin
   contains the new file, preview works and undo removes both clips.
2. Drop the same MP4 again; verify no duplicate Media Bin asset and the
   second clip is independently selectable.
3. Drop WAV/MP3 onto A2 and an image onto V3. Check both are compatible.
   Try WAV onto V1 and JPG onto A1; neither should be placed.
4. Lock V1, then try an MP4 drop onto it. Unlock V1, lock the companion A1
   track and try again. No partial video/audio pair should be created.
5. Drag multiple files from Explorer; verify sequential placements and
   a useful summary when a file is unsupported or invalid.
6. Drop files onto the Media Bin itself; verify they import without
   creating timeline clips. Save/reopen the project and verify source
   paths, clip positions, and linked groups persist.

## Continuous preview and audio-device synchronisation

A **single WaveOut output** now plays the entire captured sequence. FFmpeg
composites 60-second windows for bounded memory/input-count usage, but the
decoder workers start ahead of the playhead and feed **one persistent PCM
buffer** and a bounded video-frame queue. The UI no longer restarts the
player when the 60-second window ends.

The preview uses the device's **played-byte position** (48 kHz, 16-bit
stereo), not a separate wall-clock stopwatch, to schedule 30 fps video
frames. If video decoding stalls, late frames are dropped to recover A/V
alignment instead of allowing video to run behind the sound. When there
is no usable audio device, preview continues using a monotonic timer.
The sample-accurate PCM length of each window is calculated from the
global sequence sample positions, preventing accumulated truncation
drift over many windows. Normal user seeks or effects changes still
start a new captured render.

The output device remains open across clip cuts, overlaps, silence and
decoder windows. FFmpeg's individual audio filters are still recreated
at each *internal* 60-second window: very sensitive effects such as
denoise/compression may expose a short state-reset artifact at those
rare boundaries. This is distinct from the previous stop/reopen gap.

### Continuous playback manual regression checks

1. Create a 2+ minute sequence with a visible motion or running clock and
   continuous music. Play from ~55 seconds through the old 60-second
   boundary and the next cut. Confirm no new playback start or audio
   device reopening, and no growing lip-sync drift.
2. Repeat across more than two windows, then in black gaps, audio-only
   sections and clips overlapping on V1/V2/V3.
3. Seek into the middle of a long timeline, then try pause/resume,
   J/K/L transport, frame stepping and changing the active proxy/GPU
   setting. Verify obsolete FFmpeg tasks exit and newer generations
   never display an old frame.
4. Run with the GPU backend enabled, then force a GPU decode fallback:
   verify the audio stream continues on the same device and the image
   resumes at the correct timestamp.
5. Temporarily select an unavailable audio output device and verify
   that a video-only preview still advances. Test mute/solo, the master
   limiter and volume changes.
6. Compare a few frames near cuts and transitions with the exported MP4.
   Ensure the last audio tail finishes before the player reports the
   end of the entire timeline.

## Colour correction and grading (0.16)

Select a video clip (V1–V3) and open **COLOUR CORRECTION & GRADING**
in Clip Properties. Grading is non-destructive and per clip. The
**same FFmpeg filter graph** drives paused preview, realtime playback
and export; source media is never rewritten.

- **Primary controls:** Exposure in stops (-2 to +2), Contrast
  (0.5–1.5), Saturation (0–2), Gamma (0.5–2), Vibrance (-1 to +1),
  Temperature (warm/cool), Tint (green/magenta), Shadows and Highlights.
- **Looks:** Neutral, Cinematic, Warm, Cool, Vintage and Punchy.
  Changing a slider marks the look **Custom**, retaining other values.
- **Enable grade** bypasses corrections for A/B comparison without
  losing them. **Reset grade** returns to neutral, independently of
  full clip **Reset all**.
- Grade settings persist through save/reopen, autosave, undo/redo,
  copy/paste and split. Locked video tracks cannot be graded. The
  timeline shows **FX** for an enabled, non-neutral grade.
- Project JSON version **4** stores a clip-local grade. Version 1–3
  files open with neutral defaults; non-finite or invalid grade
  values are rejected. Audio tracks are unaffected.

The FFmpeg 9 pipeline applies existing style presets, then exposure,
contrast/saturation/gamma, vibrance and tonal colour balance before
video transforms, opacity, fades and compositing. Neutral or disabled
grades add no filter cost. From v0.24 the dedicated Color workspace
also supports editable RGB curves, three-way wheels, .cube LUT import and
composited 8-bit preview scopes; HDR colour management remains future work.

### Colour grade regression checklist

1. Adjust exposure, contrast and temperature on a video clip; verify
   still preview, playback and exported MP4 show the same correction.
2. Apply Warm, Cinematic and Vintage; move Saturation and confirm that
   the look changes to Custom without resetting other settings.
3. Bypass grade and enable it again; verify values are retained.
   Reset grade and confirm the image returns to normal.
4. Copy/paste and split a graded clip; edit a single copy, undo/redo,
   and confirm other copies do not change.
5. Save/reopen and verify values and look selection; load a v1/v2/v3
   project and confirm neutral defaults. Test invalid saved values.
6. Lock the track and verify controls are disabled. Check title
   overlays, audio tracks, and mixed layers still work.
7. Test with proxy enabled and export at full resolution using the
   bundled FFmpeg 9 binary.
8. Run `powershell -ExecutionPolicy Bypass -File scripts\\Test-ColourGrading.ps1`
   to verify bundled FFmpeg handles neutral, cinematic, warm and
   extreme grade chains and actually changes output pixels.

## Options: timeline thumbnails and export encoding

Open **Options → Preferences…** to change editor-wide preferences. Choices
are stored at `%LOCALAPPDATA%\\CrypticVideo\\editor-settings.json`, not in a
project file, and persist between launches. A missing or invalid settings
file falls back to the defaults.

### Timeline thumbnails (default: First frame only)

- **First frame only (recommended):** Each visible video clip displays one
  thumbnail at its actual clip start, decoded at that clip's **Source In**
  time. A clip trimmed to the middle of a source therefore shows the new
  first frame, not the beginning of the original recording. Only one image
  is decoded/cached per requested source-in point; the former eight-frame
  chunks are not loaded.
- **Filmstrip:** Restores the previous strip of source thumbnails, decoded
  in up-to-eight-frame chunks across each visible clip.
- **None:** Never requests or displays video thumbnails on the timeline.
  Video clip outlines, labels, FX/transition indicators and audio waveforms
  still appear.

First-frame mode only queues a video decode when the **start of the clip**
is inside the horizontal timeline viewport. Scrolling through the middle
of a long clip does not trigger hidden first-frame thumbnail work.
Changing modes immediately cancels pending timeline cache decodes and
refreshes the timeline. This option does **not** change the preview monitor,
rendered video, waveform calculation, proxy settings or final export.

### Default video export encoding

- **Hardware accelerated (default):** Opens the Export dialog in the
  existing **Automatic** mode: attempt a compatible hardware encoder
  first, then safely fall back to CPU/software encoding if unavailable.
- **Software encoding:** Opens the Export dialog in **Software only**
  mode, without trying NVIDIA/Intel/AMD hardware encoders.

The Export dialog retains its own acceleration selector (Automatic,
GPU only, Software only, Specific encoder). Changing that selector affects
that particular export and does not silently overwrite the saved option.

### Options regression checks

1. Start without an editor settings file. Verify the timeline shows one
   thumbnail at each video clip start and exports default to Automatic.
2. Place a long video on V1, trim its beginning, and inspect the first
   thumbnail. Verify it comes from the new Source In point; zooming out
   should not spawn repeated one-second filmstrip requests.
3. Scroll so the clip's start is out of view, then scroll it into view.
   Verify first-frame requests occur only when its start is visible.
4. Select **Filmstrip** and verify the original repeated thumbnails
   appear across the clip; then choose **None** and verify all video
   thumbnail requests stop while clip labels and audio waveforms remain.
5. Save options, restart CrypticVideo, and confirm both choices persist.
   Open a different project and check the choices are still active.
6. Choose **Software encoding** in Options, open Export and confirm it
   defaults to Software only; change the export dialog to GPU only and
   verify the global option remains Software on reopening Export.
7. Choose **Hardware accelerated** in Options, reopen Export and verify
   Automatic is selected and hardware fallback remains available.
8. With 4K sources and several clips, compare FFmpeg activity while
   navigating the timeline in First frame vs Filmstrip mode.

## Effects Browser — drag and drop onto timeline clips (0.19)

Click **Effects** in the top WORKSPACE toolbar. This opens a **searchable,
dockable Effects Browser** in place of the Media Bin, while preserving the
preview, the timeline and the Clip Properties inspector. Click **Editing**
to restore the Media Bin. The ↗ button can float the Effects Browser just
like other panels, and **Media ↔ Inspector** still swaps dock locations.

**To apply an effect:** drag its tile onto a clip on V1/V2/V3 or A1/A2.
The clip under the pointer receives a highlighted outline; release to
apply the effect and select that clip. Alternatively, select a clip and
**double-click** an effect tile. You can search the browser by effect
name, category or description.

Built-in draggable effects (using the existing FFmpeg/project engine):

- **Video effects:** Black & White, Sepia, Blur, Sharpen, Clear Style.
  These work on imported videos/still images, not audio or title graphics.
  Each drop adds another independently adjustable instance to the ordered stack.
- **Colour looks:** Cinematic, Warm, Cool, Vintage, Punchy, Reset Grade.
  Each drop adds a new editable grade instance that can be reordered
  with video filters. Reset Grade clears stacked looks and the base grade.
- **Video transitions:** Dissolve In, Dissolve Out, Fade From Black,
  Fade To Black. Dropping one applies an initial **0.75-second** fade
  (or a shorter duration for short clips). The Clip Properties inspector
  lets you adjust the duration and kind afterwards.
- **Audio filters:** Gain, Bass, Treble, High-pass and Low-pass; these
  stack independently on A1/A2 with editable parameters.
- **Audio transitions:** Audio Fade In, Audio Fade Out. These apply to
  existing clip-level fade controls rather than creating stack entries.

Drops onto **empty timeline gaps, incompatible clip types, locked tracks,
or the track header** are rejected; they cannot accidentally create new
media or change timeline clip geometry. The existing Explorer-file and
Media Bin drag/drop paths are unchanged. Each successful application is
non-destructive and undoable with **Ctrl+Z**, redoable with **Ctrl+Y**,
saved with the project, and included in the live preview and final MP4
export. The updated inspector reflects the drop immediately.

From v0.22 onwards, video and audio filters are genuinely **stackable**
(including repeatable instances of a single effect). Fade transitions
remain their own timeline controls. The **Color** and **Audio** labels in
the top toolbar remain placeholders for dedicated workspaces.

### Effects Browser regression checks (Windows)

1. Click Effects in the toolbar: confirm the Media Bin is replaced by the
   searchable browser. Search for `sepia`, clear the query, then click
   Editing to restore the Media Bin.
2. Drag Black & White onto a video clip, then Sepia; verify both effects
   are present in order, can be bypassed independently and survive undo/redo.
3. Drag Cinematic onto the same clip; verify colour grading coexists with
   Sepia. Adjust the grade in Clip Properties, then Reset Grade.
4. Drag a video fade onto a short clip and confirm fade length stays within
   the clip. Try a fade on a title clip and inspect the result.
5. Drag Audio Fade In and Out onto A1/A2; confirm audio fading in preview
   and export, with unaffected video and independent linked clips.
6. Try an incompatible effect (video style on A1, audio fade on V1),
   a locked track, an empty timeline gap and the track header. Confirm
   no change and a rejected cursor/status message.
7. With a clip selected, double-click Sharpen in the browser and verify it
   applies once. Switch Editing/Effects, float/re-dock the effects panel,
   and test with swapped Media ↔ Inspector docking.
8. Save and reopen, split and copy a graded/effected clip; verify effect
   values persist independently and Undo/Redo work as expected.
9. Confirm dragging media from Explorer and the Media Bin to the timeline
   still works normally after adding effect drag support.

## Dark UI contrast and readability (0.20)

CrypticVideo now **always uses Avalonia Fluent's Dark theme variant**,
independent of the Windows light/dark preference. The application previously
painted dark panel backgrounds without explicitly choosing the matching Fluent
control theme; when Windows used a light preference, native ComboBoxes,
buttons and disabled fields could display **near-black text on dark panels**
(as seen in Animation Keyframes).

The shared `App.axaml` styles establish a consistent high-contrast palette
for **buttons, dropdowns and dropdown items, text fields, checkboxes,
menu items, list selection, tooltips and splitters**. Key improvements:

- Light foreground text and visible control edges even on nested dark panels.
- Clearer hover, pressed, selected and keyboard-focus states (blue focus
  outlines); the existing blue primary actions retain their distinctive colour.
- Disabled buttons/fields remain visibly unavailable, but their captions
  retain enough contrast to read what they would do.
- Improved secondary text in workspace navigation, timeline toolbars, status
  messages, Media Bin metadata, inspector hints and Export dialog descriptions.
- The **Animation Keyframes** section no longer disables its entire visual
  tree when there is no selected clip. The chart/help text remain readable;
  editing buttons and the property selector are individually enabled only
  when appropriate. Locked clips cannot be edited in the graph or via the
  keyframe/easing controls.

The change affects only UI rendering and control states, not project saves,
clip effects, keyframe data, export encoding or FFmpeg preview behaviour.
The dark style applies to **all app windows and floating panels**, including
Options and Export, and works on Windows set to either Light or Dark.

### Contrast regression checklist (Windows)

1. Change Windows to **Light** and launch CrypticVideo. Ensure dropdown
   values, arrows, buttons and disabled controls remain light-on-dark;
   repeat in Windows Dark mode.
2. Open the Clip Properties inspector **with no selected clip** and scroll
   to Animation Keyframes: heading, dropdown label, navigation buttons and
   empty graph message must remain readable. Editing actions remain disabled.
3. Select a video clip. Check Rotation/Zoom, keyframe controls, grade sliders,
   combo popups, hover/press/focus, and keyboard navigation. Locked tracks
   must disable editing without obscuring the chart or captions.
4. Open **File**, **Edit**, **Options**, and an effects/dropdown list. Verify
   normal and highlighted menu text, selected rows, and tooltips are legible.
5. Inspect the Media Bin, Effects Browser, workspace toolbar, timeline labels,
   status bar, Export dialog, Options dialog and floating Clip Properties.
6. Change hover, focus, selected and disabled states; verify controls remain
   visibly distinct and no light-on-light or black-on-black text is shown.
7. Confirm playback, audio controls, colour grade, drag/drop editing, Undo,
   project save/load, and export continue to work as before.

## Nested sequences and multi-sequence projects (0.21)

CrypticVideo projects can contain multiple independent **named sequences**,
all sharing the same imported Media Bin. Each sequence owns its clips,
timeline position, zoom, markers, track locks, audio track mixer and master
audio settings. You can assemble a sub-edit once, then use it inside another
timeline without rendering an intermediate file.

### Editing workflow

- In the top **SEQUENCE** toolbar, select a sequence to edit.
- Click **+ New** to create a fresh sequence; **Rename** changes its display
  name without breaking references in other sequences.
- Switch back to the parent timeline, position the playhead, and click
  **Nest…**. Select an existing source sequence and V1/V2/V3, or A1/A2
  if the source contains audio. The source is inserted at the playhead.
  When a video sequence contains audio, CrypticVideo inserts a linked
  companion audio clip on the corresponding A1/A2 track (both must be
  unlocked).
- Nested clips are drawn in a distinct blue-grey style with the **▣**
  marker. **Double-click** a nested clip to open its original sequence.
- Edit the source sequence and switch back. Every instance of that source
  reflects its latest edits on the next preview, playback or export.
  Parent-level clip effects, colour grades, fades, trim and audio gain
  still work on the nested clip as a whole.

### Rendering and project format

The FFmpeg renderer composes each nested sequence as a separate video/audio
**subgraph** first. Its V1/V2/V3 layers and A1/A2 mixer are completed
inside the subgraph before the parent treats it as one clip. This preserves
child overlays, internal timing, fades, track mute/solo, gain, master audio
and nested audio, rather than improperly interleaving child layers with
parent tracks. The same recursive graph is used by paused preview,
continuous playback and final MP4 export. Input clips still use the
existing bundled FFmpeg. No externally rendered intermediate sequence
files are required.

Preview windows recursively slice into the relevant child timeline range
so seeking late into a nested sequence does not force rendering from its
beginning. The existing editing proxy lookup also applies to nested
media inputs. For reliability, a preview containing nested sequences
uses the software decoding path; final export's existing hardware
**encoding** selection is unaffected.

The nested-sequence project format was introduced in version 5
(and remains supported by the current version 7 reader). It stores the list
of sequences, active sequence ID and stable sequence-reference IDs on
clips. Opening v1–v4 projects automatically imports the old single
timeline as Sequence 01; saving writes v5. Save/load, clipboard and
undo/redo preserve nested references. Each sequence retains its own
in-memory undo history when you switch between them.

Recursive reference cycles are prohibited (including indirect cycles
A → B → C → A), so the graph remains finite. A source must contain video
to be nested on V1–V3 and audio to be inserted onto A1/A2. Source sequence
duration is calculated from its current clip end times. Parent reference
durations are fixed when inserted: if you later shorten a source below
the trimmed reference, shorten the reference too before rendering.

**Current limits:** up to 128 sequences, 100,000 total clips, 256
expanded FFmpeg media inputs per render, and 24 hours per sequence.
Repeated use of a child sequence currently duplicates its FFmpeg media
inputs in the graph; deeply nested or heavily reused sequences can
therefore consume substantial CPU and memory. A source sequence's
thumbnail is currently a labelled nested clip rather than a composited
filmstrip. This milestone does not introduce a separate cache of
pre-rendered nested proxies or arbitrary frame-rate timelines.

### Nested sequence regression checklist (Windows)

1. Open an existing v4 project and save as v5. Reopen: the original
   timeline, markers, mixer, keyframes and selection history should remain.
2. Create Sequence 02, import two video clips and an audio clip, and edit
   them with a transition, colour grade and track mixer adjustment.
3. Switch to Sequence 01, **Nest…** Sequence 02 on V1, then nest again
   on V2 at a later playhead position. Ensure both references display the
   same source with correct trimming, overlays and audio.
4. Double-click a nested clip to open Sequence 02, change its contents
   and return to Sequence 01. Confirm the nested video and audio update
   in paused preview, playback and export.
5. Insert a nested source that contains audio; confirm linked A1/A2
   audio appears and is not played twice. Mute/solo child tracks and
   parent tracks to verify each mix behaves independently.
6. Trim, split, copy and paste a nested clip; verify SourceIn, duration,
   parent transforms, fade handles and independent undo/redo histories.
7. Try to nest Sequence 01 in itself, then create A → B and attempt B → A.
   Both operations should be rejected without changing the timeline.
8. Save/reopen, switch between sequences and export the parent with
   hardware-first and software-only encoding. Check track layering,
   audio, video length, and that no intermediate sequence file is needed.
9. Test an audio-only sequence on A1/A2, attempt to put it on V1 (reject),
   and test locked destination or linked-audio tracks (reject).
10. Seek to a late timestamp in a long nested clip and scrub while
    proxies are enabled; verify only the relevant child window is decoded.

## Ordered, stackable video and audio effects (0.22)

CrypticVideo now supports a **non-destructive, ordered effect stack per clip**,
rather than allowing just one visual style and a single colour look.

Use **Effects** to open the searchable browser, then drag any visual or
audio filter onto a compatible timeline clip. Drop the same filter again to
create another *independent* instance. Alternatively, select the clip, open
**Clip Properties → ORDERED EFFECT STACK**, choose an effect and click
**+ Add**. Effects process from **top to bottom** in the list; moving
them changes the FFmpeg filter order in preview **and** export.

Each instance has a stable ID and its own editable controls:

- **On** bypasses/re-enables the instance without losing its values.
- **↑ / ↓** reorders the instance relative to the others.
- **⧉** duplicates an effect with independent state.
- **×** deletes that instance.
- **Parameter slider** adjusts intensity/gain/frequency, including different
  values for duplicates of the same filter.
- **Colour Look → Adjust colour parameters** opens individual exposure,
  contrast, saturation, gamma, temperature, tint, shadows, highlights and
  vibrance sliders, plus the top-level look strength slider.

**Available video filters:** Black & White (adjustable grayscale strength),
Sepia (strength), Blur (sigma), Sharpen, Exposure, Contrast, Saturation,
Gamma, Vibrance and colour-look instances (Cinematic, Warm, Cool, Vintage,
Punchy). **Available audio filters:** Gain, Bass, Treble, High-pass and
Low-pass. All use whitelisted FFmpeg filters; project data cannot inject
arbitrary filter expressions.

A clip supports up to **32 stacked effect instances**. Video effects apply
to video and still-image clips; audio filters apply to audio clips. Title
graphics and transition handles retain their existing controls. **Clear
Style** removes stacked Black & White/Sepia/Blur/Sharpen instances and
clears the old base-style setting; **Reset Grade** removes stacked colour
looks and resets the base grade. **Reset all** clears the entire effect
stack alongside existing clip effects.

The old **Base style** and **Base colour grade** inspector controls remain
for backward compatibility and run before the ordered stack; transforms,
opacity and transitions are applied after the video stack. Existing v1–v5
projects load unchanged, including multi-sequence/nested projects from v5.
Saving writes **.crypticvideo version 7** (from v0.24; original stack
support used v6), persisting ordered effect
instances, enable states, parameters and independent colour grades.
Undo/redo, cut/split, copy/paste, save/load, nested sequence references and
render capture preserve the complete stack. Audio stack processing happens
after the original clip volume, before fades and the track/master mixer.

### Stackable effects manual regression checklist (Windows)

1. Drag **Blur**, **Sepia**, **Blur** onto one V1 clip. Confirm three
   independent rows and that reordering and two different blur amounts
   visibly change preview/export.
2. Toggle **On** for just one instance, undo/redo the bypass, then remove
   and duplicate another. Confirm no effect parameters are lost and each
   edit creates a usable history step.
3. Add Warm and Cool colour looks to the same video clip, change individual
   strengths and detailed colour parameters, then reorder the looks.
   Ensure the old base grade remains independent.
4. Drag Gain, Bass, Treble, High-pass and Low-pass onto an A1 clip.
   Change values and reordering; confirm the audio is audible and changes
   in both continuous playback and export.
5. Use a video clip with embedded audio but **no separate linked A1/A2
   audio clip**. Apply visual filters, export and confirm its source audio
   remains audible and doesn't enter the visual filter graph.
6. Apply Clear Style, Reset Grade, and Reset all; confirm the intended
   groups are cleared, including duplicate instances. Undo each action.
7. Split a filtered clip, copy/paste another instance, and check that each
   clip has an independent ordered stack and that duplicated IDs are not
   generated by explicit 'Duplicate' actions.
8. Save and reopen with the current project schema. Verify order, enabled flags, parameters
   and custom colour looks; open an older v5 nested-sequence project and
   verify its original clips still load with empty stacks.
9. Nest a filtered sequence within another and export. Confirm the
   child-effect order remains intact; ensure parent effects can stack
   separately from source effects.
10. Test locked tracks, incompatible drag targets and the 32-effect limit.
    Confirm no invalid clip modifications are accepted.

## Playback and scrubbing performance (0.23)

This release optimizes the **existing FFmpeg composite preview pipeline**;
it does not change the final export renderer, project format, visual effects
or colour grading; the separate CUDA compositing milestone adds GPU blending.

### Stream-aware FFmpeg inputs

The real-time player normally uses **two independent FFmpeg workers**:
one builds the video composite (V1–V3 and any nested video sequence), and
the other mixes the audio bus (A1/A2 and linked/embedded sound).
Previously **both workers opened every source file** in the timeline
slice, even if that source could never contribute to their output.
Extra open decoders increase CPU and disk pressure, particularly with
4K multi-track footage and lots of audio clips.

The new `TimelinePreviewGraph.ForVideo` and `ForAudio` methods prune
non-contributing source clips *before* numbering FFmpeg input streams
and generating the filter graph. Video-only preview opens no audio-only
sources; audio preview omits silent-only video, muted/non-solo tracks and
embedded audio suppressed by an explicitly linked audio clip. Nested
sequences are recursively pruned at each level, preserving the child
sequence's own mute/solo and audio mixer rules. Paused still previews
also use video-only inputs. When an entire sequence has **no audible
sources** (video-only or muted tracks), the audio worker and WaveOut
device are omitted entirely, and video follows the existing monotonic
stopwatch clock instead of generating a silent PCM stream.

### Adaptively sized decoder windows

A simple long clip still uses **60-second decoder windows** to avoid
unnecessary FFmpeg startups. Complex edits with many video clips,
overlays, effects and nested sequences use **12, 20 or 30-second windows**
to reduce the number of unrelated media decoders and size of the active
graph. When worthwhile, a window ends at a clip boundary, without
creating tiny windows for every cut. Black gaps use a cheap synthetic
video window up to the next clip start instead of opening future inputs
early.

**Audio remains continuously synchronized** to the same device sample
clock, using its independent 60-second mix windows and existing buffer.
The player also reduces the decoded video lookahead channel from
60 raw BGRA frames (roughly 119 MiB at 960×540) to **24 frames**
(about 47 MiB), limiting stale backpressure while retaining 0.8 seconds
of protection against variable decoder startup time.

### Faster still scrubbing and less UI overhead

When paused and seeking to an uncached position, FFmpeg now decodes a
**short progressive burst of up to ten adjacent frames from one seek**
(or four frames when the current edit is particularly complex).
The first frame appears as soon as it is ready; later frames are kept
in the composite-frame LRU. If the user steps to another position
already being warmed, the editor keeps the existing FFmpeg task alive,
rather than killing and launching a new decoder for every frame step.
New unrelated seeks still cancel the old work. The cache grows from
12 to **36 frames** (roughly 71 MiB at 960×540) and periodically saves
copies of nearby already-displayed frames during playback for instant
step-back and short scrubs. Pixel arrays are copied before the real-time
decoder returns its buffers to the ArrayPool.

On the UI thread, the framebuffer takes **one contiguous BGRA copy**
where the bitmap stride permits (rather than hundreds of small copies
per displayed frame). The preview image still presents every decoded
frame that arrives on time; heavy timeline ruler/timecode redraw work
is capped at approximately **10 updates/second** rather than 30.
Pausing commits the exact final playhead time.

All still-cache keys include project revision, video frame and proxy
revision, and warmed frames are discarded after seek cancellation,
project edits, active-sequence changes or proxy switches. The FFmpeg
input/output flag set remains compatible with the existing bundled
FFmpeg 9 command-line mode.

### Windows manual playback regression checks

1. Open a long single video clip, play for at least 70 seconds and
   verify continuous 30 fps visual updates (when hardware permits),
   uninterrupted audio and correct playhead timing past 60 seconds.
2. Create a busy 3-video-track + A1/A2 sequence with short cuts,
   overlays, animated transforms, transitions and grading. Check cuts
   and 12/20/30-second decoder boundaries for black frames, freezes,
   audio drift and unintended restarts of the audio device.
3. Add multiple audio-only sources to the same section as V1/V2 clips.
   Confirm video still composites identically and that the video worker
   no longer needs audio-only input files. Also play a fully video-only
   project: its audio-mix subprocess and WaveOut output should not start.
4. Mute A2 and solo A1, then toggle both states during playback. Confirm
   the correct audio mix and no duplicate embedded linked audio.
5. Nest a sequence containing video, layered audio and a mute/solo
   configuration. Preview its parent and verify nested visual/audio
   output remains identical, including after a source edit.
6. Pause, press single-frame forward repeatedly through a clip, then
   step back. Frames should appear without a fresh FFmpeg startup for
   every position inside the cached/actively warmed range.
7. Scrub quickly across several distant clips. Ensure stale frame
   decode results cannot overwrite the current playhead, after edits,
   project changes or proxy enable/disable.
8. Play a complex sequence, pause and scrub back a few frames. Confirm
   paused still previews can reuse recently displayed composite frames.
9. Inspect memory usage while playing a long video sequence. The queued
   raw frame lookahead should be bounded to 24 frames; allow for the
   separate cache, decoder processes and audio ring buffer.
10. Check black gaps, audio-only projects and nested cuts. Confirm
    final MP4 export quality/length is unchanged; GPU decoding Auto/Off,
    proxies and Windows audio device fallbacks still work.

Performance gains depend on media codecs, drive speed, source resolution,
effects and hardware; this is an architectural improvement, **not a
measured claim of a particular FPS increase**. No CI/workflow was added.

## Dedicated Color workspace: wheels, curves, LUTs and scopes (0.24)

The **Color** item in the WORKSPACE toolbar is now a real interactive
workspace. Clicking it switches the left dock to **Colour Grading**, leaves
the existing preview monitor in the centre, and switches the right dock
to **Live Video Scopes**. The timeline remains available below. Use
**Editing** to restore the Media Bin/Clip Properties, or **Effects** for
the draggable effects browser. Both new panels use the existing floating
panel and Media ↔ Inspector dock-swap mechanisms.

### Grading controls

Select a video or image clip on an unlocked track, then use the grading
panel. Changes are non-destructive, operate on the existing clip's
`ColorGrade`, and use the same undo/redo, clip copy/split and
preview/export pipeline as the original Clip Properties controls.

- **Primary correction:** exposure, contrast, saturation, vibrance, gamma,
  temperature, tint, shadows and highlights, with selectable existing looks.
  The look chooser preserves previously edited wheels, curves and LUTs.
- **Lift / Gamma / Gain:** three **interactive colour wheels** for shadows,
  midtones and highlights. Drag each puck to shift chroma; adjust the
  separate **Luminance** slider to brighten/darken that tonal range.
  Internally these produce bounded per-channel FFmpeg `colorbalance`
  settings and work alongside existing primary temperature/tint.
- **RGB curves:** choose Master, Red, Green or Blue; drag the three handles
  at fixed input positions (25%, 50%, 75%) to change their output levels.
  Constrained offsets preserve monotonic curve control points. FFmpeg's
  standard `curves` filter performs the actual spline processing. Reset
  curves independently or reset the entire grade.
- **.cube 3D LUTs:** import an Iridas `.cube` 3D LUT (size 2–64). The
  importer validates the header, finite numeric data and exact cube row
  count and rejects files above 32 MB. Preview and export apply the same
  `lut3d` filter with tetrahedral interpolation, after primary correction,
  wheels and curves. Remove the LUT independently or bypass the whole grade.
  LUTs are **external references**, not embedded media. Project saves
  store relative LUT paths where possible; keep LUT files alongside your
  project when moving between computers. Missing LUTs produce a clear
  preview/export source-file error.

Base inspector colour-grading controls and per-effect colour looks continue
working; stacked colour looks are applied after the base grade in the
existing ordered filter stack. The advanced curve/wheel/LUT settings
belong to the **base clip grade**, rather than a new arbitrary stack type.
Both panels reflect the same values when you switch workspace or select
another clip, and selecting a new look does not discard advanced settings.

### Live preview scopes

The right-hand scopes panel analyses **already composited** preview BGRA
frames: no additional FFmpeg process, audio playback or media decoder is
started. It offers a combined display and focused modes for:

- **RGB histogram:** separate red, green, blue and approximate luma
  distribution, with normalized amplitudes for readable dark scenes.
- **Luma waveform:** approximate BT.709 luma arranged against horizontal
  picture position (black at the bottom, white at the top).
- **UV vectorscope:** approximate BT.709 chroma concentration around a
  neutral centre, showing saturation and colour casts.

Sampling is subsampled (~32,000 pixels for a 960×540 preview) and capped
at roughly **10 scope updates per second during playback**. Paused seeks
refresh immediately when their decoded frame arrives; switching projects,
sequences or opening an empty timeline clears stale scopes.

**Important:** scopes are **8-bit, display-referred approximations** of the
current editor preview, not calibrated broadcast scopes, an HDR reference
monitor, or a guarantee of legal gamut. There is no automatic camera log
colour-space detection, ACES/OCIO management, HDR PQ/HLG monitoring, or
working-space conversion in this milestone.

### Project format

Version **7** extends the serializable immutable clip colour grade with
optional curves, three-way-wheel values and a portable LUT file path.
Existing project **versions 1–6** remain readable (including nested
sequences, custom colour looks and ordered effect stacks). Undo/redo,
clipboard, split, nested-sequence source edits and render snapshots carry
the advanced grade values without mutating the imported media. All
existing project export presets and encoder choices remain unchanged.

### Manual Windows regression scenarios

1. Click **Color** in the top workspace toolbar; verify grading controls
   appear at left and scopes at right, with the usual preview/timeline
   preserved. Toggle Editing and Effects, swap docks, and float/re-dock
   both colour panels.
2. Select a video clip, adjust existing primary grade sliders and look
   presets, then switch back to Editing. Confirm both inspector and colour
   workspace agree, and undo/redo restores values and preview.
3. Drag the Lift, Gamma and Gain pucks, then their luminance sliders;
   verify distinct shadows/midtones/highlights in preview and export.
   Reset the grade and confirm the wheels return to their neutral centres.
4. Drag the three points of Master and Red/Green/Blue RGB curves.
   Confirm colour changes and the curve preview agree, each channel can
   be reset, and the LUT stage operates after curves.
5. Import a valid 2×2×2 or 33×33×33 **.cube** file; verify it applies to
   preview, continuous playback and MP4 export. Test remove and bypass,
   then reopen a saved project with the LUT next to the project file.
6. Try an invalid .cube file, missing file, a 1D LUT and oversized LUT.
   Confirm errors are reported rather than accepted as raw FFmpeg text.
7. Play, pause, seek and scrub footage in Color workspace. Confirm scopes
   update without launching extra FFmpeg instances or impacting audio sync;
   check black/white frames and strongly tinted/saturated footage.
8. Switch nested sequences, import different footage, clear the project,
   and disable Color workspace. No stale vectorscope or histogram should
   remain attached to another sequence or clip.
9. Change a LUT/curve on the source sequence inside a nested parent.
   Verify parent preview/export show the changed grade without intermediate
   renders; copy/split a graded clip and check independent undo/redo.
10. Load a v6 project with existing stack filters and a v4 project with
    legacy grading. Save as v7 and reopen; check migrations do not change
    original colour values, timeline arrangement, audio or export.

The **Windows/.NET build and interactive GUI validation** remain manual,
as requested. No CI or automated build workflow has been added.

## Dedicated Audio workspace: console, LUFS, automation and ducking (0.25)

The top **Audio** workspace button is now interactive. Selecting it shows
a **five-track mixing console** (left), the existing preview monitor
(centre), and **Live Audio Analysis & Automation** (right). The timeline
remains visible. Use Editing, Color or Effects to return to the other
workspaces. Both new panels can be floated and re-docked, and the
Media ↔ Inspector dock swap works normally.

### Mixing console

The mixing console includes V3, V2, V1, A2 (music), A1 (dialogue)
and the stereo master. Each track has an independent gain fader,
pan/balance slider, mute and solo controls. The master has gain, limiter,
and live **left/right post-master peak meters**. Selecting a channel
opens its automation curve on the right.

The existing Clip Properties mixer retains its EQ, compressor, noise
reduction, mute/solo and master limiter. The same immutable track and
master settings back **both** user interfaces, so changing a value in
either panel updates the other. Track processing and master output
continue to use the shared FFmpeg graph for preview and export.
**Per-track isolated signal meters are not yet available**; live
peak/LUFS/spectrum measurements are of the actual combined master PCM.

### Sequence-time volume and pan automation

In Audio Analysis, select a channel strip and choose **Gain (dB)**
or **Pan (L/R)**. Place the timeline playhead at a frame and click
**+ Key**, or choose an existing point and drag it on the visible
automation graph to change its time and value. **− Key** removes a
point near the playhead; **◀/▶** jumps to the previous/next key.
Gain is bounded between **−60 and +12 dB**; pan between **−1 (left)
and +1 (right)**, with up to **256 points** in either lane per track.
All points are stored in absolute sequence time (not source clip time).
Between points, gain and pan interpolate linearly; before/after the
first/last key they hold the end value. If an automation lane is empty,
its ordinary track gain/pan control applies. With automation points,
the curve **replaces** the static fader/pan value for that parameter.
Moving a console or inspector fader while automation exists shifts
the curve by the same delta (clamped to permitted limits), so the
fader continues to affect the mix instead of appearing unresponsive.

Automation is applied to the already-mixed channel bus, after per-track
EQ, denoising and compression, and before the master. FFmpeg's
time-dependent `volume` and `aeval` filters use the same per-sequence
keyframes during preview and export, without creating an intermediate
audio file. Locked tracks cannot have their automation moved or edited.
The data is saved in the project and participates in per-sequence
undo/redo (including switching nested sequences).

### Dialogue-driven music ducking

Enable **Duck A2 music under A1 dialogue** and adjust threshold,
compressor ratio, attack and release. The existing A1 dialogue bus
becomes the detector signal for the A2 music bus using FFmpeg's
`sidechaincompress`; its output is split so **dialogue still plays
in the final mix**. The detector is padded with silence to the sequence
end, ensuring music keeps playing when dialogue ends early. This is
a real-time, level-dependent compressor, not a fixed dB reduction.
If A1 or A2 is empty, muted or excluded by solo, ducking is a no-op.
The same routing works in nested sequences.

### Live audio analysis and loudness normalization

While playing, the Audio workspace shows a **24-band frequency
spectrum**, stereo output peaks, momentary (~400 ms), short-term
(~3 seconds), and integrated gated LUFS for the current playback run.
The data comes from the 48 kHz stereo PCM stream actually read by the
Windows output device, with K-weighting, approximate BS.1770 gating,
and a bounded FFT. It refreshes about ten times per second. Stopping,
restarting or switching sequences resets this analysis; there is **no
additional FFmpeg decoder**. These live monitors are informative and
do not replace an offline broadcast compliance check or oversampled
true-peak meter.

The master bus includes **Enable EBU R128 normalization**, with a
default target of **−16 LUFS** and a **−1.5 dBTP** true-peak ceiling,
both adjustable. It uses FFmpeg `loudnorm` (single-pass dynamic mode)
plus 48 kHz resampling in the **same shared preview/export graph**;
the optional master limiter remains available. Normalization is off
by default. Playback uses independent bounded audio windows, so its
instantaneous normalization result may differ from the complete
export; measure the entire exported file for authoritative
integrated loudness. There is no new two-pass album/whole-project
loudness-analysis step in this milestone.

### Compatibility

Project schema **v8** stores the new track gain/pan automation,
A2 ducking settings, and master loudness settings for each sequence.
Existing **v1–v7** projects load with automation empty, ducking and
normalization off, and all previous mixer settings retained. Undo/redo,
nested sequences and render snapshots continue to copy these immutable
record settings. This PR adds **no CI or build checks**.

### Windows manual regression scenarios

1. Open Audio workspace, confirm five channel strips and the master,
   audio analysis and automation appear. Switch Editing/Effects/Color
   then Audio; float/re-dock both new panels.
2. Adjust faders/pan, mute and solo in the audio workspace, then inspect
   the old mixer; values must agree in both directions. Confirm the
   main, sidechain and nested track buses still play as before.
3. Add at least two gain keyframes on A2 with −12 dB and 0 dB values,
   play across the segment, and confirm the gradual volume change.
   Drag a point, undo/redo, copy/project save/reopen and export.
4. Animate pan from left to right with the curve on a stereo source.
   Confirm correct left/right output, including after starting playback
   midway into a sequence and across the 60-second audio window.
5. Add an A1 dialogue clip and a longer A2 music clip, enable ducking
   with ratio 6:1 and 80/450 ms attack/release. Confirm music ducks
   beneath speech and returns afterwards **without truncating music
   or muting the dialogue**. Try mute/solo and empty dialogue.
6. Play with loudness normalization OFF, inspect short-term and
   integrated LUFS, then enable it and export at −16 LUFS with
   −1.5 dBTP. Inspect the whole rendered file independently with
   FFmpeg `ebur128`/`loudnorm` to verify target behaviour.
7. Change the target from −16 to −23 LUFS and re-export. Confirm
   normalized export and preview continue using the shared graph.
8. Play/pause/seek and restart a music track: the 24-band spectrum
   and live master stereo meters should respond, while LUFS resets
   on each new playback run. With an audio-only or fully muted
   sequence, the analyser must show no stale numbers.
9. Test audio automation and ducking inside a nested sequence, plus
   parent mixer gain and limiter, then export the parent. Check
   nested filter labels and clock alignment.
10. Reopen a v7 project, save it as v8, and verify existing clips,
    colour scopes, stackable effects and prior audio mixer controls
    remain unchanged. Test locked tracks and the maximum 256-point
    automation limit.

## Requirements and bundled FFmpeg

- Windows 10/11 x64; .NET 8 SDK for development, .NET 8 runtime for published app
- Visual Studio 2022+ / JetBrains Rider, or use the dotnet CLI
- NuGet access for Avalonia and NAudio packages
- **No system FFmpeg installation, winget or PATH configuration is required.**

CrypticVideo packages an explicitly pinned Windows LGPL-only build of FFmpeg,
including `ffmpeg.exe` and `ffprobe.exe` in the app's `ffmpeg` folder.

The first Windows build automatically downloads the pinned archive (approximately
161 MB compressed), verifies the upstream SHA-256 checksum, and caches it under
`obj/ffmpeg-cache`. Future builds reuse this cache. The generated application
output contains both executables and the licensing notices.

```powershell
dotnet restore CrypticVideo.csproj
dotnet run --project CrypticVideo.csproj
```

Or open `CrypticVideo.csproj` in Visual Studio and press F5. The **first
build needs an internet connection** to retrieve FFmpeg, but **running a built
CrypticVideo application does not**. You may opt out of packaging during builds
with `dotnet build -p:BundleFFmpeg=false` (then provide your own FFmpeg).

### Get a ready-to-run application package

GitHub Actions automated builds have been removed. To create an application
package locally, publish CrypticVideo from Visual Studio or run the command
below. Bundled FFmpeg will still be included automatically.

For a local release package:

```powershell
dotnet publish CrypticVideo.csproj -c Release -r win-x64 --self-contained false -o publish/CrypticVideo
```

The `publish/CrypticVideo/ffmpeg` folder is populated automatically.
Do **not** remove that folder when distributing the editor.

Binary source, pin, checksum and licensing details are recorded in
`third_party/ffmpeg/NOTICE.md`. A later milestone may offer a custom source
build for a smaller codec-specific distribution.

## Professional audio mixer (0.13)

Open **CLIP PROPERTIES** and scroll to **PROFESSIONAL AUDIO MIXER**.
Each timeline track has an independent audio bus, including the audio embedded
in unlinked/legacy V1–V3 clips. Linked video/audio pairs use their A1/A2
audio stream only, so the source soundtrack is not mixed twice.

- **Mute and solo:** click **M** or **S** in a timeline track header, or use
  the matching mixer checkboxes. Soloing one or more tracks suppresses all
  non-solo tracks; mute wins when a track is both muted and soloed.
- **Track gain and stereo balance:** fader ranges are −60 to +12 dB and
  full left to full right. The clip Volume automation and fades still apply
  independently before the track bus.
- **Three-band EQ:** low shelf at 120 Hz, bell at 1 kHz and high shelf at
  6 kHz, each adjustable from −15 to +15 dB.
- **Compressor:** enable per strip and set the threshold (−48 to 0 dB)
  and ratio (1:1–10:1). Fixed attack/release are 20 ms/250 ms.
- **Noise reduction:** enable per strip to use FFmpeg's frequency-domain
  denoising and choose a reduction strength from 0 to 30 dB. Settings are
  disabled by default, so existing audio does not change unexpectedly.
- **Master output:** master gain (−24 to +12 dB), optional peak limiter
  with adjustable ceiling (−12 to 0 dBFS) and **left/right dBFS meters**.
  The meters measure 16-bit stereo PCM as it is read by the playback device,
  *after* the master processing, not from queued FFmpeg input.

The signal path is **clip volume automation → clip fades → track summing →
noise reduction → EQ → compression → track gain/pan → master summing →
master gain/limiter**. Preview and export share this FFmpeg filter graph.
Mute, solo, gains and effects are saved with the project; Undo/Redo includes
audio mixer edits. Existing version-1 projects open with neutral mixer
settings and save back using version 2.

### Audio mixer verification checklist

1. Add two distinct audio files to A1 and A2. Play and check stereo meters
   move. Mute one track, then solo it, and confirm the other track is quiet.
   Mute the soloed track and verify the output is silent, without a graph error.
2. Adjust the track gain and pan; verify the stereo image and loudness change
   in playback *and* in an MP4 export.
3. On a speaking clip, enable EQ, compressor and noise reduction in turn.
   Confirm each makes an audible change without affecting muted tracks.
4. Layer loud sources, adjust the master gain and limiter ceiling, and check
   that master output does not exceed the chosen limit in normal PCM playback.
5. Save, reopen, undo and redo the changes. Confirm the mixer states survive
   and that opening an older version-1 project uses neutral strips.
6. Check silent gaps, all-muted projects, multiple soloed tracks, and legacy
   unlinked video with embedded audio. Preview must stay in sync with export.

## Project files, saving and recovery

CrypticVideo can save and reopen a **.crypticvideo** file. The project is
human-readable, versioned JSON containing media references, track placements,
clip source-in values, trims/splits, clip effects (rotation, zoom, X/Y, volume),
sequence playhead/zoom, audio mixer strips and master settings, and the media/effects dock order and widths.

Use the **File** menu or keyboard shortcuts:

- **New Project** (Ctrl+N): start a fresh project after an unsaved-changes check.
- **Open Project…** (Ctrl+O): reopen a saved .crypticvideo file.
- **Save Project** (Ctrl+S): save to the current file; on first use, choose a path.
- **Save Project As…** (Ctrl+Shift+S): save under another filename.
- The top bar displays the project name. An asterisk means unsaved edits.
- On exit or when opening/creating another project, CrypticVideo prompts to
  save, discard or cancel if edits are unsaved.

Media files themselves are **not copied into the project file**. References
are stored **relative to the project file** when possible, so a directory
containing both project and media can be moved as a unit. Files on a different
Windows drive retain absolute paths.

Every 45 seconds, changed projects are autosaved to a separate recovery file.
For saved projects the path is MyEdit.crypticvideo.autosave beside the project;
unsaved projects use %LOCALAPPDATA%\CrypticVideo\Autosave\Untitled.crypticvideo.autosave.
On reopening a project, the app offers recovery when the autosave is newer;
on startup it offers to recover an unsaved project. Explicit Save clears stale
recovery files.

When a referenced media file has moved, it stays in the Media Bin marked
**MISSING**. Existing clips and effects are kept. Select the missing entry,
click **Relink**, and pick the source at its new location. The replacement is
ffprobe-checked for stream compatibility and duration before accepting it.

### Manual save/load regression checks

1. Import two videos and one audio file. Add them to several timeline tracks.
   Split and move clips; change rotation, zoom and volume on just one clip.
2. Use Save As to create MyEdit.crypticvideo. Verify the file exists and is
   valid JSON, then close and reopen the editor and use Open.
3. Check clip positions, durations, source offsets, effects, media IDs,
   zoom and playhead, and the selected dock order/widths.
4. Move the whole project folder with its media to another location, then open
   the project. Relative source links should still resolve.
5. Move one video away, open the project, check the missing-media warning, then
   select it and Relink. Confirm video playback works again.
6. Change a clip and wait 45 seconds; confirm an .autosave exists. Restart
   or reopen the saved project and choose Recover. Verify the newer edit.
7. Test Open/New/Close with unsaved changes, and choose Save, Discard and Cancel.
8. Attempt to open malformed JSON or an unsupported version: the current
   project should remain untouched.
9. Simulate a failed save (e.g. read-only folder); the previous project file
   should remain readable.

## Editable text, titles and graphics (0.12)

This milestone adds **real title clips** and still-image overlays to the
normal V1–V3 timeline. Titles remain editable after save/reopen; they are
not flattened into a media asset in the project.

### Create and style titles

The **Media Bin** now has **+ Title** and **+ Lower third** buttons.
They insert a five-second clip on V3 at the current playhead. Select that
clip to open **TEXT / TITLE GRAPHIC** in the Clip Effects inspector:

- Multi-line text, including a second line for a person's job title;
  text wraps onto the canvas rather than being cut off at the edge.
- Font family (type any installed Windows font name), regular or bold,
  and font size from 18–240 pixels on a 1920×1080 design canvas.
- Text colour, outline colour and width, and drop-shadow colour,
  offset X/Y and blur. Colours accept **#RRGGBB** and **#AARRGGBB**.
- Three layout presets: **Centred title**, **Lower third** (with a
  coloured rounded panel and accent strip), and **Top title**.
- One-click **Fade**, **Slide up**, and **Pop** animations. The last two
  use standard position/zoom keyframes and Ease out, so you can refine
  their timing and easing in the existing animation graph.
- Normal clip opacity, rotation, X/Y positioning, zoom, video fades and
  keyframes all apply to title clips. Drag or trim the title like any video.

A title is rasterized to a **transparent 1920×1080 PNG** using
SkiaSharp, which is already used by Avalonia; the picture is cached by its
immutable style/content hash in
\`%LOCALAPPDATA%\CrypticVideo\GraphicCache\`. The cache is disposable:
the project persists **text and styling**, not a reference to that file.
A first-use cleanup removes older generated artwork and prunes the cache
towards **512 MiB**, while keeping titles reproducible from project data.
Neither font files nor generated title images are embedded in the
\`.crypticvideo\` project; missing fonts fall back to a system font.
PNG artwork is raster-based, so large 4K exports upscale from 1080p.

### Images and logos

**Import** supports PNG, JPEG, WebP, BMP and TIFF in addition to video/audio.
Still images can be dragged onto any video track, or selected and **Add**
will default to V3. They initially last **five seconds**, can be trimmed
or extended, and repeat the same image throughout their duration.
Use transparent PNG/WebP files for logos, watermark overlays and
picture-in-picture effects; JPEGs are opaque.

Still graphics use the original high-quality file for final MP4 export;
the 24-hour pseudo-duration is only an editing upper bound, not a video
file that is generated or stored. They are excluded from proxy encoding.
File references remain relative to the project where possible and can
be relinked using the normal media workflow.

### Rendering and project compatibility

Titles and still images are looped as FFmpeg picture inputs and composited
on V1–V3 through the existing overlay graph. The compositing and fades
work in both **paused preview, timeline playback and exported MP4**.
Titles can be the only media on a timeline: no imported source video is
needed. Audio tracks and source-media exports are unchanged.

The \`.crypticvideo\` project schema remains **version 1**. A title is an
optional embedded immutable graphic description on a timeline clip;
older projects still open with no changes. Undo/Redo, copy/paste, split,
trim, move and ripple operations preserve the title definition.

**Limitations:** This is a title/lower-third renderer with pre-defined
layouts, not a freeform vector or rich-text editor; styling applies to
the whole title, not individual characters. The renderer uses the
installed system fonts and a transparent 1080p title canvas.
Imported SVGs and animated GIF/WebP are not supported as editable vector
or animated graphic elements.

### Manual Windows regression tests

1. With only an empty project, select **+ Title**, type a two-line title,
   change its font family/size, colour, outline and shadow, and check
   that the paused preview shows correct transparency.
2. Add footage on V1; drag the title on V3 above it, change opacity and
   Position X/Y, and verify the underlying video remains visible.
3. Add a **Lower third**; verify the panel and accent appear, and edit
   the second line of text. Change the panel colour independently.
4. Apply **Fade**, **Slide up** and **Pop** to separate titles. Check
   transition/keyframe diamonds, play and export; their motion should
   match the preview.
5. Split/trim/move a title and undo/redo; confirm all title text and
   styles survive. Copy/paste a title and edit the copy independently.
6. Save/reopen a project with titles. Confirm no PNG cache path appears
   in the saved JSON and title graphics regenerate after cache deletion.
7. Import a transparent PNG logo and place it over video. Scale, move
   and fade it; confirm transparent corners reveal the footage below.
8. Try a JPEG image with no transparency and a WebP graphic. Both should
   repeat through their five-second timeline duration; extend the image
   clip and ensure there is no accidental video proxy job.
9. Export a title-only timeline and a mixed title/video/audio project
   to MP4. Check sound and title fades with the selected encoder.
10. Test low-resolution and 4K output and proxies Auto/Off; the exporter
    must still use original image files, not cached preview copies.
    Verify a missing image source produces the existing relink warning.

## Visual transitions and keyframe curve editor (0.11)

CrypticVideo now supports **direct manipulation** of fades and animation
points instead of requiring numeric property entry for every change.

**Timeline transition handles:** Select a video or audio clip. Small **blue
square handles** appear at the start and end of its transition regions, near
the upper third of the clip. Drag an incoming handle to the right to lengthen
the fade-in; drag the outgoing handle left to lengthen fade-out. Drag the
handle back to the edge to reduce the duration to zero. If a clip doesn't
yet have a transition, the first drag creates a **Cross dissolve** (video)
or **Crossfade** (audio). Existing transition types such as Fade through
black remain intact. These handles occupy a different vertical area from
the clip's usual trimming handles. Fade lengths may extend up to the
available clip duration, and the inspector slider maxima update accordingly.

**Timeline keyframes:** Choose an animated property under **ANIMATION
KEYFRAMES** in Clip Effects. Gold **diamond markers** for that property
appear on the clips. Drag a diamond horizontally to move it by sequence
frames, without moving other properties, crossing a neighbouring point,
or changing the original value. Clicking a diamond selects its time
on the playhead and exposes its outgoing easing in the inspector.

**Animation graph:** Below the keyframe buttons, the interactive graph
shows the selected property's value over the clip's full duration.
Click to seek, **double-click to create a new point**, or drag a gold dot
horizontally *and* vertically to adjust both timing and value. The graph
uses that property's supported limits (e.g. Zoom 0.25–4× or Volume
−60 to +12 dB); the time axis is clip-relative.

**Easing modes:** Select a keyframe at the playhead and choose its
*outgoing* interpolation: **Linear**, **Ease in**, **Ease out**,
**Ease in + out**, or **Hold**. Hold maintains the current value until
the next point, where it switches immediately. Ease modes have
deterministic polynomial curves and work for rotation, zoom, position
and volume. The selected easing is used by the C# inspector, the
animation graph, the **live FFmpeg preview**, and **MP4 export**.
Windowed playback seeks keep the correct easing phase, including when
the playhead lands between points.

One drag is one Undo/Redo transaction. Easing, graph edits and transition
durations persist in the same `.crypticvideo` project format; older
projects with no easing field load as Linear. When a non-linear curve
is trimmed or split partway through a segment, the clipped portion is
reconstructed from a small bounded number of frame-aligned points to
preserve its rendered shape.

**Scope:** This milestone supplies standard easing *presets*, not arbitrary
cubic Bézier tangent handles; the graph uses fixed value-axis limits.
To crossfade, the two source clips must still overlap. Only properties
that already support keyframes (rotation, zoom, position and volume) are
animated; effect preset selection and opacity are still static.

### Manual Windows visual editing checks

1. Select a video clip with no transition. Drag its blue leading fade
   square inward. Verify a Cross dissolve is created and that V1 shows
   through an overlapping V2 clip. Drag the trailing handle; check the
   inspector's transition sliders show matching seconds.
2. Repeat on A1/A2, applying two overlapping audio fades. Export and
   check there is a smooth audible crossfade rather than hard cuts.
3. Create Rotation keyframes at 0s and 2s, choose Ease in + out for the
   first point, and verify the graph's S-curve. Scrub, play and export;
   check their values agree at 0.5s, 1s and 1.5s.
4. Change easing to Hold; verify an instantaneous jump at the second
   point in the graph, paused preview and exported video/audio.
5. Move an existing diamond on the timeline. Verify its time snaps to
   the 30fps sequence frame, can't cross another point, and changes
   no other property or linked-clip timing.
6. Move a graph dot horizontally and vertically, double-click to add a
   point, change easing and undo each action. Ensure each drag produces
   exactly one history entry.
7. Split/trim an eased segment, save/reopen the project, and compare the
   animation curve before and after. Test both a clipped first segment
   and a clipped last segment.
8. Test a volume animation on an audio-only clip and play from the
   middle of an ease segment. Confirm audio is smoothly modulated, and
   MP4 export retains the same envelope.
9. Try different timeline zoom levels, proxy Auto/Off and GPU Auto/Off.
   Keyframe handles and transition durations should remain editable.
10. Open a project created with version 0.10 (without an easing field):
    keyframes should load with Linear interpolation and no project
    schema upgrade is required.

## Proxy editing and playback performance (0.10)

CrypticVideo can automatically build **lightweight editing proxies** for
high-resolution video, reducing source decode costs during multi-track
preview and scrubbing. This feature does **not** replace or modify any
original media and **never** changes the source chosen by Export MP4.

- **Proxy: Auto** is enabled by default. On import or project load, videos
  with **at least 1920×1080 pixels** (including portrait footage of equivalent
  pixel count) are queued for background generation. Audio-only media is not
  proxied.
- **Video-only proxy format:** FFmpeg makes a 30 FPS, 960×540-*maximum*
  size MPEG-4 Part 2 MP4 (quality level 5, GOP 30, no B-frames).
  Its **original aspect ratio is preserved**—a 4:3 video becomes 720×540,
  for example. No letterbox bars are baked into the file, so video layers
  still composite correctly with opacity, zoom and picture-in-picture.
- **Non-blocking background generation:** One FFmpeg process at a time
  runs at below-normal OS priority with two encode threads. The preview
  keeps working from original media until a proxy finishes. Its progress
  is shown on the Proxy button, with ready/eligible counts afterward.
  On the next seek, playback start, or compositor window, video preview
  uses the new proxy automatically.
- **Original audio and export:** The A1/A2 mixer and timeline audio
  waveforms **always** decode original media audio. Video filmstrip
  thumbnails also use completed proxies when available. All final MP4
  exports (including effects, fades and keyframes) **always** decode original
  video and audio at the selected output resolution; only editing previews
  use proxy video paths.
- **Proxy: Off:** Disables proxies, cancels queued/in-progress generation,
  and uses original video sources for preview. The mode persists across
  editor restarts, independently of GPU Auto/Off.
- **Rebuild:** Stops active playback, cancels pending proxy jobs, clears
  the proxy cache and regenerates eligible project media if Auto is on.
  This is useful after a corrupted proxy or for reclaiming disk space.
- **Disk cache:** Files live under
  \`%LOCALAPPDATA%\CrypticVideo\ProxyCache\` and are *not* stored in the
  .crypticvideo project. Cache keys include canonical source path, file size,
  last-write timestamp and proxy recipe, so replacements and relinks do not
  reuse stale video. Incomplete encodes write to temporary files and become
  visible only after successful completion. At startup the cache removes
  old proxies and prunes to a **4 GiB** target; the Rebuild command allows
  explicit clearing while the app is open.

Two additional playback improvements accompany proxy editing:

1. **Composite still-frame LRU:** The last 12 paused composite frames
   (~24 MiB at 960×540 BGRA) are cached. Repeated frame stepping or scrubbing
   back to a recently seen frame no longer launches the FFmpeg compositor.
   Edits, project switching, proxy changes and media relinks invalidate
   cached content.
2. **Controlled decoder threading:** FFmpeg video and audio compositors use
   bounded input/filter thread counts to avoid oversubscribing CPU cores
   when multiple video layers are visible. The existing async video
   presentation, frame dropping and 60-second playback windows are retained.

**Performance caveats:** Proxies reduce video decode and source I/O cost.
They do not yet accelerate CPU-side blur, rotation, animated transforms or
multi-layer compositing, and cannot guarantee 30 FPS on every PC.
Audio mixing and compositing still run through software FFmpeg filters.
When proxies are used, D3D11 decode is bypassed for that composite window
because these small MPEG-4 sources are generally cheaper to decode on CPU.
HDR and wide-gamut footage can look different in the 8-bit SDR editing proxy;
the original-quality export is unaffected.
Proxy generation needs extra disk space and may take time on long recordings.

### Manual Windows proxy regression checks

1. Import a 4K video with audio. Confirm the Proxy control shows a queued/
   building state and eventually indicates one ready proxy. Playback must
   remain available while the background encode is running.
2. Inspect the cache MP4 with ffprobe: up to 960×540, 30 FPS, with no
   audio stream. Confirm its aspect ratio matches the original.
3. Place two 4K sources on V1/V2, scale V2 and animate position/opacity.
   Play and scrub; confirm both layers display correctly without opaque
   black padding around the overlay.
4. Add original A1 and A2 audio. With proxies ready, confirm full-volume
   audio mix, keyframes and crossfades remain audible and aligned.
5. Export MP4 at 4K. Verify output uses original-resolution video and
   audio—not the 960×540 proxy. Disable proxies and compare export.
6. Change Proxy from Auto to Off during playback, and back on again.
   Confirm the decoder restarts using the selected media path without
   losing clip timing or crashing.
7. Save/reopen a project; proxies should be reused without rebuilding
   when the source files are unchanged. Replace or relink the source and
   check that the previous proxy is *not* used.
8. Seek repeatedly between two neighbouring frame positions and verify
   that the paused image refreshes quickly from the bounded still cache.
   Modify effects or trim a clip and confirm cache contents are invalidated.
9. Select Rebuild; confirm active FFmpeg proxy encoding is canceled,
   old cache files are removed, and proxies regenerate if Auto is on.
10. Try an audio-only timeline and clips below 1080p: they should work
    normally, without unnecessary proxy generation.

## Real-time multi-track preview and audio mixing (0.9)

The Preview Monitor now plays **the actual timeline composite** rather than
selecting only the uppermost video clip. Live playback and paused scrubbing
use the same FFmpeg filter-graph construction as MP4 export:

- **Video composition:** V1 behind V2 behind V3, with opacity, rotation,
  animated zoom/position, colour presets, dissolve/fade transitions, and
  correct ordering of overlapping clips. Empty regions render **black**.
- **Audio mix:** independently positioned A1/A2 tracks are summed into
  48 kHz stereo PCM, respecting each clip's gain, keyframes and audio fades.
  Legacy unlinked video contributes embedded audio. Linked video/audio
  sources are counted **once**, including across playback-window boundaries.
  An audio-only timeline plays sound against the black preview canvas.
- **Transport:** Play continues through black gaps, overlay changes and
  audio-only regions. Scrubbing shows a composite still frame at the selected
  playhead position. Editing any contributing layer refreshes the monitor.
- **Seeking and performance:** Rather than decoding from the timeline start,
  the player slices the timeline into 60-second windows, seeks each media
  input directly to its relevant source time, and re-bases keyframe curves.
  It opens an FFmpeg compositor for BGRA video and an independent FFmpeg
  process for the complete PCM audio mix. A small audio prebuffer is started
  against the same playback clock as the first video frame. Late video
  frames can be dropped instead of accumulating UI work.
- **Transitions on seek:** When entering the middle of a fade, bounded
  source-frame/PCM pre-roll preserves its fade phase. Keyframe interpolation
  resumes at the value for the original clip time.
- **GPU setting:** GPU Auto first tries CUDA GPU **layer compositing** for
  non-nested timelines with multiple video layers, then D3D11VA **video
  decoding** if eligible, with CPU fallback. Colour/effect filters and audio
  mixing remain CPU-based; GPU blending is not an end-to-end zero-copy renderer.

The audio PCM and video frame clocks are coordinated on each preview-window
start, but this implementation is not sample-accurate professional A/V sync.
Reinitializing FFmpeg on a window boundary or when effects change can cause
a brief playback interruption. Overlapping 4K sources, heavy blur/rotation
and multiple colour effects can exceed realtime frame budgets on slower PCs.
Use the Preview Monitor's **GPU: Off** toggle if hardware decode readback
makes performance worse. Export remains the authoritative full-quality
render, using the same core graph logic.

### FFmpeg 9 filter-file compatibility

The bundled FFmpeg 9.x executable no longer accepts the removed
`-filter_complex_script` flag. Both live compositing (video, audio and
paused still frames) and MP4 export now load temporary filter graphs using
the supported `-/filter_complex` file option. This keeps long graphs out
of the Windows command line.

After building on Windows, test the **actual bundled FFmpeg binary** without
needing to import a source clip:

```powershell
powershell -ExecutionPolicy Bypass -File scripts/Test-FfmpegFilterFiles.ps1
```

The check should report PASS for both video and audio graph files.
The same modern syntax works on FFmpeg 7 and later; the app bundles FFmpeg 9.

### Manual Windows composite-preview test plan

1. Put a long video on V1 and a 3-second video on V2 starting at 2 seconds.
   Set V2 Zoom=0.5 and nonzero Position X/Y. Play through its start/end;
   verify both layers appear together and V2 disappears after its own end.
2. Apply V2 cross dissolve in/out. Confirm the video underneath is visible
   during the fades. Compare frames with a rendered MP4 at the same times.
3. Add independent audio tracks A1 and A2 with different sounds and
   staggered starts. Play with both tracks audible, change their Volume dB
   independently, and check the mix follows audio fades/keyframes.
4. Import a video with embedded audio, create its linked A1/A2 audio clip,
   and check that source speech/music plays only once, including after
   splitting, trimming and moving one linked partner.
5. Scrub into the middle of video/audio fades, animated zoom and movement.
   Compare the stopped composite with the corresponding exported frame.
6. Seek and play within empty timeline gaps and in an audio-only section:
   black video should remain visible while audio continues as appropriate.
7. Play across the 60-second preview-window boundary and through clip
   boundaries. Check that the playhead keeps moving, video redraws and
   the player returns to a usable state if a decoder fails.
8. Test GPU Auto and GPU Off on compatible/incompatible sources, including
   a multi-video composite. Confirm transparent automatic software fallback.
9. Test Pause, Resume, Save/Open, undo/redo, relink missing media, Delete
   and a new effect while playback is running.
10. Test a 4K clip and several overlapping sources. Observe dropped frames
    under load rather than a growing backlog or an unresponsive window.

## Effects, keyframes and transitions (0.8)

Select a timeline clip to open its **Clip Effects** panel. This milestone adds:

- **Colour effects:** None, Grayscale, Sepia, Blur and Sharpen.
  These are non-destructive FFmpeg filters applied after source decoding.
- **Opacity** (0–1) for video overlays and picture-in-picture.
- **Keyframes:** rotation, zoom, X/Y position and volume. Choose a property in
  **ANIMATION KEYFRAMES**, place the playhead *inside the selected clip* and
  click **◆ Add / replace**. Move the playhead and change the property slider
  to create a second keyframe. Values interpolate linearly between keyframes
  and hold their first/last value outside the animated interval. Use Remove to
  delete the keyframe at the playhead or ◀/▶ to jump between keyframes.
- **Video transitions:** None, **Cross dissolve** and **Fade through black**,
  with independently adjustable fade-in/fade-out lengths, including draggable
  handles directly on selected timeline clips.
  Dissolve changes clip alpha to reveal the video layer below it; where there
  is no overlapping layer it dissolves to/from the black timeline canvas.
  Fade through black changes the clip picture itself, so underlying video
  remains covered by black during its fade.
- **Audio transitions:** None, Fade to/from silence and Crossfade (overlap),
  with adjustable in/out duration (including timeline handles).
  Overlapping audio clips are mixed with
  their individual volume envelopes. For a proper crossfade, two clips must
  **overlap on the timeline** for the fade interval. Without overlap, the
  fade still works but passes through silence.

Video transition and audio transition durations are constrained to the
selected clip's length. Keyframes are relative to the clip start, preserved
when the clip moves, and rebased when trimmed, split or ripple-deleted.
Copy/paste and Undo/Redo preserve all effect and transition settings. They
are saved in the existing version-1 \`.crypticvideo\` project schema with
optional fields, so projects created before this milestone remain readable.

Effects and keyframes are evaluated by both the live multi-track compositor
and Export MP4. Overlapping videos dissolve in the preview and independent
A1/A2 audio clips are mixed with their volume curves and fade envelopes.
Playback-window restarts can introduce a short transport interruption.

Large rotations combined with 4× zoom or 4K exports can be CPU/memory
intensive. If the result is slow to render, try 1080p or reduce the zoom.

### Manual Windows effect and transition verification

1. Import video and audio, then choose Grayscale, Sepia, Blur and Sharpen in
   Clip Effects. Confirm the look changes in paused preview and in export.
2. Add a Rotation keyframe at clip 0.0 seconds at 0°, seek to 2 seconds,
   set the rotation slider to 45°, and export. Verify smooth rotation.
3. Repeat keyframe tests for zoom (1× → 2×), X/Y position, and volume
   (0 dB → −18 dB), including playback from a nonzero seek position.
4. Trim one second from the start of the animated clip; verify the
   interpolation remains attached to the original source interval.
5. Split the animated clip; verify both halves retain correct boundary
   keyframes and animation. Save, close and reopen the project.
6. Overlap two videos on V1/V2, then give the upper layer a 1-second Cross
   dissolve in and out. The rendered output should show both sources blended.
7. Change the transition to Fade through black and confirm it fades to black
   rather than displaying the underlying video during the transition.
8. Overlap two audio clips on A1/A2, apply Crossfade with 1-second in/out,
   and check exported sound. Try Fade to/from silence as well.
9. Test both manual trim handles and ripple delete with keyframed clips.
   Undo and redo these actions and confirm animation points are restored.
10. Scrub, play, switch clips, and change effects while a clip is playing.
    Check no FFmpeg errors or frozen video. Confirm exports still complete
    with the selected encoder and bitrate.

## MP4 export and rendering (0.7)

Click **Export MP4**, **File → Export Video**, or press **Ctrl+E**.
The dialog now has built-in **delivery presets** with automatic encoder selection:

| Export preset | Output | Suggested video | Audio | Codec |
| --- | --- | --- | --- | --- |
| Quick review | 1280×720 | 3.5 Mbps | AAC 128 kbps | H.264 |
| Web / YouTube | 1920×1080 | 10 Mbps | AAC 192 kbps | H.264 |
| High quality | 1920×1080 | 18 Mbps | AAC 256 kbps | H.264 |
| 4K UHD H.264 | 3840×2160 | 45 Mbps | AAC 256 kbps | H.264 |
| 4K UHD HEVC | 3840×2160 | 30 Mbps | AAC 256 kbps | HEVC |
| Vertical social | 1080×1920 | 12 Mbps | AAC 192 kbps | H.264 |
| Square social | 1080×1080 | 8.5 Mbps | AAC 192 kbps | H.264 |

You can change codec, resolution, **quality**, target video bitrate
(0.5–120 Mbps) and AAC bitrate (128/192/256/320 kbps) after choosing a
preset. That switches the preset selector to **Custom settings**, without
erasing your other values. Selecting another preset restores its complete
recommendations. The default is Web / YouTube 1080p.

Portrait and square exports preserve the source footage's aspect ratio
(**letterboxed where needed**, not cropped). The normal timeline composite,
titles, colour grades, transitions and mixed audio still render. Exports
remain MP4 at the project's 30 fps, with YUV420p video and 48 kHz stereo
AAC when the sequence contains audio.

### Hardware-accelerated encoding

Choose **Encoding acceleration**:

- **Automatic (default):** try available NVIDIA NVENC, Intel Quick Sync
  and AMD AMF encoders for the chosen H.264/HEVC codec. The renderer verifies
  the actual GPU driver by **encoding a real test frame at the export
  resolution**. If unavailable—or if the full GPU export fails—it retries
  with another available encoder, ultimately falling back to software.
- **GPU only:** require one of the tested GPU encoders. Try other matching
  GPUs if a device is unavailable, but never silently switch to CPU.
- **Software only:** use libx264/libopenh264 for H.264 or libx265 for HEVC,
  if included with the FFmpeg build. For H.264, MPEG-4 Part 2 is an explicit
  last-resort **compatibility fallback** when no H.264 encoder works.
- **Specific FFmpeg encoder:** manually select any compiled encoder,
  including Windows Media Foundation encoders. This advanced mode does not
  change encoder without your consent, and can use a codec other than the
  main codec selector.

The compiled `ffmpeg -encoders` list alone is not proof of hardware support:
runtime probes validate the actual output dimensions and device. The dialog
reports which encoder produced the MP4, whether GPU was used, and whether
a fallback occurred. **HEVC exports do not silently switch to H.264**; if
no HEVC hardware or libx265 works, choose an H.264 preset instead. If H.264
falls all the way back to MPEG-4 Part 2, the completion message identifies
that compatibility codec.

Hardware encoding accelerates the **final video encoding stage**, not
necessarily the software FFmpeg composite/filter processing; render speed
still depends on input decoding, effects, disk throughput and the GPU.
H.264/HEVC MP4 uses a two-second GOP, HEVC is tagged `hvc1` for improved
player compatibility, and MP4 uses `+faststart` for web playback.

Export creates a **complete video composition** from V1/V2/V3, preserving
clip source-in offsets, trims, splits, rotations, zoom and X/Y positions.
The black canvas fills timeline gaps. Overlapping video is ordered by track
(V3 on top) and later starts on the same track. It also renders **A1/A2 mixed
audio with clip volume**, avoiding duplicate embedded audio from linked
video/audio pairs. Legacy unlinked video continues contributing embedded
audio. Audio-only timelines produce a black video with the audio mix.

The window displays a progress bar, encoded time and **Cancel render**.
FFmpeg writes a temporary MP4 beside the destination and replaces the
selected file **only on success**. Cancellation or failure leaves the previous
output and all original media intact. The export dialog is modal, and a
snapshot ensures the render uses the timeline as it stood when Export opened.

An encoder failure never overwrites the previously completed destination:
**each render attempt uses a new temporary MP4**, which is only moved into
place on success. If automatic mode retries after GPU failure, the timeline
starts encoding again from zero and the progress bar resets. Cancellation
stops the current process and prevents further attempts. The exporter
supports up to 256 source clip inputs and 24 hours of timeline. 4K and
large compositions can require considerable CPU/GPU and memory resources.

**Preview quality:** Live playback uses a 960×540, 30fps software-filter
composite whereas export uses the selected full output resolution. It can
drop late frames and is not a zero-copy GPU effects renderer.

### Manual Windows export checks

1. Import a video/audio clip. Open File → Export Video and verify the detected
   encoder choices against the bundled FFmpeg's \`-encoders\` output.
2. Export a five-second edit at 720p, then 1080p. Check MP4 video/AAC audio
   codecs, resolution, 30 fps, duration and actual bitrate with ffprobe.
3. Trim a clip and move its start to 5 seconds: the preceding output must be
   black, and the video must start at the correct source position.
4. Overlay a V2 clip on V1 with 0.5× zoom, position offset and rotation;
   confirm picture-in-picture and correct layer order.
5. Mix delayed A2 music with linked V1/A1 dialogue; verify both are audible
   with the configured gain, without doubling the video's embedded audio.
6. Choose Quick review, Web, 4K HEVC and Vertical presets. Verify the
   codec, dimensions, video and AAC bitrates with ffprobe. Portrait/square
   output must letterbox landscape media without squashing it.
7. Change the output codec, resolution, quality and manual bitrate and verify
   the preset changes to Custom; choose Web again to restore settings.
8. Test GPU-only on a machine without a compatible GPU: it must stop with
   an informative error. Test Automatic: it must fall back and report the
   final encoder, without corrupting an existing destination. Manually
   select a specific encoder and verify that no fallback occurs.
9. Choose Draft/Maximum and a custom bitrate and inspect FFmpeg settings.
10. Cancel midway through a hardware or CPU retry; confirm the previous
    destination remains unchanged and no incomplete .mp4 remains.
11. Check empty timelines, demo clips and missing media validation errors.
12. Save and reopen a project, then export it; compare trims/effects/audio.
13. Run `powershell -ExecutionPolicy Bypass -File scripts\\Test-ExportEncoders.ps1`
    on Windows to verify the bundled FFmpeg's software encoder and probe
    any available GPU encoder at an actual HD or 4K resolution.

## Windows GPU-assisted video playback (0.6)

CrypticVideo can use **Direct3D 11 Video Acceleration (D3D11VA)** to decode
video during timeline playback and still-frame seeking on supported Windows
graphics cards. It uses the same bundled FFmpeg binaries as before.

- **GPU: Auto** is the default. FFmpeg requests hardware video decoding with
  `-hwaccel d3d11va -hwaccel_output_format d3d11`. These options require
  actual D3D11 hardware frames; unsupported codecs, drivers or adapters fail
  the GPU attempt instead of silently being counted as hardware playback.
- Decoded hardware frames pass through an explicit `hwdownload` before the
  existing software filters. The player retains rotation, zoom and position
  effects and the 960 × 540, 30fps BGRA Avalonia preview.
- If hardware decoding fails, the player **automatically switches to software
  FFmpeg decoding** from the first not-yet-read frame. Audio continues from its
  original segment; seek/still-frame previews also retry in software.
- Known failures are remembered per source path for the current session so
  repeated play/seek operations don't cause a sequence of failed GPU starts.
  Toggle GPU Off and back to Auto to retry previously failed sources.
- **GPU: Off** bypasses hardware decoding entirely. The button is in the
  preview transport bar and the preference is saved globally in
  `%LOCALAPPDATA%\CrypticVideo\playback-settings.json`, independent of
  .crypticvideo project files.
- The monitor footer and status bar distinguish **CUDA GPU compositing**,
  **D3D11VA GPU decode**, and **Software**, only after a frame is produced.
  The setting says "Auto" until the active backend is known.
- Frame buffers are reused via `ArrayPool`; late frames may be skipped to
  keep the preview responsive instead of queueing stale UI pictures.

**Current scope:** GPU Auto tries CUDA GPU multi-track blending on NVIDIA
hardware or D3D11VA-assisted decoding for supported single-layer sources.
Most filters/transformations are still evaluated on the CPU; completed layers
are uploaded to the GPU for alpha-aware compositing. FFmpeg downloads the
finished video to system memory for Avalonia's `WriteableBitmap`.
GPU-accelerated encoding is separately controlled in the export dialog.
This is not a zero-copy compositor. Depending on the GPU, codec and media,
upload/readback can outweigh blending gains; compare with **GPU: Off**.
Audio remains CPU decoded and played via NAudio.

### Manual Windows GPU validation

After a local build, a standalone decoder check is available without adding
any automated build workflow:

```powershell
powershell -ExecutionPolicy Bypass -File scripts/Test-GpuPreview.ps1 -MediaPath "C:\Video\clip.mp4"
```

The script uses the bundled FFmpeg executable when present, checks that
software decoding produces complete BGRA frames, then independently tests
D3D11VA decode. On systems without supported hardware it reports a warning
instead of claiming the hardware decoder passed.

1. On Windows with a modern NVIDIA, AMD or Intel graphics adapter, import a
   hardware-decodable H.264 or HEVC video and add it to V1.
2. With **GPU: Auto**, play several seconds. Check the footer says
   **GPU decoding (D3D11VA)** only after FFmpeg produces real GPU frames.
   Verify the image advances, has correct colours, and audio plays.
3. Use the Clip Effects panel (rotation, position, zoom) during playback;
   confirm the image changes correctly, and try scrubbing while paused.
4. Click **GPU: Off** during playback. The clip should continue at the current
   playhead with **Software decoding** in the footer. Switch back to Auto.
5. Try an unsupported codec or run under Remote Desktop/Microsoft Basic
   Display Adapter (if available). The video should fall back to software
   rather than remain black or frozen; test frame-stepping and rapid seeks.
6. Change the setting, close and reopen CrypticVideo, and confirm the choice
   persists without modifying project JSON.
7. Compare CPU/GPU utilisation on a long 4K/HEVC source. This release is
   GPU-assisted *decoding*, not zero-copy texture presentation.

## Real timeline thumbnails and waveforms (0.5)

The timeline now shows **actual decoded video frames** and **measured audio
amplitude peaks** from imported source media, rather than generated UI
placeholders.

- **Video filmstrips:** FFmpeg decodes a source thumbnail every second, fitted
  into a 160×90 preview tile. Tiles repeat along V1/V2/V3 so you can find
  cuts and identify the footage without opening the source in another window.
- **Audio waveforms:** FFmpeg decodes first-channel audio into 8 kHz mono PCM.
  Each displayed peak is the maximum absolute sample magnitude across 50 ms
  (20 peaks/sec). A1/A2 show prominent waveforms. Video clips that contain
  audio show a smaller waveform beneath the filmstrip. A clip's Volume dB
  effect is reflected in its waveform height.
- **Source-time accurate:** thumbnails and waveform peaks follow the clip's
  SourceIn offset and duration. A trimmed or split clip displays the
  corresponding later section of the original file.
- **Responsive caching:** visible timeline sections are decoded in 8-second
  video and 20-second audio chunks, with at most two FFmpeg workers running at
  once. A bounded in-memory cache retains recently viewed frames and peaks.
  Scrolling requests new chunks; reopening projects and relinking source media
  cancels stale work and clears the cache. Missing/offline sources are shown as
  offline without starting FFmpeg.
- **Long timelines:** the scrollable width grows with clips beyond the former
  fixed 1800-pixel editor canvas, and only the currently visible part of the
  timeline requests thumbnails/waveforms.
- **Source previews, not final compositing:** timeline images show the raw
  source frame, not the clip's rotation/zoom or a multi-track effect stack.
- **No new dependencies or installation:** the bundled ffmpeg.exe is reused;
  the cache is memory-only and not written into project files.

Initial thumbnail/waveform generation is asynchronous, so newly imported clips
may show solid colours briefly while FFmpeg fills the visible cache. These
previews are *editing aids* and do not alter exported media.

### Manual Windows smoke tests

1. Import a clip with clearly changing frames and sound. Drag it to V1.
   Check that multiple **different** images appear along the video clip and
   a real waveform appears on its linked A1 audio clip.
2. Import an audio-only WAV/MP3, drag it to A2, and verify its waveform follows
   actual loud and quiet portions. Compare against silence.
3. Trim two seconds from the start and split the clip. Verify filmstrip and
   waveform no longer start at the original opening frame/sample.
4. Move, undo, redo, copy and paste the clip. Waveform and thumbnails should
   keep referring to the correct media and source offsets.
5. Scroll and zoom through a several-minute timeline. Check responsiveness:
   only visible chunks decode, offscreen media doesn't cause massive work,
   and later portions become visible after scrolling.
6. Save/reopen a .crypticvideo project; verify previews regenerate without
   storing cached raw video/audio inside project JSON.
7. Temporarily move a referenced file, reopen the project and relink it.
   Verify the offline marker appears, then thumbnails and peaks refresh for
   the new file.

## Professional timeline editing (0.4)

A five-track, frame-aligned, multi-selection timeline now supports trim,
move, snapping, linked edits, ripple delete and in-memory undo/redo.
The Edit menu and timeline toolbar expose the most frequent commands.

### Mouse gestures

- **Click** a clip to select it; **Ctrl+click** adds/removes a clip and its
  linked partners from the selection. **Shift+click** selects a range on the
  clicked track, including any linked partners.
- **Drag a clip body** to move all selected clips horizontally. Drag
  vertically to another compatible video or audio track; linked video/audio
  pairs move together (V1 maps to A1; V2/V3 map to A2).
- **Drag the first or last 10 pixels** of a clip to trim its in/out point.
  Left trimming updates SourceIn; right trimming stops at the media's actual
  source duration. The minimum clip length is one sequence frame.
- **Magnetic snapping** aligns movements and trims to the playhead, other clip
  edges and time zero within a nine-pixel threshold. Use **Snap: On/Off** (or
  press S) to toggle. Hold Shift **after starting a drag** to temporarily
  bypass magnetic snapping. All edits remain aligned to the 30 fps timeline.
- **Linked source media:** dragging a video file with embedded audio onto
  V1/V2/V3 automatically creates linked audio on A1/A2. Both clips can be
  trimmed, moved, split and deleted together. This audio clip is an editable
  representation; live preview and export mix the independent audio track
  once, avoiding duplicate embedded video audio.
- Existing clip overlaps are allowed; there is no automatic overwrite.

### Keyboard shortcuts

| Action | Shortcut |
|---|---|
| Undo / Redo | Ctrl+Z / Ctrl+Y (also Ctrl+Shift+Z) |
| Select all clips | Ctrl+A |
| Copy selected / Paste at playhead | Ctrl+C / Ctrl+V |
| Split selected clips at playhead | Ctrl+K |
| Delete selected clips and linked partners | Delete |
| Ripple delete selected **time interval** | Shift+Delete |
| Link selected clips / Unlink group | Ctrl+L / Ctrl+Shift+L |
| Toggle magnetic snapping | S |
| Save project / Save As | Ctrl+S / Ctrl+Shift+S |

**Ripple delete removes the entire time interval between the earliest selected
start and latest selected end on *every* track**, including content not
explicitly selected. A clip spanning that interval is split into a preserved
left part and a right part moved earlier with its SourceIn updated. This is
a sequence-wide time deletion, not a track-only delete. Standard Delete
removes only selected clips and their linked partners without moving others.

Copy/Paste uses a temporary **in-app** clipboard for the current project; it
duplicates clip instances with their effects, source offsets and independent
link group IDs. Undo/redo retains up to 100 editing states in memory and
clears on New/Open (it is not stored in .crypticvideo files).

### Manual editing regression checklist (Windows)

1. Drag MP4 with embedded audio to V1 at 00:05. Verify linked video on V1
   and audio on A1 at the same start; check that the preview plays once.
2. Drag near the left/right clip edges. Check SourceIn and Duration as you
   trim; verify no negative offsets and no trim beyond media duration.
3. Move the linked pair, drag between video tracks and confirm both pieces
   remain in sync. Check snap-to-playhead and snap-to-clip boundaries.
4. Hold Shift while dragging and verify snapping bypass; toggle Snap Off
   and On with S.
5. Ctrl+click two clips, move them together, delete them, undo and redo.
   Shift+click a same-track range; confirm selection expands linked pairs.
6. Split a linked pair at the playhead. Confirm two independently movable
   linked groups and source-accurate playback on either side.
7. Copy a pair and paste at the playhead. Confirm pasted IDs are unique,
   their effects and offsets match, and edits do not move the original pair.
8. Ripple-delete a range crossed by a longer clip on another track.
   Confirm that clip is divided, its surviving right portion is shifted
   left, and SourceIn skips the deleted time correctly.
9. Save, close and reopen the project; confirm linked groups, splits,
   edits and effects persist. Verify undo is reset after reopening.
10. Float/re-dock the Media Bin and Effects panel and confirm timeline
    selections and preview continue working.

## Drag-and-drop workflow

- **Windows Explorer → project:** drag one or more local video/audio files from
  Explorer onto the CrypticVideo window or into the Media Bin (also when floated).
  Files are passed through the same ffprobe import routine as **Import Media**.
  Duplicates are skipped by local file path and unreadable/unsupported files are
  reported in the status bar. Importing does not move or copy the original files.
- **Media Bin → timeline:** drag an imported item onto a timeline row. The blue
  outline previews its start time and chosen track. Drop on V3/V2/V1 for video,
  or A2/A1 for audio; video files with audio can also contribute audio-only clips.
  The start is snapped to the 30 fps sequence grid and existing clips are left
  in place (overlaps are currently allowed). Drop placement follows the time
  ruler position, including horizontal scroll.
- **Double-click** or **Add to timeline** still appends selected media to V1
  (video) or A2 (audio). Imported video with audio now creates a linked A1/A2 clip.
- The timeline now mixes independent A1/A2 clips and linked audio during
  playback, including gaps and audio-only sequences.

Manual Windows checks:

1. Drag a selection of MP4, MOV and WAV files from Explorer into the Media Bin.
2. Drop duplicates and a folder; verify duplicates aren't added and the folder
   is skipped without crashing.
3. Search for an imported asset, drag it to V1 at 12s, and verify selected clip,
   snapped start and decoded still preview.
4. Drag the same asset to V2 and V3 and verify copies appear; drag audio to A1.
5. Drag a video-only file onto A1 or audio-only file onto V1; verify invalid
   track cursor and no new clip.
6. Float the media bin and repeat the Explorer import and timeline drag workflow.

## Clip Effects panel

Select any clip on the timeline to edit its properties in the **Clip Effects**
panel at the right of the editing workspace. As with the existing docks, use
the ↗ control to float this panel into its own window, or close the floating
window to dock it again.

- **Rotation:** -180° to +180°, around the centre of the source image.
- **Zoom:** 0.25× to 4×, with the source resized around the centre.
- **Position X / Y:** move the transformed image horizontally or vertically,
  in preview pixels. Outside the image, the monitor shows black.
- **Volume:** -60 dB to +12 dB, applied to the source clip's embedded audio.
  The default is 0 dB (unchanged); high gains may clip audio.
- Sliders and editable numerical fields can both change values. Each control
  has its own reset button, and **Reset all** restores defaults.
- Effects belong to the **timeline clip instance**, not to the imported asset:
  multiple copies of the same source can look/sound different. Splitting a
  clip preserves its settings on both halves.
- While playback is running or paused, changing properties on the clip under
  the playhead updates the FFmpeg preview after a short debounce. No
  permanent edits are made to the imported source file.

**Current limitations:** Keyframe interpolation is linear, there are no
effect graph/node editors, and the realtime viewer is still single-layer.
Offline MP4 export applies the full animation, video transitions and independent
audio mixing. The preview uses embedded/linked audio, not a realtime A1/A2 mix.

### Manual effect verification (Windows)

1. Import a video with speech or music and add it to V1.
2. Position the playhead within the clip, select it, and rotate by 30°.
   Confirm the image rotates in a still preview and while playing.
3. Test 2× zoom, 0.5× zoom, and both positive/negative X/Y positions.
4. Reduce volume by 12 dB, then increase it; confirm embedded audio level
   changes. Reset it to 0 dB.
5. Make two timeline instances of the same media; change only one instance
   and confirm the second retains its default settings.
6. Split a modified clip and confirm both halves retain the effect values.
7. Float/re-dock the Clip Effects panel, then use Reset all.

## Try real playback

1. Choose **Import Media** and select an MP4/MOV/MKV/WebM file.
2. CrypticVideo calls ffprobe to extract the **actual duration**, video/audio
   streams, dimensions, and source frame rate. Unsupported or undurationed media
   will be reported rather than silently added as ten-second placeholders.
3. Double-click the imported file in the media bin to append it to V1.
4. Click the timeline ruler (or use the step buttons) to choose a position.
   The monitor decodes a still frame after the scrubbing debounce.
5. Click **Play** in the program monitor or timeline, or press **Space** when
   focus isn't in a text box. Press again to pause.
6. Adjacent source-linked clips play consecutively and split clips respect
   their source-in offsets. The topmost visible video track wins during overlap.
   Use **Ctrl+K** to split at the playhead.

The viewer renders a letterboxed **960x540, 30fps BGRA** preview
using Avalonia WriteableBitmap. Its displayed timeline timecode still reflects
the sequence's 30fps timebase, not necessarily the file's native frame rate.
Video audio is decoded by FFmpeg into 48kHz stereo PCM and played on the
default Windows device via NAudio. It is a best-effort preview clock,
not sample-accurate synchronized editing playback.

## UI features retained

- Dark editing workspace, resizable docks, and float/re-dock
- Searchable media bin and real media durations
- Custom five-track timeline, zoom, click/drag playhead, clip drag, split,
  delete, frame stepping and inspector
- Optional *Demo clips* for layout testing (not linked to playable media)

## Known limitations

- Live preview pre-decodes bounded 60-second FFmpeg windows using a bounded
  video frame queue and buffered PCM output. It keeps the same soundcard
  stream and output-device clock as those windows change, rather than
  stopping and reopening playback at the 60-second boundary. Seeking and
  editing effects still restart the render snapshot; CUDA blending may be
  accelerated but decoding/effects/presentation are not zero-copy.
- Video presentation is scheduled against WaveOut's played-byte position
  (48 kHz stereo PCM) when an audio device is available, with a stopwatch
  fallback for video-only playback. Audio/video synchronisation is still
  subject to device-driver latency and FFmpeg decode stalls.
- D3D11VA hardware decoding is optional. Software filters, GPU-to-CPU frame
  transfers, fixed 30fps preview cadence and basic wall-clock/PCM playback
  do **not** guarantee frame-perfect A/V sync or low-latency 4K scrubbing.
- The media importer requires a usable finite duration and local files.
- Scrubbing starts a new short-lived FFmpeg process after a debounce; a long-
  running native decoder and advanced caching should replace this later.
- Timeline thumbnails and waveforms are generated asynchronously; previews may
  initially be empty during decoding and use a bounded in-memory cache.
- Zero-copy GPU compositing (without per-layer GPU upload/download)
  and fully state-preserving audio filters across decoder window boundaries
  remain future performance milestones. Source proxies are available
  for high-resolution footage.

## Verification

There is no automated GitHub build workflow. Build and verify the application
locally with `dotnet build CrypticVideo.csproj -c Release`, then perform the
following manual Windows smoke test:

- Start the app with no system FFmpeg installed or available on PATH.
  Verify bundled FFmpeg is found inside the application output folder.
- Import a video with visible movement (for example, a camera pan or a clock)
  and press Play. Confirm the preview image itself advances continuously,
  not just the timecode, for at least 10 seconds.
- Pause and verify the frame stays still; press Play again and confirm the
  preview resumes from the paused position.
- Seek/scrub to several different positions and verify each shows the correct
  new frame without requiring the window to be resized.
- Import MP4 with audio and confirm actual duration, picture and sound.
- Pause/resume, seek with the ruler, step back/forward and verify source-in
  offsets after splitting.
- Try two adjacent V1 clips and one V2 overlay; check the top-track priority.
- Start playback and then float/dock the preview monitor.
- Close the application during playback and verify there are no orphaned
  ffmpeg processes.

## Notes

The application assembly, namespaces, project and GitHub repository all use
**CrypticVideo**. Source of truth:
https://github.com/Cryptyc/CrypticVideo


### Masks and motion tracking

Select a video or title clip and expand **Masks & Motion Tracking** in Clip
Properties. Add a rectangle or ellipse (up to four masks per clip), pick a
mask, and drag its outline in the preview monitor to move it or the lower-right
handle to resize it. The inspector also provides normalized centre/size sliders,
feathering, an invert toggle and a per-mask enable switch.

- **Mask clip visibility:** cut out the region, revealing video tracks below.
  Enabled masks combine as a union, and invert reverses the selected shape.
- **Mask colour / stacked effects:** blend the processed pixels over the original
  within the mask, ideal for localized blur, exposure or a colour look without
  hiding the rest of the source. Base style, grade and the ordered effect stack
  are all included in that processed branch.
- **Track ◀ / ▶:** follows a textured target backwards/forwards from the
  playhead in cancellable 20-second passes, using 8-fps image matching. Follow
  with another pass after seeking as needed. Clips must have imported video
  media; titles, stills and nested-sequence clips cannot act as tracker sources.
- **Follow movement / Pin to subject:** choose a title or video overlay clip on
  a higher overlapping track, then transfer the tracked motion as ordinary
  Position X/Y keyframes. Follow preserves its initial placement; Pin positions
  its centre on the tracked subject. This replaces existing X/Y keys on the
  destination and is undoable.
- **Save/edit:** mask shapes, feathering, tracking keys and application mode are
  saved in version 9 project files; copy/paste, split, ripple delete, undo/redo,
  preview seeks and export all preserve the clip-local results.

Masks are image-space, translation-only shapes; tracking does not estimate
rotation, scale, occlusion or depth. Inspect the track around cuts and fast
motion. Complex masks use FFmpeg's software alpha expression processing, so
high-resolution preview/export can be slower than unmasked clips.


## CUDA GPU-accelerated compositing (GPU Auto)

**Available on Windows with a supported NVIDIA GPU and FFmpeg containing
the CUDA overlay filter.** Unlike D3D11VA decoding, this path uploads the
processed video layers to one shared CUDA device and blends them with
`overlay_cuda`. Both realtime preview and GPU-encoder MP4 export use the
same FFmpeg graph, preserving timeline layer order, per-clip positioning,
animated transforms, opacity, fade transitions, masks, and effects.

The per-clip transforms, colour correction, effect stack and masks run before
GPU upload. The rendered composition is downloaded as YUV420 for export (or
converted to BGRA for the Avalonia preview). CPU audio mixing is unchanged.
This is **GPU blending, not a GPU effects engine**.

**Selection/fallback:** The preview monitor's **GPU: Auto** tries CUDA blending
for sequences with two or more video clips in the preview window. For single
video layers, ineligible sequences, or failed CUDA starts, it attempts D3D11VA
decoding when appropriate, then falls back to CPU decoding/compositing. Once a
CUDA failure is observed, subsequent windows skip that backend until GPU Auto
is explicitly re-enabled. Nested sequences continue to use CPU compositing.
**GPU: Off** always uses the software preview renderer.

For export, the **Automatic/GPU Only** encoder workflows try CUDA compositing
when an eligible multi-layer sequence uses a hardware encoder. If the CUDA
filter/device is unavailable, the app retries CPU compositing with the **same
encoder** before trying another encoder. **Software Only** exports never
activate CUDA. The export status explicitly distinguishes GPU **encoding**
from GPU **layer compositing** and reports a fallback when used.

### Manual GPU compositing verification

1. On a supported NVIDIA/Windows machine, put overlapping V1, V2 and V3
   clips on the timeline. Enable **GPU: Auto**, play and scrub. Check the
   monitor footer reports **CUDA GPU layers**, not just D3D11 decoding.
2. Add an animated Position X/Y track, a dissolve, opacity adjustment, mask,
   colour look and blurred stacked effect. Compare the resulting frames with
   **GPU: Off**, including during overlapping and non-overlapping intervals.
3. Repeat with a proxy source, a still image overlay, and a title. These
   should remain alpha-composited and visibly positioned the same way.
4. Disconnect the NVIDIA GPU or test a device/FFmpeg build lacking CUDA.
   Playback and seeks must recover with D3D11VA or software; retry by toggling
   GPU Off/Auto.
5. Export with a supported GPU encoder and compare with **Software Only**.
   Confirm GPU compositing is reported only when it actually succeeded.
6. Repeat with a nested sequence. It should use the existing CPU composite,
   not an unsupported nested CUDA graph.
7. Cancel a GPU export and verify that no incomplete destination replaces
   the previous MP4. Check audio sync and the output duration.

**Known limitation:** CUDA compositing requires a CUDA-capable NVIDIA device.
Intel/AMD hardware encoders still work, but their layer compositing remains
CPU-based unless a compatible CUDA GPU is also available. Image transfer
costs can make a simple two-layer 720p preview slower, so the gain is
workload-dependent. Full zero-copy GPU decoding, effects and presentation
remain future work.


## Background rendering & smart preview cache

**Background rendering is enabled by default** and uses a bounded, disposable
disk cache at `%LOCALAPPDATA%\\CrypticVideo\\render-cache`. The editor
composites six-second (180-frame) sections with the **same video filter graph
as live preview** and encodes them as lossless BGRA FFV1/Matroska files. A
single low-priority FFmpeg worker renders the section under the playhead,
then the next seven sections and two behind; it reranks work on seeks and
edits. Work planning and content hashing run off the UI thread.

While playing, the video worker decodes complete cached sections directly
into the existing bounded BGRA frame queue and preserves the audio device's
continuous PCM clock. Scrubbing uses cached frames when the entire requested
burst is present. Otherwise the existing hardware-assisted or CPU FFmpeg
compositor works normally. The monitor status explicitly reports when
**lossless cached preview** is in use.

A cache key includes the exact sliced visual filter graph (ordered layers,
effects, fades, masks, positions and keyframes), input source offsets, proxy
choice, file length and file modification timestamp. A change to one clip
invalidates **only tiles whose rendered result changed**, not the whole
project; previously rendered unchanged sections can be reused even after
restarting CrypticVideo. Audio is never cached here: the normal audio mixer
continues operating on originals.

- **Timeline ruler:** green bars = fully cached; amber = rendering;
  muted blue = scheduled; red = a failed cache tile. The UI shows the
  recently visited, locally planned sections rather than scanning an
  entire multihour project just to draw the ruler.
- **Preview monitor:** click **Cache** to enable/disable reuse. The status
  shows ready/planned tiles in the current working area.
- **Options → Preferences:** choose background rendering and a 512 MB,
  2 GB (default), or 8 GB disk budget. Old completed tiles are pruned by
  least-recent use once the budget is exceeded.
- **Options → Clear preview render cache:** cancels background work and
  deletes disposable cache files. Original media, project and final export
  remain untouched.
- Partial renders use unique temporary files and are never marked ready.
  Failed cache reads are evicted automatically, then playback falls back
  to normal live compositing without aborting the edit session.

### Manual acceptance checks

1. Load a multi-layer sequence with stacked effects, masks, fades and
   keyframes. Leave the playhead parked. The ruler should show amber,
   then green bars near the playhead; reopening the project should
   rediscover valid disk-cached tiles.
2. Play through green and uncached regions, checking both continuous audio
   and exact visual transitions. The monitor should identify cached
   playback when applicable. Scrub and frame-step within a green tile.
3. Change an effect in the middle of the timeline: only overlapping tiles
   should need rendering again. Undo the edit and confirm the previous
   completed tiles are immediately reusable. Repeat with relinked media
   and switching proxy Auto/Off.
4. Seek rapidly across several regions while background rendering is
   active. Rendering should reprioritize the new playhead; no stale frame
   or old project should replace the live viewer.
5. Switch Cache Off and compare the visual result against Cache On, with
   CUDA GPU Auto and GPU Off. Cached playback should never require a
   working GPU or an available original media decoder at read time.
6. Set the cache budget to 512 MB and render enough footage to exceed
   it. Confirm oldest completed files are pruned and no project files
   are removed. Clear the cache during rendering and after playback.
7. Cancel background work by switching projects, disabling caching, or
   closing CrypticVideo. Reopen, check partial files were never used,
   and ensure exports still render at their requested original resolution.

**Scope:** Cached preview is still 960×540 at 30 fps; it does not replace
high-resolution export, build a full-resolution render cache, or accelerate
audio processing. Lossless FFV1 takes disk space and some background CPU
time; for simple single-clip edits, live decoding may already be faster.

## Dynamic video and audio tracks (project format v10)

Every sequence now has an editable collection of video and audio lanes rather
than a fixed V1–V3/A1–A2 layout. Existing projects open with their original
five tracks in the same order and retain their mixer settings and clips.
Newly saved projects use **format v10** to retain stable track IDs and layout.

Choose **Tracks → Add video track**, **Add audio track**, or
**Manage tracks…**. The manager supports:

- Up to **24 total lanes** per sequence (at least one video and one audio).
- Add, rename, delete (with confirmation when clips will be removed),
  and move tracks up/down within their video or audio sections.
- Per-video-track **Visible** and **Opacity** controls. Muting/soloing
  continues to use each track's independent mixer strip and the timeline's
  M/S buttons; locking prevents clip edits. Opacity multiplies each clip's
  alpha before it is layered with the other tracks.
- Optional **Group name** for visual organization. Groups are labelled
  on the timeline; they do not change audio routing, create submix buses,
  or collapse lanes.
- Undo/redo for track additions/removals, reordering, labels, visibility,
  opacity, grouping, locks and channel mix changes.

Video rows always precede audio rows, with **top video on top** during
compositing. New video tracks are inserted at the top; new audio tracks
are inserted before the existing audio lanes. A dropped video with embedded
sound creates its linked audio on the appropriate existing audio lane.
Both halves remain linked through track moves. Titles, nested sequences,
Explorer drops and Media Bin drops accept the new lanes.

The inspector mixer, dedicated Audio workspace, sidechain ducking and
automation controls are rebuilt for each sequence's track collection.
Each track retains its own gain, pan, EQ, dynamics, automation and mute/solo
settings when moved. Nested sequences use their own independent track
layouts. The GPU/CPU compositor, background render-cache, live preview,
and MP4 export share the same dynamic layer order.

### Manual validation

1. Open a v9 project; verify the familiar five tracks, positions and
   A1/A2 mix. Add two video and three audio lanes, save, reopen, and
   verify all track IDs, labels, ordering, locks and settings survived.
2. Move a video clip onto a new layer, then move its linked audio. Trim,
   split, drag to reorder, and drop media from both the Media Bin and
   Explorer. Check video cannot be placed in audio lanes and vice versa.
3. Hide a video track and fade another track's opacity from the manager.
   Compare GPU Auto/Off preview and MP4 export, including black gaps,
   masks, transitions, stills and titles.
4. Reorder audio tracks with different EQ, pan, gain automation,
   and ducking settings. Confirm each channel retains its settings,
   sidechain ducking remains audible, and the master output is unaffected.
5. Delete a track containing clips after confirming, then undo/redo.
   Ensure no dangling index, stale selection or orphaned UI strip.
6. Create a nested sequence with a different track count, insert it into
   a host sequence and verify both video layering and audio mixing.
7. Add tracks to the 24-lane cap, switch between differently configured
   sequences, and scrub/play while background previews are populated.
   Confirm UI can scroll vertically and project load rejects corrupted
   track IDs, invalid track counts and clips assigned to the wrong kind.

**Scope:** Track groups are organizational rather than collapsible or
routable submix buses; those can be built on this persistent track-ID
foundation later. Video output is still a fixed-resolution timeline with
the existing alpha overlay behaviour.


## Video stabilisation (two-pass vid.stab)

Video clips can be stabilised without changing the original media, edits,
trim points or project files:

1. Select a video clip and expand **Video Stabilisation** in Clip Properties,
   or drag **Video Stabilisation** from the Effects browser onto a clip.
2. Enable stabilisation and adjust **Camera smoothing** (0–120 frames),
   **Motion sensitivity** (1–10), **Edge handling** (keep borders,
   automatic fixed crop, or automatic dynamic crop), and **Extra edge
   zoom** (0–20%). Larger smoothing values remove more jitter but can
   dampen intentional handheld pans. Fixed/dynamic automatic cropping
   trades a little image area for fewer black borders.
3. Press **Analyse & prepare**. CrypticVideo runs FFmpeg's
   `vidstabdetect` pass and then `vidstabtransform` on the **entire
   original video**, showing progress and allowing cancellation.
   The resulting original-resolution source is stored in
   `%LOCALAPPDATA%\\CrypticVideo\\stabilization-cache` using lossless
   FFV1 in a Matroska file; the source audio stream is copied.
4. When preparation finishes, playback, scrubbing, nested sequences,
   GPU/CPU compositing, background-rendered preview and export use that
   stabilised source. The source retains its full frame timeline, so
   splitting and trimming do **not** reset smoothing at each seek.
   Existing colour grading, transitions, masks, overlays and clip
   transforms still operate after stabilisation.

All settings are saved with each clip in **project format v11** and
participate in undo/redo, copy/paste and split operations. Older project
versions (1–10) still open with stabilisation disabled. The cache key
includes the source's path, size, modification timestamp and recipe;
settings or source changes require another analysis. Other clips using
the same media and recipe reuse the finished file. Old prepared media
is pruned when the cache exceeds roughly 24 GB; **lossless files can be
large**, especially for long or high-resolution footage.

**Important:** Until preparation succeeds, the editor shows the original
video and indicates that the stabilised source is pending. Export
**refuses to silently omit stabilisation**, asking you to prepare the
enabled clip first. Preparing is a user-initiated operation rather than
a background task that unexpectedly transcodes hours of media.

The selected FFmpeg executable must include the `vidstabdetect` and
`vidstabtransform` filters (libvidstab). A missing filter or failed
analysis is shown as an actionable FFmpeg error; no partial intermediate
is treated as complete. **Cancel** stops FFmpeg and removes temporary
files; switching/closing the project cancels active processing.

### Stabilisation manual validation

1. Use a short, visibly shaky 1080p H.264 clip with recorded audio;
   enable stabilisation, prepare it, confirm original-resolution output
   and audio alignment, and compare before/after with the effect toggle.
2. Try smoothing at 5 and 60 frames, sensitivity 2 and 9, border
   preservation, fixed crop, dynamic crop and additional zoom.
   Verify that adjustments invalidate readiness until re-analysis.
3. Scrub to the middle of the clip, play across a split/trim boundary,
   and compare full export with GPU on/off preview. Motion should not
   restart at seek or preview-window boundaries. Test titles, LUTs,
   stacked effects, masks and transitions over the prepared video.
4. Save/reopen a v11 project, undo/redo the stabilisation setting,
   duplicate/split the clip and verify identical recipes reuse the file.
5. Attempt export before preparing and verify an explanatory error.
   Cancel during pass one and pass two and verify no incomplete file is
   used. Test a missing source and a FFmpeg build without libvidstab.
6. Check prepared footage with embedded/linked audio, as well as a
   video-only source. After source relink or timestamp/size change,
   confirm that old cached footage is not reused.

## Multicam editing (project format v12)

A **multicam group** combines two to eight separately imported camera
recordings into one editable angle stream. Open **Multicam → Create multicam
edit…**, select the cameras, choose a synchronisation method, pick an audio
master and destination video track, then create the group at the playhead.
The original recordings are never rewritten or resampled by the multicam
editor.

**Sync options:**
- **Audio waveform:** Decode the opening three minutes of each camera's audio
  as a low-rate envelope and correlate it with the first camera to estimate
  a shared synchronisation offset (within ±60 seconds). If camera sound is
  missing or the correlation is ambiguous, the editor **rejects** the
  match instead of silently choosing a random alignment.
- **Embedded timecode:** Read the camera's SMPTE timecode tags using ffprobe,
  with drop-frame accounting for 29.97/59.94 fps. Align recordings by the
  latest start time, including near-midnight rollovers. Timecode must be
  available on **every** chosen camera.
- **Manual:** Enter, for each camera, the source position in seconds at
  multicam time zero. Useful for independently recorded footage or for
  footage with a visible clap but no compatible timecode/audio track.

The resulting multicam video segment begins on the chosen video track;
if a master audio source is selected, a separate **continuous audio clip**
is inserted on the corresponding audio track. The group's usable duration
is bounded by the available overlap across all angles. Video clips
suppress their own embedded audio, avoiding duplicates and changes to the
audio mix during an angle switch.

Open **Multicam → Open multicam monitor…** to see up to eight camera
thumbnails (using editing proxies when available). With the playhead over
a multicam segment, click an angle or press **1–8** while the monitor is
focused. This creates a **frame-aligned video cut** at the playhead; the
clip following the cut changes to the chosen source with its correct
synchronised source offset. Cuts work while paused or playing. During
playback, the video decoder is replaced independently while the existing
WaveOut audio device, audio mixer and master playback clock continue.
If an angle lacks footage at the cut, that switch is disabled.

Multicam cuts are **ordinary timeline clips**: trim, ripple, split, drag,
copy/paste within the same sequence, attach masks/graphics, apply colour
grades, use keyframes, and undo/redo angle changes. Every cut uses the
normal FFmpeg preview/export graph; the project retains original media
references. No proxies or prepared media are required for final export.
Video and audio track management continues to work independently.

Groups and cut membership persist in **project v12** on a per-sequence
basis. Projects saved in earlier versions (1–11) remain loadable.
Invalid camera IDs, missing source references, duplicate angle entries or
clip-to-angle mismatches are rejected on load. The sync method and offsets
remain saved even when the monitor is closed.

### Manual multicam validation

1. Import three cameras with a common clap and audio. Create a waveform-
   synced multicam group; verify clip overlap, matching action frames,
   and continuous single-source audio. Repeat with different timecodes
   and manually supplied offsets, including a silent camera.
2. Play the multicam clip and click cameras or press 1–3 at several times.
   Verify continuous audio, visible angle changes, frame-accurate cut
   positions, and no duplicate audio from camera switches.
3. Pause on a cut, scrub across it, split, ripple-delete, trim and undo/redo.
   Verify angle source offsets stay aligned after every edit. Switch to
   another angle near the tail of the shortest camera recording.
4. Combine the edited multicam segment with stacked effects, subtitles
   (if present), graphics, dynamic tracks, masks and a nested sequence.
   Compare preview with MP4 export at the same cut frames.
5. Save/reopen a v12 project, then verify group names, offsets, selected
   angle IDs and camera cuts. Open an older v11 project and ensure its
   regular clips are unchanged.
6. Switch sequences or close the project while sync analysis or angle
   thumbnails are processing. Verify workers cancel safely and do not
   mutate the new project.
7. Try waveform sync without shared audio, missing timecodes, locked video/
   audio destination tracks, more than eight cameras and camera media
   that does not overlap. All should show clear errors.

**Scope:** The multicam monitor previews source/proxy camera frames rather
than simultaneous full-resolution, full-effects composites. This keeps
up to eight angles responsive on normal editing hardware. Audio waveform
sync analyses the opening three minutes and supports ±60 seconds of
relative shift; complex recordings may need manual alignment. Multicam
audio follows the selected dedicated master track; switching angles does
not automatically switch the audio microphone.

## Advanced keying and rotoscoping (project format v13)

CrypticVideo supports a non-destructive **Chroma Key**, **Luma Key** and
**Rotoscope Polygon** using the same FFmpeg 9-compatible render graph for
still preview, continuous playback, background preview caching, nested
sequences and final export. Every setting belongs to its timeline clip.

### Chroma and luma keying

Select an imported video clip, open **Clip Properties → Advanced Keying**
or drag **Chroma Key / Green Screen** or **Luma Key** from the Effects
browser onto the clip.

- **Chroma key:** Sample the screen colour using **Pick in viewer**,
  or type a six-digit `#RRGGBB` value. Increase **Similarity** to cover
  uneven screen lighting and tune **Edge blend** for smoother transparency.
  **Green/blue despill** reduces reflected backdrop colour in foreground
  edges. The screen is keyed **before** despill so removing spill cannot
  change which original pixels match the sampled key colour.
- **Luma key:** Adjust **Luma threshold**, **Luma tolerance** and **Luma
  softness** for transparency based on brightness rather than RGB colour.
- **Matte edge feather:** Blur only the resulting **alpha channel**, 0–12
  pixels, leaving the subject's RGB details unaffected.
- **Off:** Disables the key without discarding settings. Use the existing
  **Reset all** command to reset keying and other clip effects.

Keying runs after colour/stacked-effect processing but before clip
visibility masks, roto polygons, transforms and overlay. You can combine
a colour key with an **inverted polygon mask** to eliminate garbage outside
the backdrop, or use a foreground polygon to isolate an object from a
difficult scene. Effect-specific masks still limit only the colour/stack
work; keying remains independent of that effect-only region.

The eyedropper decodes an actual unkeyed **source** frame at the current
clip time. It never samples the composited background beneath your
transparent clip, which would give the wrong key colour. When using
the eyedropper, pick a representative background region and refine
similarity/despill for the final matte.

### Rotoscope polygon

Choose **Clip Properties → Masks & Motion Tracking → + Roto Polygon**,
or drag **Rotoscope Polygon** from the Effects browser onto a video
clip. The default six-point contour appears in the viewer:

1. Drag a round vertex handle to reshape the contour at the current
   playhead position. That automatically writes a shape keyframe.
   The first edit after time zero preserves an original time-zero key.
2. Use **+ Vertex** or **− Vertex** to adjust topology; added or deleted
   points propagate consistently to every existing shape key.
3. **+ Key at playhead** adds an anchor without changing the current
   interpolated contour. Use **Remove key**, **Previous shape key** and
   **Next shape key** to edit animation. Vertex positions interpolate
   linearly between their keyframes.
4. Adjust **Feather**, **Invert**, and whether the mask limits clip
   visibility or only colour/stack effects.
5. Use existing **Track forward/backward** controls when useful to follow
   subject movement. The tracker supplies **whole-contour translation**,
   while per-vertex shape keys handle deformation manually. This is
   not automatic semantic subject segmentation.

The matte uses an even-odd polygon fill rule, supporting **concave
silhouettes**. Roto transparency is combined with any chroma/luma key
and the alpha channel is feathered without blurring the foreground.
Limits: up to **four masks per clip**, **16 vertices** and **48 shape
keyframes per polygon**. These bounds protect project and FFmpeg filter
complexity; detailed subjects may need multiple simpler passes.
Heavy roto masks can increase playback/render cost, so render-cache and
editing proxies are useful for complex sequences.

Polygon shape data, per-vertex keyframes, time offsets, motion tracking,
feather/inversion and video key settings are preserved through save/load,
copy/paste, split, trim, undo/redo and nested-sequence rendering.
Saving uses **project format v13**, while formats v1–v12 still load with
keying disabled and their original rectangle/ellipse masks unchanged.

### Manual keying / roto acceptance checks

1. Put a green-screen video on the upper video track and different
   footage underneath. Apply chroma key, sample the screen, refine
   similarity, blend, despill and feather. Compare before/after and
   preview GPU Auto/Off with a full-resolution MP4 export.
2. Repeat with an uneven blue backdrop and a bright/dark scene keyed
   by luminance. Check colour-key alpha after despill, low and high
   feather settings and transparent edges.
3. Apply a six-point roto polygon to an upper clip, reshape a concave
   region, insert/delete a vertex, invert and feather the mask, and
   verify underlying video shows through only where expected.
4. Add contour keys at several distinct times. Scrub across them and
   inspect interpolation, then run forward/backward tracking to move
   the full polygon and adjust individual vertices at key moments.
5. Split and trim the clip *inside* a polygon animation. Verify the
   cut boundary preserves the exact shape and tracker position on
   both sides, including short preview windows far from frame zero.
6. Combine effect-specific masks, colour grade, ordered effects,
   alpha opacity, title overlays, nested sequences and a video key.
   Confirm preview and export render the same layer order and alpha.
7. Save/reopen, copy/paste and undo/redo key and shape changes.
   Open an older v12 project. Reject malformed RGB colours, invalid
   polygon vertex/key counts and audio clips carrying video keys.
8. Check UI contrast/readability, picker cancellation, source footage
   that is missing/offline, locked tracks, and projects containing
   many timeline cuts and cached preview tiles.

**Scope:** This release provides a manually animated **polygon roto**
(not Bézier curves, AI segmentation or optical-flow deformation).
Existing texture tracking translates a contour; users refine its
silhouette by editing individual vertex keys. For reliable edges,
complex hair and motion-blurred details may require more detailed
rotoscoping work in subsequent iterations.

## Advanced Media Management (project format v14)

The **Media Bin** now supports hierarchical bins, saved smart collections,
per-asset tags/ratings/notes, metadata search, exact-content duplicate
identification, and recovery of multiple missing files at once. These are
project-local annotations: **organising, tagging and relinking do not move,
rename, remove or modify source footage on disk**.

### Organise imported footage

- **+ Bin** creates a project-owned media folder. If a folder is selected
  in the view selector, the new bin is created beneath it. Selecting a bin
  shows assets in that bin and its descendant folders.
- **Organize → Move selected to bin** moves the currently selected
  media entries to any bin or to **Unsorted / root**. Ctrl-click items to
  select multiple assets. **Organize** also renames or deletes the selected
  bin; deleting rehomes its contents and immediate subfolders to the parent
  instead of deleting footage. Folder IDs remain stable across rename.
- Imports through **+ Import**, Explorer file drop, and direct Explorer-to-
  timeline drop go into the selected folder when a folder view is active,
  otherwise into the root. Importing the same exact file path twice is
  still skipped. Moving an item between bins never changes its timeline
  clips, media ID or source path.
- Select one or multiple assets, then **Edit tags / rating / notes**.
  Tags are comma-separated and case-insensitive for searching, ratings
  are 0–5 stars, and notes are plain text. Multi-edit deliberately applies
  the same values to every selected asset.

### Find footage with live filters and saved collections

The search field accepts words, quoted phrases and space-separated
metadata conditions; all conditions must match:

| Search | Matches |
|---|---|
| `tag:interview` | Tag matching “interview” |
| `rating>=4` / `rating:3` | 4–5 stars / exactly 3 stars |
| `type:video` / `type:audio` / `type:image` | Video / audio-only / still images |
| `type:av` | Video with embedded audio |
| `status:missing` / `status:online` | Offline / present sources |
| `usage:used` / `usage:unused` | Referenced by any sequence / not on any timeline |
| `width>=1920` / `fps>=50` / `duration>60` | Dimension, frame-rate and duration thresholds |
| `path:camera_a` / `note:review` | Source directory or annotation |
| `duplicates` | Exact byte-identical files after the duplicate scan |
| `favorite` | Media rated at least four stars |

Plain search words match file name, path, tags, notes, type and resolution.
Additional condition examples: `rating<=2`, `height>=1080`,
`duration<=15` and `usage:unused type:video`.

**+ Smart** saves a named search query into the project. Its membership is
evaluated whenever the bin refreshes; rating, notes, tags, availability,
timeline usage and duplicate scan results remain live rather than being
snapshotted. **Organize** edits a smart query, renames the collection or
deletes its definition without affecting media. The view picker also
provides All Media, Unsorted, Missing, Unused, Favorites, Duplicates,
Video, Audio and Still Images as built-in smart views.

### Find exact duplicates

Choose **Find duplicates** to scan imported files. First the scanner
groups files by byte length; only potential matches are SHA-256 hashed
asynchronously with cancellation/progress. The scan compares **file bytes**,
not names or approximate image similarity, so copied clips with renamed
filenames are recognized. Files with different transcodes or colour
corrections are not considered duplicates.

Completed SHA-256 fingerprints are stored in the project and reused only
while **source byte length and last-write timestamp** still match. If a
source changes or is relinked, it must be hashed again. The **Exact
duplicates** view shows only confirmed duplicates. Scanning and viewing
never removes or merges media IDs; that protects cuts, multicam groups and
nested sequences from accidental source replacement.

### Recover missing or moved media

Select a single orange/offline entry and use **Relink** to choose its new
location. Or click **Find missing**, select a parent folder and let the
editor search its subfolders for the original filenames. Folder discovery
runs off the UI thread and can be cancelled. The search is bounded to
100,000 files and ignores folder symlinks/reparse points.

Candidates must match media stream types, frame dimensions/rate, and
approximately match recorded duration while satisfying the latest source
time referenced by any timeline. Only **unambiguous one-to-one matches**
are offered for automatic recovery. Multiple equally valid candidates,
files already attached to another online media ID and renamed source
files are left for the manual **Relink** workflow. The editor asks for
confirmation before applying the recovered paths.

Relinking updates the **existing media ID**, preserving every reference,
bin, tag, rating and note. Prepared media fingerprint hashes are cleared,
and preview/thumbnail/proxy caches refresh as necessary. Only source
references are changed; no files are moved or overwritten.

### Project format / limits

Version **v14** stores media bins, parent IDs, saved searches, tags, notes,
ratings and safe file fingerprints, with validation against invalid
folder trees, dangling folder references, duplicate IDs and malformed
hash metadata. Existing formats **v1–v13 remain readable**; their sources
appear in the Unsorted/root view without any annotations. Maximums:
256 bins, 128 smart collections, 32 comma-separated tags per entry,
0–5 stars, 4,000-character notes and 20,000 project media entries.

### Manual acceptance checks

1. Create nested Camera A / Day 1 and Camera B bins. Import media into
   each, multi-select and move items, rename/delete a parent and verify
   that media never disappears and its timeline source IDs are unchanged.
2. Assign tags, rating and notes to several assets. Test keyword queries,
   quoted phrases and combined conditions across folders, then save a
   smart search. Update a tag or rating and verify live membership.
3. Import two identical source files with different names and one
   visually similar but re-encoded copy. Run duplicate analysis:
   only the byte-identical files should appear. Cancel halfway through
   and ensure no unverified hashes appear. Edit a source file and
   verify a stale saved hash is not trusted.
4. Save/reopen a v14 project and verify bins, hierarchy, saved smart
   queries, all annotations and fingerprints. Load a v13 project and
   verify its media, timeline clips, multicam references and effects.
5. Move several project source files into a new directory, reopen the
   project and use **Find missing**. Confirm one-to-one compatible paths
   are recovered, metadata stays intact and timeline/audio playback
   continues after a cache refresh.
6. Test multiple same-basename files, a wrong-resolution replacement,
   different frame rates, insufficient duration, a source already
   imported under another ID and inaccessible directories. The
   automatic relink must skip ambiguous/incompatible candidates.
7. Test direct Explorer-to-timeline drops into an active folder,
   importing files while a smart view is selected, media list drag/drop
   onto the timeline, and adding selected footage after filtering.
8. Repeat duplicate and relink scans on a slow drive, cancel during
   processing, switch projects, and verify the UI remains interactive
   and no stale scan result mutates another project.

**Scope:** Smart collections are read-only saved searches, not physical
file-system folders. Duplicate detection is exact SHA-256 content
matching rather than perceptual video similarity. Media annotations
are saved and autosaved as project changes; they do not alter metadata
embedded in the source footage.

## Time Remapping & Speed Ramping (project format v15)

Time remapping changes which original media frame is played at every timeline
position. Unlike speeding up the preview player, it is a persistent,
**per-clip source-time map** used by the ordinary FFmpeg preview, background
cache, nested-sequence playback and full-resolution export.

Select a non-still video or audio clip and expand **TIME REMAPPING & SPEED
RAMPING** in Clip Properties:

1. Enable the time-remap effect or select **0.25×**, **0.5×**, **1×**,
   **2×**, **4×**, **Reverse**, or **Freeze**. Constant-speed presets update
   the clip's output duration so the same source interval is consumed.
2. For a speed ramp, double-click the speed curve to add up to 16 anchor
   points. Drag anchors horizontally to move their timeline times and
   vertically to set playback rate from **0.1× to 8×**. The first anchor
   stays at zero; intermediate points are frame-aligned. Choose
   **Linear speed** or **Smooth acceleration / deceleration**.
3. Click the speed graph to seek the viewer. Use **+ point**,
   **Remove point** and **Fit to remaining source** to refine the ramp.
   Ramps keep the source interval constrained to available footage,
   with an error when a proposed retime would exceed the media file.
4. Choose video frame resampling: **Duplicate/drop**, **Blend**, or
   **Optical flow** (FFmpeg `minterpolate`, substantially more expensive).
   Optical flow generates intermediate frames when playing slowly; it may
   create warping artifacts around fast motion or occlusions.
5. Choose audio handling: **Preserve pitch** (the FFmpeg `atempo` filter
   for supported constant-speed clips), **Change pitch** (`asetrate`),
   or **Mute**. Reverse, freeze and **variable-speed ramps currently
   silence the retimed audio** instead of generating unreliable,
   desynchronised sound. Add a separate music/voice track for these
   transitions when continuous audio is required.

Retiming a linked source-audio/video pair applies compatible changes to
both clips. Locked clips cannot be modified. Constant-speed operations
change clip output duration but intentionally do **not** ripple-shift
unrelated timeline clips automatically. Where clips overlap afterward,
normal track layering rules apply.

### How timing stays consistent

Every clip stores its original source-in timestamp, output timeline
duration, and an immutable list of speed points. The source position is
derived by integrating playback speed over clip-local time, with smoothstep
or linear interpolation. This mapping is shared by full rendering,
preview-window slices, source thumbnail sampling, trimming, splitting,
slipping, and undo/redo. Splits preserve the curve origin through
`CurveOffsetSeconds`, so the curve **does not restart at every cut or
short preview seek**.

The FFmpeg video filter rewrites frame presentation timestamps to match
the inverse source-time curve, then applies the selected frame
interpolation. Reversal buffers the selected source interval and plays
it backwards; a frozen clip selects exactly one source frame and extends
it as a still. Because reverse buffers video frames, prefer short cuts
over extremely long reverse sections on memory-constrained systems.

The normal compositing pipeline then applies clip effects, keying,
rotoscoping, transitions, titles, grading and audio mixing. Intermediate
video need not be permanently transcoded, and the original source
files remain untouched. Preview and export use the same retime
descriptions (the preview renderer merely slices the time window).

Retiming is saved in **project format v15**, with backwards compatibility
for projects v1–v14 (which default to normal 1× playback). Per-clip
speed curves and interpolation options are included in undo/redo and
copy/split. Nested sequence *contents* can be retimed; retiming a
nested sequence reference or a multicam angle segment directly is
disabled to prevent incompatible source-clock semantics.

### Time-remap manual validation

1. Import a 60/120 fps action clip and a 30 fps clip with an embedded
   audio track. Apply 0.25×, 0.5×, 2×, 4× and 1× presets. Confirm the
   clip duration changes correctly, linked video/audio remain aligned,
   and the same timeline time resolves to the same source frame in
   scrub preview and final MP4 output.
2. On a 10-second clip, add speed anchors at time 0 (1×), 3s (0.25×),
   6s (2×), 9s (1×). Compare linear and smooth curves, and inspect
   a frame near every anchor and after a split across the same curve.
3. Test reverse and freeze while paused and during playback; verify
   freeze holds a **single** frame even when the source is 120 fps.
   Test reverse next to ordinary clips and near source boundaries.
4. Compare duplicate/drop, blend and optical flow with low frame-rate
   and high-motion footage. Optical flow should noticeably increase
   processing cost without altering the clip's source-time map.
5. For constant-speed audio, compare pitch-preserving and
   pitch-changing modes. Verify muting for reverse, freeze and
   variable ramps, especially after splitting a linked A/V pair.
6. Try source exhaustion, locked tracks, cuts near the start/end,
   ripple delete, ripple/roll/slip/slide edits, copy/paste, and
   timeline dragging. Verify out-of-range time maps are rejected and
   clip lengths/other timeline references remain valid.
7. Combine a speed-ramped clip with stacked filters, stabilisation,
   masks/rotoscoping, colour keys, overlays, nested sequences,
   background cached preview and GPU/software rendering. Compare
   still frames and export at the same timeline timestamps.
8. Save/reopen a v15 project, undo/redo a speed-ramp edit, and open
   v14 media-managed projects. Check for intact media annotations,
   effects, audio automation and multicam groups.

**Scope:** Variable ramps currently apply to video with interpolated
frames, but not continuous time-stretched audio. The inverse PTS curve
is approximated with bounded interpolation anchors to keep FFmpeg
filter expressions reasonably sized; especially extreme ramps should
be checked in exported output. Real-time optical flow depends on
CPU/GPU resources and the bundled FFmpeg filter availability.

## HDR and colour management (project format v16)

CrypticVideo now supports tagged Rec.709 SDR, Rec.2020 HDR10/PQ and Rec.2020
HLG footage with **explicit working, preview and export colour transforms**.
Project colour preferences and source-file metadata survive save/load and
autosave. Source footage is never modified.

### 1. Set up the working colour space

In **Colour → HDR & Colour Management**, choose:

- **Rec.709 SDR (default):** Existing 8-bit SDR editing remains unchanged;
  tagged PQ/HLG source video is converted to linear light and tone-mapped
  into Rec.709 before grading and compositing.
- **Rec.2020 PQ / HDR10:** Compose decoded footage in Rec.2020 with 10-bit
  YUV frames, preserving HDR values through compatible filter stages.
- **Rec.2020 HLG:** Work and compose in Rec.2020 HLG with 10-bit frames.
  Colour space conversions also support PQ→HLG and HLG→PQ deliveries.

Adjust **HDR peak nits** (400–10,000), **SDR paper-white nits** for
SDR→HDR placement, and **Hable / Reinhard / Mobius** for HDR→SDR monitor
tone mapping. The renderer explicitly converts source transfer, matrix,
range and primaries using FFmpeg `zscale`, then uses linear-light
`tonemap` for HDR→SDR.

**Important:** Avalonia's viewer and the video scopes are SDR/BGRA.
An HDR working sequence is tone-mapped **after all its layers are
composited**, producing a monitor-ready Rec.709 image. This is **not an
HDR hardware output**, and scopes measure SDR values, not HDR nits.
HDR-to-SDR export applies that same final transform as the SDR monitor.
Nested sequence contents remain in the working colour space until the
root graph applies its one final display/delivery transform.

### 2. Detect and override source colour information

When importing video, ffprobe stores detected transfer function,
primaries, pixel depth, full/limited range, and MaxCLL/MaxFALL (when
available in the stream). The Media Bin identifies tagged HDR10/PQ and
HLG files; use queries `hdr`, `colour:pq`, `colour:hlg`,
`colour:sdr` or `bitdepth>=10`.

In the Colour workspace select a timeline video clip to inspect its
source. **Auto** uses the stored ffprobe tags, falling back to Rec.709
for unrecognised metadata. Choose a manual **Rec.709**, **Rec.2020 PQ**
or **Rec.2020 HLG** override when source tags are missing or incorrect.
An override changes only the project's *interpretation* of source
pixels; it never rewrites the original media.

For projects created before format v16, click **Re-read selected source
colour metadata** for footage that was already imported. New imports
are probed automatically. Relinking also re-probes file metadata while
preserving any deliberate manual override.

Footage tagged with unsupported primaries (for example, DCI-P3 or
Display-P3) does not silently become Rec.2020; such footage requires
external conversion to a supported profile for reference-accurate colour.
Untyped/unrecognised footage defaults to Rec.709.

### 3. Export SDR or HDR

In the **Export Video** dialog, set **Output colour and bit depth**:

| Output | Bit depth / encoder | Signalling |
|---|---|---|
| Rec.709 SDR | 8-bit H.264 or HEVC MP4 | BT.709 primaries/transfer/matrix |
| Rec.2020 HDR10 / PQ | 10-bit HEVC MP4 | BT.2020, SMPTE ST 2084, BT.2020 non-constant luminance |
| Rec.2020 HLG | 10-bit HEVC MP4 | BT.2020, ARIB STD-B67, BT.2020 non-constant luminance |

HDR output requires an FFmpeg encoder that accepts `yuv420p10le`;
Automatic mode tests hardware encoders and falls back to `libx265`
if available. Selecting HDR automatically switches to HEVC.
`libx265` PQ output includes declared MaxCLL/MaxFALL via its HDR
parameters. These are **user-declared values**, not measured source
peaks or manufactured ST 2086 mastering-display data. Hardware
encoders receive the output colour tags, but support for additional
HDR metadata varies by driver. Verify the exported file's metadata
on the intended playback device.

If an SDR working sequence is exported as HDR, the final conversion
**does not recreate lost highlight detail**. To retain HDR range,
select an HDR working space before grading/compositing.

### Important precision and performance limitations

The 10-bit HDR path retains high precision for clean source images,
Rec.2020 conversions and basic overlays. Some older grading presets,
legacy `eq` filters, certain masks, keyers, imported LUTs and stacked
effects use FFmpeg filter formats which may internally **downconvert
to 8-bit even though the final HEVC frame is 10-bit**. Do not assume
a full floating-point HDR processing pipeline for every effect.
Inspect heavily graded output and scope values against a reference
HDR monitor. Full high-bit-depth grading and true HDR scopes remain
future work.

When previewing tagged HDR footage, CrypticVideo bypasses ordinary
editing proxies unless their colour fidelity is known; existing
low-resolution proxies may not preserve PQ/HLG and would otherwise
misrepresent colours. High-resolution HDR decoding/tonemapping can
cost more CPU/GPU time. CUDA layer compositing is disabled for HDR
working spaces to avoid silently falling back to its 8-bit pipeline.
The HDR path requires an FFmpeg build with `zscale` and `tonemap`.

### Manual verification checklist (no CI)

1. Import tagged Rec.709, 10-bit Rec.2020 PQ and HLG clips. In Colour,
   verify detected profiles, bit depth and colour range; save/reopen
   a v16 project and re-read tags in an older v15 project.
2. Change the working space from SDR to PQ and HLG. Put SDR footage
   and HDR footage on overlapping tracks. Confirm layering, fades,
   title opacity and nested sequences show up in the SDR monitor
   without a second tone map or incorrectly reinterpreted black levels.
3. Scrub, play, render-preview-cache and export the same frames from
   an HDR sequence. Compare the Rec.709 SDR monitor/export and
   verify proxy substitution does not reinterpret a PQ file as SDR.
4. Export an ungraded short PQ and HLG sequence in 10-bit HEVC. Verify
   with ffprobe that `pix_fmt=yuv420p10le`,
   `color_primaries=bt2020`, `color_space=bt2020nc` and
   `color_transfer=smpte2084` or `arib-std-b67` as selected.
5. Export the same HDR working timeline to Rec.709 8-bit and compare
   against the monitor with Hable, Reinhard and Mobius tone mapping.
   Verify output metadata is BT.709 and preview exports are not washed
   out or clipped after re-compositing.
6. Test source-colour manual overrides on mislabeled footage and a
   source with unknown/P3 tags. Check that relinking preserves the
   override but re-probes file metadata.
7. Try 10-bit HEVC in Automatic, Software-only, GPU-only and Manual
   encoder modes. Ensure incompatible H.264 encoders are rejected,
   a failed hardware probe can fall back and an existing export is
   never overwritten by a failed attempt.
8. Test chroma key, LUTs, stacked effects, opacity, HDR/SDR mixed
   colour grades and motion effects. Note any internally reduced
   bit depth; reference-grade test footage should be inspected using
   proper HDR monitoring software.
9. Test FFmpeg 9 with both the app-distributed FFmpeg package and
   a system FFmpeg build. Check for `zscale`/`tonemap` availability
   and validate colour-tag syntax on the exact encoder chosen.

### Source-level verification performed

FFmpeg filter smoke tests on synthetic footage validated Rec.709→PQ
10-bit compositing, PQ/HLG→Rec.709 tone mapping and 10-bit
`libx265` with BT.2020/PQ tags (verified by ffprobe). A local .NET
8 / Avalonia Windows build was not available for end-to-end testing.
This change does **not** add CI or build checks.

## Playback reliability and seek responsiveness

- Still-frame scrubbing is debounced for 55 ms and only one FFmpeg still-render
  process is permitted at a time. Superseded requests are cancelled before
  they acquire the decoder slot, preventing rapid dragging from spawning
  multiple competing compositor processes. The first frame of an active burst
  still appears progressively; neighbouring frames populate the existing LRU.
- During continuous playback the viewer footer reports the active render
  backend, cumulative frames dropped relative to the audio-device clock, the
  drop percentage and maximum observed lateness in the last reporting interval.
  Samples update approximately once per second and reset for each playback
  generation. This distinguishes a slow compositor from a frozen UI without
  changing timeline or export frame cadence.
- Realtime FFmpeg frame reads have a 12-second inactivity watchdog. A stalled
  GPU compositor is torn down and retried via the existing CPU fallback;
  an unrecoverable software stall is reported rather than silently hanging.
- As before, a late video frame is discarded rather than delaying WaveOut;
  audio remains the presentation clock. GPU and cached-preview fallbacks are
  unchanged, and exports still use full-resolution original media.

Manual Windows checks: rapidly drag the playhead across a dense multi-layer
sequence and confirm stale frames never replace the current position; step
through nearby frames and verify cached replay; compare playback with GPU Auto
and Off, force an unsupported GPU path, and observe drop diagnostics on a
heavy sequence. Pause/play should reset the counters. Verify mixed audio
stays synchronized through 60-second decoder windows and multicam cuts.

## Export & Delivery workspace (background render queue)

Open **Deliver** in the top toolbar, choose **File → Export Video**, or
press **Ctrl+E**. Delivery opens as a separate modeless workspace, so editing
and sequence switching remain available while renders run. Closing/hiding the
workspace does not cancel its active queue; reopening it restores the queue.
Closing CrypticVideo cancels outstanding exports.

- Select an existing 720p, 1080p, 4K, vertical, or square delivery preset,
  or adjust resolution, codec and video/audio bitrate and save a reusable
  custom preset. User presets live under LocalAppData and are validated when
  loaded. Select acceleration policy (automatic GPU-to-software fallback, GPU only, or CPU
  only) and SDR/HDR output colour. Each click of **Add current sequence…**
  captures an immutable snapshot of the *currently active* timeline, including
  nested edits, effects, track audio, colour management and all export settings.
  Capture occurs before the destination picker so edits during file selection
  cannot change the queued job.
- Multiple queued deliveries are processed **serially**, not simultaneously,
  to avoid competing FFmpeg exports. Jobs can be reordered before they run,
  cancelled, removed, or retried on failure. Each job displays its encoder,
  status, destination, progress and errors. Completed export metadata is kept
  in a local recent-history file under LocalAppData.
- Existing delivery safeguards are inherited from the same transactional
  MP4 render engine used by the former Export dialog. Queue admission validates
  settings, blocks overwrite of source media (including nested sources), checks
  reachable source files, and rejects concurrent jobs writing to the same
  destination. FFmpeg renders to a temporary file and publishes successful
  output atomically, leaving a pre-existing output intact on failure/cancel.
- **Advanced single export…** retains the prior modal export dialog's manual
  encoder selection, custom bitrate and quality controls. It is not a queued
  job; for background batch delivery use the preset queue.
- The queue runs only while the application is open; pending jobs are not
  automatically resumed after a restart. Recent completion history and custom
  presets are persisted, not source snapshots. Pause/resume of an individual
  running FFmpeg process, multi-pass encoding, MOV/ProRes/DNxHR outputs,
  and output-frame-rate conversion are not yet offered by this workspace.
  FFmpeg capabilities and the currently supported MP4 codecs still apply.

### Manual Windows validation

1. Queue two presets for the same sequence with different filenames. Let the
   first run while trimming/editing or switching sequences; both outputs must
   match their capture-time snapshots, with no active-project interruption.
2. Queue an HDR PQ job; verify HEVC/10-bit output and source media protection.
3. Reorder two waiting jobs, cancel a pending job, then cancel an active render.
   Verify neither cancellation replaces an existing destination. Retry a
   deliberately failed job after correcting its source or output environment.
4. Hide Delivery while an export is active, reopen with Ctrl+E and verify its
   progress has continued. Close the editor while exporting and verify safe
   cancellation/cleanup.
5. Queue with a missing source, duplicate destination or unsupported GPU-only
   codec and confirm a helpful error; in automatic mode test encoder fallback.
6. Export from Advanced single export to verify the original custom encoding
   dialog still functions, and reopen Delivery to inspect recent history.

No CI/build checks are required or added.

## Customisable Editing Workspace

The editor now offers user-wide, non-destructive workspace customisation. These
settings are local to the Windows account and do **not** alter source media,
sequence contents, exports or the `.crypticvideo` project format.

### Keyboard shortcuts

Open **Options → Keyboard shortcuts…** to edit the main editing commands:
save/open, undo/redo, split, ripple delete, clip copy/paste, link/unlink,
snapping, marker, selection/ripple/roll/slip/slide tools, J/K/L playback,
frame stepping, edit-point/marker navigation, and delivery. Enter combinations
such as `Ctrl+K`, `Shift+Delete` or `PageUp`, save, or restore defaults.
Conflicting and invalid bindings are rejected before saving. Inputs keep
normal typing behaviour: editing commands do not hijack keys in TextBoxes,
ComboBoxes or Sliders (save, open, new, and delivery remain global).
Settings live under `%LOCALAPPDATA%\\CrypticVideo\\keyboard-shortcuts.json`.
Existing defaults are retained on a first run or when the saved map is invalid.

Menu labels no longer promise fixed shortcut combinations that may have been
remapped; use the keyboard editor to inspect your current assignments.

### Saved layouts and timeline sizes

- Use **Layouts…** in the top bar (or **Options → Workspace layouts…**) to
  save named snapshots of active workspace (Editing, Effects, Color or Audio),
  dock swap, left/right dock widths, timeline height and lane height. Restore,
  replace or delete up to 20 layouts. The **Standard layout** action returns
  to the default Editing arrangement. Saved layouts live under
  `%LOCALAPPDATA%\\CrypticVideo\\workspace-layouts.json`.
- The **Track size** selector offers compact (60px), normal (64px),
  large (88px) and extra-large (112px) lanes. Right-click a timeline track
  or clip to increase, decrease, or reset the height. Track size is a view
  preference, not an edit to clip durations or track ordering.
- Right-click a clip for copy, delete, split, ripple delete and link/unlink;
  right-click a track header for track management, or empty timeline for paste,
  marker and select all. The existing commands enforce locked-track and linked
  editing rules, and remain undoable using the standard timeline history.
  This menu does not introduce a separate editing implementation.
- Layout presets restore docked arrangements. Floating panels are docked
  when applying a preset; individual floating-window positions are not stored.
  Existing per-project dock dimensions continue to load normally until a user
  explicitly applies a named layout.

### Manual Windows review

1. Rebind Split to `Ctrl+Shift+K`, check that split follows the new shortcut
   and Ctrl+K no longer splits, then restore defaults. Attempt duplicate and
   modifier-only shortcuts; neither should save.
2. Focus a numeric field and press an unmodified editing-tool shortcut; it
   should not switch tools while editing text. Save/open and Ctrl+E remain
   available. Check J/K/L, undo/redo and marker navigation.
3. Resize docks, open Audio, choose large tracks and resize the timeline.
   Save a named layout, rearrange the editor and apply it: all saved dimensions
   and workspace state should restore. Reopen the application to verify named
   presets persisted.
4. Switch projects after applying a layout; ordinary project opening must
   continue to restore its own dock dimensions. Apply the named layout again.
5. Right-click locked, linked and ordinary clips and verify editing actions
   use the same protections and undo history as toolbar actions. Check
   right-click track headers and empty timeline areas.
6. With many video/audio tracks, change all four track heights. Verify clip
   mouse hit testing, trim handles, drag/drop, waveform alignment, locking,
   snapping, and vertical scrolling work at every size.

No CI or build workflows have been added; Windows/Avalonia compilation and
manual UI regression checks should be performed locally.

## CrypticVideo application icon

The neon C/V logo is installed as `Assets/CrypticVideo.ico` with embedded
16, 24, 32 and 48 px icon images. `CrypticVideo.csproj` declares it as the
Windows `ApplicationIcon`, which embeds it in the compiled executable, and
as an Avalonia resource. `MainWindow.axaml` sets `Window.Icon` using the
corresponding `avares://` URI, so the taskbar and main-window title bar use
the same artwork.

Windows Explorer/taskbar can cache application icons. After rebuilding, close
any running CrypticVideo process, unpin/re-pin any old shortcut if necessary,
and launch the newly built EXE to see the icon. No FFmpeg functionality or
project files are affected.

## Advanced Titles & Motion Graphics

Title clips now support non-destructive **advanced typography** and graphic
shape layers, using the same Skia-to-transparent-PNG pipeline as existing
editable titles. Every clip remains a standard editable timeline item: nested
sequences, GPU/software preview, FFmpeg export, undo/redo, copy/paste,
opacity, fades, effects and animation keyframes still use the existing engine.

- **Typography:** choose regular/bold and italic, center/left/right paragraph
  alignment and adjustable letter spacing (-5 to 30 pixels at 1080p), alongside
  the existing font family, size, colours, stroke, shadow and lower-third panel.
- **Shape layers:** add up to 24 rectangles, ellipses and lines per title,
  edit canvas X/Y, dimensions, rotation, corner roundness, stroke width, fill
  and stroke colour (ARGB hex), reorder shapes, or remove them. Shape order
  affects rendering order; graphics paint behind the title text. Positions
  use the same 1920x1080 coordinate canvas as typography. No external image
  file is needed: shape data is stored inside the TitleGraphic project record.
- **Reusable designs:** one-click Neon, Minimal, Broadcast and Callout designs;
  save up to 30 named user title styles and reapply them to another title.
  Applying a style preserves the selected clip's words. Styles are stored in
  `%LOCALAPPDATA%\\CrypticVideo\\title-styles.json`; clip content remains
  saved in the normal project document.
- **Motion presets:** the existing Fade, Slide up and Pop presets are joined by
  Fly left, Fly right, Drift and Spin. Presets create/edit native timeline
  transform keyframes (typically with ease-out) and video fades, so they render
  identically in preview and export. The existing curve/keyframe editor can
  fine-tune timing and values afterwards.
- **Shared transform:** all shapes and typography in a title clip are rasterised
  together and **move as a group** under that clip's transform keyframes.
  Independent per-shape motion paths and character-by-character animated text
  are not implemented. These extensions do not alter existing titles unless
  the user edits them; missing properties on older files use existing defaults.
- Title raster-cache keys use a bumped schema version, preventing stale
  pre-upgrade previews from being reused.

### Manual Windows checks

1. Create a normal and a lower-third title; test italics, alignment and
   letter spacing with multiline text, outlines and shadows. Verify text stays
   within the canvas and existing title appearance remains unchanged by default.
2. Add rectangles, ellipses and lines; modify fill, opacity via #AARRGGBB,
   stroke width, position, rotation and order. Undo, redo, copy, paste, split,
   save/open the project, and confirm all shapes and properties persist.
3. Apply each built-in design and each entrance preset; inspect the existing
   keyframe curve editor and adjust the animation. Preview, scrub and export
   the title over ordinary footage, including nested sequences.
4. Save, apply and delete a custom style; restart CrypticVideo to confirm
   local styles persist and applying a style does not replace a title's words.
5. Open a project created before this update and check its original title
   rendering and project-file compatibility.

No CI or automated build checks are introduced.

## Subtitles, captions & optional offline transcription

Choose **Captions** in the workspace toolbar. A modeless caption editor opens
alongside the normal timeline. Captions are backed by ordinary editable title
clips on the topmost video track, automatically named **CC • Captions**. They
share the existing title rendering pipeline, so they appear in the monitor,
nested sequences, and the normal MP4 export as **burned-in** text. Their timing,
text, style and the caption track are saved inside the existing
`.crypticvideo` project and participate in the normal timeline undo/redo.

- **SRT import/export:** import standard SubRip `.srt` files with
  `HH:MM:SS,mmm --> HH:MM:SS,mmm` timings, multiline captions and optional
  cue numbers. The importer accepts period or comma milliseconds. Imported
  captions are frame-aligned. **Export SRT** writes an external UTF-8 sidecar
  for the active sequence (sorted by timeline position), independently of the
  burned-in MP4 subtitles. Re-importing appends rather than overwrites cues.
- **Caption editor:** select a caption row to change the text, start/end times,
  or choose Classic, High Contrast or Neon styling. Add a 2.5-second caption
  at the current playhead, delete the selected caption, or preview it in the
  normal editor. Caption clips can also be trimmed, repositioned, copied and
  keyframed using the existing timeline/title inspector.
- **Local speech recognition:** first select an ordinary audio or video clip
  on the timeline. Press **Transcribe selected clip…** and choose an installed
  [whisper.cpp](https://github.com/ggml-org/whisper.cpp) `whisper-cli.exe`
  executable and an appropriate locally downloaded GGML `.bin` model.
  CrypticVideo extracts exactly the clip's source audio as 16 kHz mono WAV
  with the bundled FFmpeg, invokes whisper.cpp with `-osrt -of` and adds
  the recognised subtitles at that clip's timeline start. This supplies
  initial automatic cue timing, which you can refine in the editor.
  Progress and cancellation are available; transcription runs offline and
  temporary WAV/transcript files are removed afterward. No external cloud
  service, Whisper binary, or speech model is bundled.
- The source clip must have audio and must not be a retimed or nested clip.
  Audio is transcribed from its original source track, not the final mixed
  timeline (master effects, ducking and combined dialogue are not analysed).
  Select a source clip and transcribe it separately if needed.
- **Capacity:** this release conservatively supports up to 180 caption cues
  per sequence and checks against the engine's existing 256-FFmpeg-input
  ceiling before import. For longer captioned productions, split sections
  into nested sequences. Captions are baked into video; the MP4 exporter does
  not yet mux separate toggleable subtitle streams. Multi-language switching
  and word-by-word karaoke captions are not included.
- A caption is a title whose layout is **Captions**. Editing its layout away
  from Captions in the standard title inspector makes it a normal title,
  so it no longer appears in SRT export. Audio tracks and existing title
  clips are otherwise unaffected.

### Manual Windows checks

1. Import a short SRT with multiline captions, milliseconds, blank lines and
   optional cue numbers. Edit a cue, preview it over footage, then export SRT
   and compare its timestamps. Repeat with a period-decimal timecode.
2. Add/remove a caption and undo/redo; trim the caption clip, move it,
   change styles, and save/reopen the project. Verify the CC track and all
   captions persist and the caption editor updates when switching sequences.
3. Export an MP4 with and without captions on the visible track. Check the
   monitor, render output and captions inside a nested sequence.
4. Select a short dialogue clip, choose a working whisper.cpp CLI and GGML
   model, run transcription and edit the generated timings. Cancel a longer
   transcription and confirm no partial caption import or temp file remains.
5. Check invalid SRT input, missing CLI/model files, locked caption tracks,
   very large imports, no-audio clips and user-cancelled file pickers. Existing
   edits and files must remain intact on failure.

No CI or automated build checks have been added. Windows compilation and
end-to-end transcription playback/export tests remain for local validation.

## Advanced Timeline Workflow: Source/Record, insert, overwrite and navigation

Open **Workflow → Source / Record monitor…** (or the timeline **Source**
button). This is a modeless source viewer independent from the main record
monitor, and uses a cancellable FFmpeg still-frame decoder to preview any
imported video source without changing the timeline playback position.

### Source and three-point editing

- Select source media and a target video or audio track. Scrub the source
  viewer and set source In/Out; use the record timeline playhead for record
  In/Out. The four fields accept seconds or `hh:mm:ss.fff`.
- **Exactly three endpoints must be set:** clear the unused fourth field.
  CrypticVideo derives the missing endpoint from the marked source/record
  duration, rounds times to sequence frames and validates source bounds.
- **Insert (ripple)** splits crossing clips and shifts downstream footage
  across all tracks, including downstream markers, while placing the selected
  source on its target lane. **Overwrite** replaces only the selected target
  video/audio lanes in the chosen record time interval, leaving other tracks
  undisturbed. Linked source audio is inserted onto the corresponding audio
  track when available. Existing track locks are respected before mutation.
- The source editor keeps the source and record clocks independent; clicking
  the source preview does not move the main sequence playhead. It updates
  available source/target tracks after loading a project or changing sequence.

### Gap tools and precise trims

- **Workflow → Previous/Next empty gap** navigates to a genuinely empty time
  interval across all timeline tracks, including hidden tracks. **Close gap
  at playhead** removes a selected gap and pulls downstream clips and markers
  earlier. **Close all timeline gaps** does this in one undoable edit.
  Global gap closing requires every track unlocked to prevent modifying
  protected material.
- **Edit → Precise trim…** or the timeline **Trim…** button opens a numeric
  start/end editor for the selected clip. It adjusts linked A/V together,
  rebases source times and keyframes, clamps transitions and validates source
  bounds. Speed-remapped clips use the existing visual advanced trim tools,
  which preserve their time-remapping curves.
- When dragging a clip's trim edge, a new high-contrast tooltip displays
  its frame-aligned sequence edge, clip duration and current source timestamp.

### Insert/overwrite paste and timeline navigation

- **Edit → Paste insert (ripple)** inserts copied clip groups, splitting
  boundary-crossing clips and shifting all downstream media/markers.
- **Edit → Paste overwrite** replaces only occupied time spans of copied
  clips on their destination tracks; unoccupied gaps between staggered
  clipboard clips are preserved. Both operations retain copied media links,
  effects, masks, nested references and keyframes, and generate new clip
  and link-group identities. Copying from incompatible or missing sources,
  writing to locked tracks or introducing nested-sequence cycles is rejected.
- **Workflow → Zoom to fit** scales the whole active sequence into the
  visible timeline (subject to the existing minimum/maximum zoom bounds).
  **Zoom to selected clips** frames the selected clip span. Next/previous
  gaps complement existing marker/edit-point navigation.
- All operations are recorded through the editor's normal timeline undo/redo
  history, without project schema changes or new FFmpeg dependencies.

New configurable shortcut defaults (under **Options → Keyboard shortcuts**):
`Ctrl+Alt+I` Source/Record, `Ctrl+Shift+I` paste insert,
`Ctrl+Alt+P` paste overwrite, `Ctrl+Alt+T` precise trim,
`Ctrl+Shift+G` next gap, `Ctrl+Alt+G` previous gap,
`Ctrl+Alt+R` close gap, `Ctrl+Shift+F` zoom to fit,
`Ctrl+Alt+F` zoom to selection. Existing custom shortcut files receive
defaults for these new commands without losing earlier overrides.

### Manual Windows regression checklist

1. Open Source/Record on a video with audio. Scrub, mark source In/Out
   and record In with record Out blank; insert at a populated cut. Verify
   all downstream tracks/markers move by exactly the inserted duration,
   split source/keyframes are preserved and inserted source A/V remains linked.
2. Repeat with source In, record In/Out set and source Out blank. Verify
   third-point duration derivation; negative source range, source end past
   duration, fewer than three marks, and locked tracks must be rejected.
3. Overwrite a sequence with existing layered video and audio, including
   a clip crossing both edit boundaries. Verify only target lanes are
   overwritten, with preserved portions and unaffected unrelated tracks.
4. Copy three staggered clips, test paste insert and overwrite, then
   undo/redo each. Verify staggered spaces, copied keyframes and link
   groups, markers and track locks. Test nested references and multicam.
5. Create gaps on several tracks; step between gaps, remove one and then
   all. Hidden clips must prevent treating occupied time as a gap.
   Confirm marker movement and a single undo step for remove-all.
6. Trim a linked clip numerically with millisecond timecodes and by
   dragging its edge. Confirm precise source timestamp tooltip, keyframes,
   preview and render output. Test invalid source bounds, locked tracks
   and a remapped clip.
7. Zoom-to-fit and zoom-to-selection on short and long sequences; verify
   horizontal scroll position, keyboard mapping and project save/open.
8. Rapidly scrub the modeless source preview, switch sources, change
   sequences, close the viewer, and quit while decoding. Confirm stale
   source frames do not overwrite the selected source.

No CI or build checks are added. Windows compilation and playback/edit
regression checks should be performed locally before merging.

## Playback Engine 2.0 — adaptive preview and bounded decoding

The main viewer now has a **Preview: Auto / Full / Fast** selector next to the
existing GPU and proxy controls. This is a preview-only preference stored in
`%LOCALAPPDATA%\\CrypticVideo\\preview-engine2.json`. It never changes
delivery resolution, project media or exported pixel formats.

- **Adaptive resolution.** Full composites directly at the established
  960×540 viewer size; Fast composites at 640×360 and scales its result
  once to 960×540 packed BGRA. Auto uses full for simple timelines but
  reduces render workload for multi-layer/effect-heavy sections, elevated
  memory pressure, or repeated dropped-frame intervals. Slow-window
  hysteresis avoids flipping quality on every isolated late frame.
  Frame size, UI bitmap stride, frame rate, audio clock and caching keys
  are unchanged. Already rendered full-quality FFV1 cache tiles remain
  preferred, even when live preview is in Fast mode.
- **Long-lived video decoders.** Simple uninterrupted video sources
  extend their FFmpeg decoder windows from 60 to 120 seconds. More
  complicated compositions still use shorter graph windows to limit the
  number of concurrent source decoders. Audio stays on the existing
  independently buffered, uninterrupted output-device clock; multicam
  angle switches retain the current video-only replacement behavior.
- **Progressive scrub prefetching.** Each uncached seek launches a decoder
  session that progressively fills a bounded 10–28-frame forward window
  (depending on complexity, mode and memory pressure). Frame stepping or
  scrubbing within that active range reuses the *same running process*
  instead of starting one FFmpeg graph per frame. Cached seeks still take
  priority; the first decoded frame appears before the rest have decoded.
  Superseded seeks cancel the prior decoder and cannot overwrite a newer
  timeline revision.
- **Memory budgets.** Realtime raw BGRA video uses a bounded channel sized
  to approximately 18 frames normally or eight under high system memory
  pressure. The compositor still LRU tracks its frame count and estimated
  bytes and contracts from 36 to 12 frames under pressure; it never retains
  pooled playback buffers without copying. The FFV1 disk cache retains its
  existing independent size limit and atomic writes.
- **GPU paths.** Auto continues to attempt CUDA compositing for eligible
  stacked videos or D3D11VA decode where supported, with failure
  remembered and software fallback preserved. Preview adaptation happens
  *before* the final CPU-readable BGRA conversion, so the expensive
  effect/compositing graph can work on fewer pixels. The view now reports
  the backend, preview mode, dropped-frame count, worst lateness and still
  cache memory. It does **not** claim GPU zero-copy presentation: Avalonia
  still consumes a CPU BGRA bitmap, and FFmpeg must download GPU output.
- **Quality policy.** Switching the preview mode during playback stops and
  restarts the video/audio preview at the current position, allowing
  the selected quality to take effect without keeping an old decoder
  process alive. Custom export or HDR profiles are unaffected.

### Scope and constraints

This release reuses FFmpeg 9's `-/filter_complex` script invocation and the
existing render graphs, stereo audio sync, preview cache, hardware fallback
and colour-management pipeline. It does not introduce a new native decoder,
hardware texture sharing or true zero-copy GPU-to-Avalonia rendering. The
persistent decoder reuse applies **within** live playback windows and
nearby seek-prefetch sessions; seeking to an unrelated point deliberately
restarts a process for correctness. Video frames retain the same 960×540
output buffer shape even when internal compositing uses a lower resolution.

### Manual Windows playback regression

1. Play a simple 4K source for more than two minutes and verify smooth
   decoder-window handoff and uninterrupted audio without timing drift.
2. Build a four-layer timeline with colour/effects and compare Auto, Full
   and Fast. The viewer must remain 960×540; Fast should reduce
   compositing workload with a softer image, not alter export quality.
3. Seek and frame-step repeatedly within one second of video: verify
   progressive frames, fewer decoder restarts and no old frame presented
   after a rapid distant seek.
4. Scrub at clip boundaries, through transitions, nested sequences,
   GPU-eligible multi-layer effects and black gaps. Confirm correct
   frame ordering and no missing/duplicated sound.
5. Turn CUDA/D3D11 acceleration on and off. Test an unsupported driver
   to verify the existing software fallback and absence of retry loops.
6. Run with low available RAM and a large project. Confirm preview
   continues with smaller cache/queue limits and no unbounded BGRA growth.
7. Revisit existing FFV1-cached tiles, colour scopes, the mask editor
   and HDR preview. Cached and uncached outputs must remain aligned.
8. Deliver a full-resolution MP4 while using Fast live preview and
   verify that the delivered format, frame size and colour metadata
   match export settings rather than preview quality.

No CI or build workflows are added. Windows compilation and real-device
playback tests were not executed here and should be performed locally.

## Professional Export Formats — MOV masters, PNG sequences and selectable captions

Open the modeless **Delivery** workspace. In addition to the existing MP4
H.264/HEVC presets, the **Delivery format** selector now supports:

| Format | FFmpeg encoder | Profiles | Audio | Destination |
| --- | --- | --- | --- | --- |
| MP4 H.264 / HEVC | Existing GPU/software encoders | Existing SDR/HEVC HDR profiles | AAC stereo | `.mp4` |
| ProRes MOV | `prores_ks` | ProRes 422, 422 HQ, 4444 | 24-bit PCM stereo | `.mov` |
| DNxHR MOV | `dnxhd` | DNxHR SQ, HQ, HQX | 24-bit PCM stereo | `.mov` |
| PNG frame sequence | `png` | RGB 8-bit | No audio | New `*_frames/` directory containing `frame_000001.png` onward |

The renderer discovers the required software encoder from your installed
FFmpeg 9 binary before starting a job, and fails clearly when that encoder
is absent. The editor's existing FFmpeg video/audio compositor, colour
controls, clip effects and keyframes remain the single rendering path.
There are no new FFmpeg API assumptions such as `filter_complex_script`:
all jobs use the existing FFmpeg 9-compatible `-/filter_complex` script
option.

**Master quality and bit depth:** ProRes 422/HQ uses 10-bit 4:2:2; ProRes
4444 uses 10-bit 4:4:4 with an opaque alpha plane. DNxHR SQ/HQ use
8-bit 4:2:2 and HQX uses 10-bit 4:2:2. Professional formats convert
directly to the encoder's chroma/pixel layout rather than first
downsampling the finished composite to YUV 4:2:0. The current SDR
compositor still uses 8-bit RGBA for several internal processing stages;
10-bit encoding **does not restore** precision or highlight detail
already lost in those stages. This is a delivery-format improvement,
not a new fully 10-bit linear-light processing pipeline. The existing
HDR10/HLG HEVC export paths remain available in MP4 only.

**Two-pass encoding:** In MP4 mode, enable **Two-pass x264** for
rate-controlled H.264 encoding. It runs a video-only analysis pass then
a final video/audio pass, reports progress across both passes and
removes pass logs afterward. Two-pass is deliberately software-only
and unavailable for HEVC, hardware-only modes, ProRes, DNxHR and PNG.

**Selectable subtitles:** Choose an SRT subtitle file using **Choose
SRT…** (or paste its path) for MP4/MOV. The renderer adds one selectable
`mov_text` subtitle stream to the container, alongside the encoded
video and audio. For subtitles created inside CrypticVideo, first export
the active sequence's captions as SRT from the **Captions** workspace,
then select that SRT for delivery. Queuing a job snapshots the SRT
contents, so subsequent edits to the original SRT cannot change an
already queued export. **Important:** Caption title clips visible in
the editor are still burned into the image. Hide the CC caption video
track before capturing an export if you want *only* selectable, non-burned
subtitles. PNG frame sequences cannot embed audio or subtitles.

**Export safety:** MOV/MP4 outputs are encoded to a unique temporary
file in the destination directory and only published when the process
exits successfully. PNG sequences are encoded into a private staging
directory and atomically renamed into a **new** `*_frames` directory.
The renderer never overwrites an existing frame-sequence directory,
and canceled/failed jobs clean up their temporary output, subtitle
snapshots, filter scripts and optional two-pass log files. Existing
delivery presets load as MP4; named custom presets also remember the
new delivery format, master quality and two-pass settings. The advanced
single-export dialog continues to offer its original MP4 options;
professional formats are in the background Delivery queue.

### Manual Windows regression checklist

1. Select ProRes 422 HQ and render a 1080p clip with linked audio;
   inspect the MOV with `ffprobe -show_streams` for `prores`,
   `yuv422p10le`, Rec.709 tags and 24-bit PCM stereo. Repeat with
   ProRes 4444 and confirm the 4:4:4 pixel format.
2. Render DNxHR HQ and HQX at 1920×1080 or UHD and verify codec
   profile and 8/10-bit pixel formats. Invalid DNxHR dimensions
   should be rejected before rendering.
3. Render a short PNG sequence. Verify consecutive numbered frames,
   expected dimensions and no audio. Cancel another sequence halfway
   and confirm no partial final output folder remains. Attempt to reuse
   an existing frame-sequence folder; the job must fail safely.
4. Compare single-pass H.264 with two-pass x264 at identical bitrate
   settings. Confirm progress shows pass 1 then pass 2, audio is present
   only in the final MP4, and no pass-log/temp files remain.
5. Export an SRT from the Captions workspace, hide the caption video
   track and deliver MP4/MOV with the SRT embedded. Verify `mov_text`
   appears as a separate subtitle stream and the picture has no
   burned-in text. Check that a queue item retains the original SRT
   content after the source file is edited or moved.
6. Render HDR10 PQ and HLG MP4 using the pre-existing HEVC path,
   including master colour metadata. Check ProRes/DNxHR SDR validation,
   GPU-only mode restrictions and missing encoders.
7. Queue multiple different formats, retry a deliberately failed job,
   cancel an active one, save/load named presets and verify existing
   completed destination files remain unchanged after errors.
8. On a complex timeline, check transitions, titles, effects,
   nested sequences, audio automation and loudness settings in MOV
   and MP4 against the existing editor preview.

No CI or build workflows have been added. Compile and run the manual
format/encoder tests on Windows with your installed FFmpeg build.

## Stability & Recovery

CrypticVideo now includes an opt-in **Recovery Center**, a project integrity
audit and local diagnostic reports. It extends the existing atomic project
saves, 45-second dirty-project autosave and media-relink tools.

### Autosave versions and safe project saves

- Saves continue to write a complete project JSON document to a temporary
  sibling file, then atomically replace the target. Before a replacement,
  CrypticVideo validates the *previous* document and rotates up to three
  prior valid versions alongside it, named `<filename>.recovery1`,
  `.recovery2`, `.recovery3`. The same history applies to autosave
  sidecars. Validating the old document avoids promoting corrupt content
  into the recovery history.
- Backup rotation is best-effort: a failed recovery copy is logged but
  does not prevent the main atomic save. Existing backups are never
  deleted automatically when a project opens. Restoring a backup only
  changes the in-memory editor, not the original disk project.
- Saved projects continue to use `<project>.crypticvideo.autosave`, in the
  project directory; unsaved projects use
  `%LOCALAPPDATA%\\CrypticVideo\\Autosave\\Untitled.crypticvideo.autosave`.
  Keeping recovery files next to their source project preserves the
  relative media paths already used by project serialization.

### Crash-session restoration

- On startup, the editor creates a per-process session journal under
  `%LOCALAPPDATA%\\CrypticVideo\\Recovery`. Each autosave, project
  switch and successful save records the active project path. A normal
  shutdown removes the journal; an abnormal exit leaves it behind.
- On a later startup, journal records belonging to **no-longer-running**
  editor processes are offered for restoration. If more than one
  CrypticVideo instance is active, a live instance's journal is not
  treated as crashed. The recovery dialog offers **Restore**, **Later**,
  and **Dismiss**.
- The newest structurally valid autosave, backup or saved project is
  loaded as an editable recovery version. The project is marked dirty
  until explicitly saved; opening a recovery version does not silently
  overwrite the original project file. No automatic media deletion or
  relinking occurs during restoration.
- If a user opens a malformed or partially written project, the app
  searches known recovery copies, validates each using the existing
  project-file validator, and offers a valid alternate instead of
  replacing the current editing project with partially loaded data.
  When every copy fails, the existing editor state and disk files
  remain untouched.

### Integrity checking and offline assets

- **File → Validate Project…** audits imported media, zero-byte files,
  fingerprint size changes, missing media references, nested sequence
  references and cycles, duplicate identifiers, missing external 3D
  LUTs and invalid clip geometry across **all** sequences, including
  inactive ones. Warnings do not mutate or remove the project.
- Missing footage remains offline while preserving its clip timings,
  effects, keys and stable media IDs. The existing **Find missing** and
  **Relink** controls remain the supported replacement workflow.
- A missing optional `.cube` LUT is reported in the integrity audit
  and local diagnostics. While its source file is offline the LUT filter
  is skipped, allowing video preview and renders to proceed without
  tearing out the grade or overwriting its file reference. Because the
  missing LUT can change appearance, review/restore it before final
  export. Once the original LUT file is accessible again the stored
  grade reference takes effect.
- The audit checks project references, metadata and file existence;
  it is **not** a full video bitstream decode or a guarantee that every
  media container or effect will decode successfully.

### Local diagnostics

- The application logs project load/save/recovery failures, unhandled
  application exceptions, unobserved background task failures and
  offline LUT occurrences locally to
  `%LOCALAPPDATA%\\CrypticVideo\\Diagnostics\\editor.log`.
  Logs rotate at approximately 2 MB, retaining one preceding log.
- **File → Export Diagnostics…** writes a text report containing app/
  runtime/OS information, current project/autosave paths, the full
  current integrity audit and the local diagnostic log. It does not
  transmit data to a server. **Inspect the report before sharing it:**
  paths, exception messages and filenames may contain private data.
- **File → Recovery Center…** lists the available autosave and saved
  project generations for the current project. Select any version,
  validate it before restoring, and confirm what to do with unsaved edits.
  The selected document is opened in memory; disk files remain untouched.

### Manual Windows regression checklist

1. Edit an untitled project for at least 45 seconds, let autosave complete,
   then force-kill CrypticVideo. Restart and restore the untitled session;
   verify clips, effects and playhead, then save it as a named project.
2. Save a named project, modify and autosave again, force-kill the app.
   Restore the named session; confirm the original project on disk was
   not overwritten before choosing Save.
3. Save a project at least four times and inspect
   `.recovery1`–`.recovery3`. Corrupt the current project JSON,
   reopen it, and choose recovery. Ensure a valid saved backup opens
   and the corrupt original remains available for diagnosis.
4. Corrupt an autosave file, crash, and restart. Confirm older validated
   versions are considered and no partially loaded state replaces the
   existing editor. Test a recovery dialog's Later and Dismiss actions.
5. Open two simultaneous editor instances. Crash one while keeping the
   other running; restarting a third instance must not offer the
   still-running instance's journal as a crashed session.
6. Load a project with an offline video and missing `.cube` LUT.
   Check the audit, playable sections of preview, and that relinking
   media / restoring the LUT recovers the original project references.
7. Add clips to multiple sequences, nested sequences and multicam.
   Run Validate Project and verify the current and inactive sequences
   are included. Confirm no footage or effects are mutated by an audit.
8. Export a diagnostics report, verify log rotation and inspect sensitive
   local paths before sharing. Test a read-only backup directory:
   the main project save must still succeed if recovery-copy rotation
   cannot be completed.
9. Verify normal close, Save, Discard, Cancel and Save As paths still
   respect unsaved edits and do not leave false crash journals.
10. Simulate unavailable storage during autosave and verify errors are
    logged without interrupting editing or corrupting the last saved file.

No CI or build checks have been added; please compile and run the manual
recovery scenarios on Windows before merging.

## Project Consolidation & Archiving

Choose **File → Collect Project Files & Archive…** to create a portable copy of
the current project without changing or deleting the original project or
source media. This uses the normal project-file model and retains all
sequences, titles, effects, colour grades, audio settings, masks, multicam
groups, clip timing and keyframes.

The archive wizard offers six related features:

1. **Collect referenced media.** The tool gathers footage and audio
   referenced by *any* sequence (including inactive/nested sequences) or
   multicam angle/audio source. Unused library entries are removed from
   the **archived copy only**. Source files are copied with verified
   SHA-256 checksums; original source files are never moved or deleted.
2. **Trim unused footage.** Optional **Trim unused footage** plus
   **0–30-second handles** consolidates the used source range into one
   continuous FFV1 video / FLAC audio MKV per eligible source. This
   re-encodes the selected range at source precision rather than doing an
   approximate keyframe-only stream copy. Source In offsets on *all*
   associated clips are rebased to the trimmed copy. A shared source
   needed by multiple clips uses the union of its used sections (including
   unused regions between them); the operation does **not** separately
   segment or concatenate disconnected takes.
3. **Proxy management.** Choose **Exclude**, **Include ready**, or
   **Regenerate**. Existing compatible editor proxies are copied into
   the bundle when available; stale proxies for newly trimmed media
   aren't reused. Regenerate creates new low-bitrate editing proxies
   from the archived media. When a folder or extracted archive is
   opened, CrypticVideo imports packaged proxies into its normal
   fingerprinted background proxy cache and can use them for playback.
4. **Portable project paths.** Archived sources are stored under
   `Media/`, external colour LUTs under `LUTs/`, and optional proxies
   under `Proxies/`. The project copy is saved as
   `Project.crypticvideo` and all referenced media/LUT paths are
   relative to that project file. This makes the folder relocatable to
   another drive or machine.
5. **Project archive.** Output either a consolidated folder or a single
   **ZIP** package. ZIP recipients should extract the complete archive
   into one folder, then open `Project.crypticvideo`. A ZIP is not
   directly opened as a project file. Both forms are staged under an
   unpredictable temporary folder and only published after completion;
   the ZIP compression stream supports cancellation. Existing destination
   folders/files are never silently overwritten.
6. **Project validation and verification.** Before copying, the archive
   wizard checks the existing integrity report for structural errors,
   ensures all referenced original media and LUTs exist, checks available
   disk space where possible, and refuses incomplete sources. Copies
   are checked against originals by SHA-256; the archived project is
   reloaded and checked for valid references before publication. The
   bundle contains `archive-manifest.json` with individual file sizes,
   SHA-256 digests, warnings, and the names of font families used by
   title clips.

### Supported trim constraints

Trimming is intentionally conservative to avoid damaging edits. The
archive preserves **full original sources** for multicam groups,
time-remapped clips, stabilized footage, still images, HDR/wide-gamut
sources and non-8-bit or RGB sources. It only trims ordinary supported
8-bit SDR sources and only when meaningful unused footage exists.
If those criteria aren't met, the full original is copied and a warning
is recorded in the manifest. FFV1 is lossless but its file size may
exceed that of the original H.264/HEVC source; available-space estimates
are therefore indicative, not an upper bound. A failed or canceled
transcode removes the partial staged bundle.

### Fonts and third-party dependencies

Archive manifests list referenced title **font-family names**. They do
not include operating-system or third-party font binaries (which may
have separate licensing terms). Install properly licensed matching fonts
on the receiving system for identical title layouts. The archive also
does not package FFmpeg executables or editor plugins. No original
source directory or external media is ever deleted.

### Manual Windows verification

1. Archive a project with two sequences, a nested sequence, multicam
   and a large unused media library. Verify all referenced assets are
   present and unused library entries are absent from the **copy**.
2. Copy the consolidated folder to another drive, open
   `Project.crypticvideo`, and check all media, LUTs, grades, clips,
   titles, masks and keyframes. Use File → Validate Project to confirm
   the consolidated copy has no missing media or external LUTs.
3. Test optional trimmed footage with source handles and linked audio,
   including two timeline clips referencing different sections of the
   same source. Check timeline Source In offsets and preview/export.
   Repeat with stabilized footage, retimed clips, HDR video and multicam
   to verify those sources remain complete originals.
4. Archive with ready proxies, open the portable project and verify
   the cache imports matching proxies. Test regeneration and omission,
   including a stale original proxy after trimming.
5. Create and extract a ZIP archive. Inspect
   `archive-manifest.json` and verify its SHA-256 hashes against
   extracted files; open the project and check portable relative paths.
6. Cancel during a long media copy, FFV1 transcode, proxy generation
   and ZIP compression. Ensure no partial final package appears and
   no source media/project is modified.
7. Test missing media/LUTs, insufficient storage, write permission
   failures, duplicate destination names and corrupt project data.
   The operation should explain the failure and leave the original
   project and existing destination untouched.
8. Include a title using a custom font and verify the font-family
   dependency appears in the manifest without embedding font binaries.

No CI or automated build checks are added. Windows compilation,
FFmpeg performance and the above regression cases should be verified
locally before merging.

## AI-Assisted Editing (offline)

Open **Edit → AI-Assisted Editing…** after selecting an ordinary audio
or video clip on the timeline. The assisted-editing workspace provides
transcript-based editing, silence removal, scene detection and automatic
speech rough cuts. It works against the **selected source clip** and creates
a new, independently editable sequence; the original clips, track content,
project media and files are never destructively changed.

### Transcript-based editing

- **Import timed transcript (SRT)…** loads a standard SubRip transcript
  whose cue times are relative to the beginning of the selected **trimmed
  clip** (00:00:00 at the clip's Source In).
- **Transcribe locally (whisper.cpp)…** uses the existing optional offline
  whisper.cpp `whisper-cli.exe` and user-selected GGML model. FFmpeg extracts
  the clip's trimmed audio to 16 kHz mono for recognition. No cloud account,
  internet service or third-party upload is required.
- The workspace shows transcript phrases as timed, selectable ranges.
  Search for words and use **Keep transcript matches** to select matching
  passages; uncheck sections to remove them from the proposed edit.
- **Create rough-cut sequence from selected ranges** retains the chosen
  phrases in chronological order, joins overlapping or adjacent spans,
  and adds configurable handles to reduce word clipping.
- Transcription provides timed *cue-level* selections, not exact
  word-by-word editing. Recognition timestamps and text may contain errors;
  adjust cuts manually in the generated sequence if required.

### Silence removal and scene detection

- **Detect silence** uses FFmpeg's `silencedetect` filter on the selected
  source clip's audio (default –35 dB, at least 0.40 seconds). The inverse
  non-silent spans are presented as selections for review. Configure the
  threshold, duration and handles in the workspace. This is amplitude-based
  silence detection, **not** voice activity detection; loud background noise
  may be retained and quiet speech may be classified as silence.
- **Detect scenes** uses FFmpeg's scene-change score
  (`select=gt(scene,threshold),showinfo`) to divide selected video footage
  into separately selectable scenes (default threshold 0.35). The analysis
  produces candidate **hard cuts**, not semantic shot understanding.
- **Auto speech rough cut** immediately detects non-silent ranges and creates
  a new sequence with silence removed. It requires a source with audio and
  uses the same padding and clip-copying safeguards as the review workflow.

### Source-aware, non-destructive assembly

The new sequence is assembled using existing
`TimelineClip.CopyTrimmed` semantics. Clip and source timestamps are
frame-aligned, source mappings are retained, linked video/audio pairs
receive a fresh link group per edit segment, keyframes and clip masks
are cropped and rebased, and existing colour/effect settings are copied.
The new timeline inherits the source sequence's track definitions and
mix settings. The original remains available in the sequence selector;
further refinement uses the regular timeline trim, ripple, colour, effects
and audio tools.

The workspace rejects nested sequences, still images, source clips with
enabled speed/time remapping, offline media, and analyses longer than four
hours. It limits the review workspace to 500 ranges, so divide very long
recordings into smaller clips when necessary. Linked clips must have
matching source offsets and timing. If a source clip is edited, relinked,
or its active sequence changes during a long-running analysis, the stale
result cannot be applied to the wrong edit. Analysis processes can be
canceled and temporary whisper.cpp files are cleaned up.

### Manual Windows regression scenarios

1. Import an SRT for a trimmed speech clip. Search a keyword, choose
   selected cues, create a rough cut, and verify source time offsets,
   correct retained speech, frame-aligned joined clips and valid playback.
2. Transcribe with local whisper.cpp and GGML model; compare generated
   cues against actual speech. Cancel mid-transcription and confirm no
   partial edits are applied.
3. Run silence detection on speech with quiet pauses, background music
   and sustained silence. Compare settings (threshold/minimum/padding);
   verify kept regions and clip lengths. Generate an automatic speech
   rough cut and inspect for accidentally removed quiet words.
4. Detect scenes on footage with several hard cuts, dissolves and camera
   movement. Verify boundaries are source-relative and false positives
   can be unchecked before assembly.
5. Use a selected video clip with linked audio, transform keyframes,
   masks and effects. Create a rough cut, then verify A/V links and
   keyframe timings in the new sequence and that original clips are
   untouched.
6. Try stills, nested sequences, speed-remapped clips, missing media,
   a non-audio source for silence detection, and malformed SRT content.
   Unsupported actions must fail gracefully.
7. Start a long analysis, edit or relink its source, switch sequences,
   cancel the analysis, or close the editor. A stale detection must not
   create new clips or use the wrong source.
8. Save and reload the generated project; verify both the original and
   rough-cut sequence persist with their copied effects and link groups.
9. Export the new sequence to MP4 or a professional master and compare
   its audio/video segment alignment to preview.

This milestone reuses existing FFmpeg 9 lookup and optional offline
whisper.cpp. It adds **no remote AI dependency**, downloads, CI or build
checks. The source scan and Windows integration scenarios should be
tested locally before merging.
