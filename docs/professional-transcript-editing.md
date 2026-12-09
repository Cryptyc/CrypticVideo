# PR 15 — Professional transcript editing

Open Edit > Professional Transcript Editing. Choose a source recording and import a source-relative SRT or use an installed whisper-cli and GGML model. The full source transcript is saved in source settings, independent of timeline cuts. Single-word cues supply individual timed intervals; multi-word cues have estimated word boundaries and cannot be used for individual word cuts until precise timing is available. Local transcription requests whisper.cpp split-on-word output; timing quality depends on the installed version/model. Speaker labels can be imported as [Speaker] prefixes and corrected manually; automatic speaker diarization is not implemented.

Import timed JSON from a Whisper/WhisperX-style segments export to retain explicit word timestamps and supplied speaker labels. This does not launch a diarization engine.

Use the sentence/passage or word view, search, seek, correct passage text and speaker, or select timed fillers. Active word is shown in the playhead readout. Timeline document revisions trigger automatic refresh. Untick Ripple to lift selected time ranges across all tracks without shifting later clips. Select precisely timed rows and explicitly confirm ripple deletion; all tracks participate, including overlays and music. The shared transaction rolls back a rejected batch and supplies undo/redo. Frame rounding is inward; sub-frame selections are rejected. Source files and transcripts remain intact. Nested, multicam and time-remapped clips are excluded. Overlapping speech can be shown as separate rows; no speaker separation is inferred.

Silence review uses raw-source FFmpeg level detection (-35 dB, 450 ms minimum, 120 ms speech handles), presents candidate ranges, and requires confirmation. This is not voice activity detection or mixed-track silence. Other audio may be present. Source transcript corrections are undoable and project-persistent. Archive source trimming is disabled for transcript-bearing assets; stale recording generations are not projected.

## Windows acceptance
- Import SRT and reopen saved project; source transcript and speaker labels survive. Undo/redo correction.
- Trim, duplicate and move linked clips; refresh, check source-to-sequence timing, and ensure linked audio is displayed once.
- Play and seek; active word changes. Compare word timestamps against source waveform.
- Select multiple non-overlapping timed passages; ripple once, verify linked clips, source offsets, markers and undo.
- Lock a downstream track; verify that a rejected later range rolls back the whole operation. Try estimated words, nested and remapped clips.
- Review silence suggestions against the waveform and listen before removing; cancel leaves project unchanged.
- Test installed whisper.cpp split-on-word support on Windows; no hardware/runtime acceptance is implied by this change.
