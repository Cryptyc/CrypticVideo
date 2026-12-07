# Professional trim monitor and timeline workflow

Open Workflow > Professional trim monitor with a clip selected. Choose Ripple In/Out, Roll In/Out, Slip or Slide. The two/four source panels show boundary frames (not composited effects); use ±1 or ±5 frame buttons. Each operation uses the existing undo transaction. Loop plays the program around the cut in the main viewer and restarts after an edit. Missing/non-direct sources are labelled unavailable.

Track targeting and sync lock are configured in Workflow > Track targeting / sync lock. Track metadata follows stable track IDs, is saved by the existing track serializer and participates in undo. Targeting limits edit-point navigation, select-at-playhead and source/record destinations. Sync lock controls followers in ripple trims, range deletion, insert and paste-insert; explicitly edited lanes follow regardless. Mixed linked groups are refused rather than partly moved. Sequence-wide gap closing remains global.

Match Frame opens direct source media at the mapped source timestamp, including speed mapping; VFR and conform precision depend on FFmpeg timestamp seeking. Replace Edit preserves placement, duration, IDs and linked lanes; it resets source-specific effects and analysis. Nested, multicam, generated and retimed replacements are rejected. Linked sync badges report signed frame displacement for unretimed same-media A/V pairs only.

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
