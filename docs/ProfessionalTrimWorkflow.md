# Professional trim monitor and timeline workflow

Open Workflow > Professional trim monitor with a clip selected. Choose Ripple In/Out, Roll In/Out, Slip or Slide. The two/four source panels show boundary frames (not composited effects); use ±1 or ±5 frame buttons. Each operation uses the existing undo transaction. Loop plays the program around the cut in the main viewer and restarts after an edit. Missing/non-direct sources are labelled unavailable.

Track targeting and sync lock are configured in Workflow > Track targeting / sync lock. Track metadata follows stable track IDs, is saved by the existing track serializer and participates in undo. Targeting limits edit-point navigation, select-at-playhead and source/record destinations. Sync lock controls followers in ripple trims, range deletion, insert and paste-insert; explicitly edited lanes follow regardless. Mixed linked groups are refused rather than partly moved. Sequence-wide gap closing remains global.

Match Frame opens direct source media at the mapped source timestamp, including speed mapping; VFR and conform precision depend on FFmpeg timestamp seeking. Replace Edit preserves placement, duration, IDs and linked lanes; it preserves editorial attributes and independent linked media, retaining source-anchor offsets for genuine A/V partners. Changed source anchors invalidate stabilisation, mask tracking, sampled noise profiles and measured loudness gain. Resetting editorial attributes is optional and off by default. Nested, multicam, generated and retimed replacements are rejected. Linked sync badges report signed frame displacement for unretimed same-media A/V pairs only.

## Manual regression checklist
- Two adjoining video/audio pairs: roll both edges ±1 frame, check source handles, sequence duration and undo/redo.
- Slip/slide on three contiguous clips: inspect four boundary images, confirm slip keeps placement and slide keeps selected duration.
- Repeat with a locked linked partner and insufficient handles; verify no partial mutation.
- Disable sync lock on unrelated music track, ripple and insert; verify it stays fixed; mixed linked groups must reject.
- Disable target on top video track: navigation and Match Frame choose targeted tracks. Save/reopen, reorder tracks, switch sequences and undo track settings.
- Match frame at nonzero source In, 23.976 and 59.94 fps, reverse/ramped source; verify timestamp and decoded source against source monitor.
- Replace selected linked pair with compatible media and sufficient source handles; verify same start/duration/IDs, undo; incompatible media and short source reject.
- Loop a cut, trim while playing, stop/close while decoding; verify playback and decoder cancellation. Verify missing media and audio-only views do not show stale imagery.
- Windows/Avalonia visual layout and real FFmpeg playback require manual validation.

## P1 regression scenarios
- A sync-locked audio lane spans the ripple boundary and has a downstream clip: shorten only as far as the existing gap permits; do not create an overlap. Existing overlaps must not deepen. The bounds are computed using a sorted per-lane sweep, rather than pairwise checks.
- Marked ripple delete with targeted but sync-unlocked tracks: explicit lanes and linked partners follow; no targeted lanes or no affected clips means no marker edits or success.
- Insert/delete with linked clips that straddle different boundaries: reject before any mutation; aligned linked splits retain matching groups.
- Replace a graded, transformed clip with fades, keyframes, plugins and masks: preserve editorial attributes, disable source-specific stabilisation and clear tracking only when source/anchor changes. Preserve separate linked audio and relative source anchors.
- Match 60 fps source at 61/60 seconds on a 25 fps sequence: the exact source In survives three-point resolution; only record times and duration are sequence-frame aligned. When both source marks are provided, use whole sequence frames inside the marked interval.
- Replace/trim exception during application: restore snapshot and selection before publishing a new history entry. Loop decoder failure or interruption stops the loop; normal end can restart.
- Trim a caption with word timing: crop/rebase words and verify project validation. Verify source monitor hides stale pixels while loading, including null decode and audio-only cases.
- Verify linked offset indicators on a large timeline; compute offsets once per redraw.

## P2 workflow and performance
- Timeline headers now provide M (mute), S (solo), L/X (lock), T (target), and SY (sync lock). T/SY are undoable and refresh source destinations without resetting source/record marks; history restoration refreshes the same picker.
- Keyboard Shortcuts includes Open professional trim monitor (Ctrl+Alt+Shift+M), ±1 frame (Ctrl+Left/Right), ±5 frames (Ctrl+Shift+Left/Right), six trim modes (Ctrl+Alt+1–6), and loop (Ctrl+Space). All can be remapped; monitor-only shortcuts apply inside its dialog.
- Match Frame chooses the selected eligible source, otherwise offers a chooser when several visible targeted sources overlap. Unsupported, hidden and missing sources do not obscure an eligible direct source.
- Boundary cards retain their controls and bitmaps; pending images are explicitly labelled previous-frame content, and failed/unavailable frames hide old pixels. Dialog-scoped LRU holds up to 16 BGRA frames (~32 MiB); up to four 24-frame native-cadence FFmpeg pipes are reused for aligned conformed CFR requests. Off-grid or unconformed/VFR sources use exact-timestamp still decoding, with the same bounded cache. Idle decoder processes are reclaimed after two seconds and all resources are closed on dialog exit.
- Loop In/Out are sequence-frame aligned. Playback workers are bounded to the loop Out, preserving absolute timeline timestamps, audio mixing and original clip geometry. The audio-master completion callback restarts the loop; the UI timer is only a watchdog/completion dispatcher, not the playback boundary. Loop restarts are not gapless.
- Retimed clips can be shifted as ripple followers without changing their speed curve; source-altering trims remain guarded.
- Opt-in deterministic regression checks added to tests/PlaybackEffectsChecks (dotnet run --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj -p:BundleFFmpeg=false). No CI or build checks added or run. Exercise real CFR/VFR sources, reverse steps, cancellation and loop audio boundaries on Windows.

## Second review corrective pass
- Source mark fields store round-trip numeric seconds, independently of the display-only timecode. The destination clears if its original track is locked, untargeted, removed or belongs to another sequence; choose a destination explicitly.
- Source and paste overwrite preflight all lane intervals. Aligned A/V cuts are applied together. Intentional video-only overwrite retains original audio and detaches surviving video fragments with embedded audio suppressed; ambiguous partial audio cuts require explicit unlinking.
- Caption words are cropped in ordinary split, precise trim, drag trim and advanced trim. Shared command transactions restore geometry, selection, markers and playhead on failure, including source placement, paste, keyboard commands and gap removal. Pointer gestures retain their own history lifecycle.
- Source frames carry verified PTS from FFmpeg showinfo integer timestamps/timebase. Conformed aligned windows are reused only after verification; multiple windows per source are allowed within the four-pipe cap. Unknown/VFR cadence and last-video-frame requests probe actual video timestamps and verify the decoded frame; unavailable/mismatched timestamps fail closed. This is bounded local probing, not a full frame-index database. Match Frame uses the verified pixel/PTS result.
- Transport Out is independent of canonical render duration. Audible loops wait for preparation (bounded timeout) and stop on decoder/device failure; silent ranges use the fallback clock. Restarts are not gapless. Header controls have explanatory hover text and named context-menu alternatives.
- Seven additional regression checks cover one-frame marks, linked overwrite, captions, failed transactions, PTS tolerance and bounded playback completion. Optional real decoder smoke: create a fixture with ffmpeg -f lavfi -i testsrc2=size=320x180:rate=30000/1001 -t 5 -c:v ffv1 trim-fixture.mkv, then run dotnet run --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj -p:BundleFFmpeg=false -- --trim-smoke trim-fixture.mkv. The smoke compares independent raw pixels and checks multiple-window reuse. No build or CI checks run as part of this PR.
