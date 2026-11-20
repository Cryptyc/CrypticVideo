# Voiceover Recording & Punch-In

Open **Workflow → Voiceover Recording & Punch-In…**, the **Voiceover**
button above the timeline, or **Audio workspace → Voiceover recording &
punch-in…**. Windows microphone capture uses the editor's existing NAudio
dependency; no native library, extra installer, or separate recording project
format is required.

## Recording a take

1. Choose a Windows microphone input, an **unlocked audio track**, and a take
   name. Use headphones while recording: the input is *not* passed through to
   speakers, preventing feedback, while the normal timeline preview plays.
2. **Record** counts down 3 seconds and then records from the current playhead.
   When the timeline has playable material ahead, the editor plays it as a
   picture/sound reference. Recording can also start in an empty timeline or
   past the end of an existing sequence; then it is stopped manually.
3. Select **Stop & save** to end the take. The mono 48 kHz, 16-bit PCM WAV is
   copied into a sibling `Voiceovers` folder next to a saved project, or
   `Documents/CrypticVideo/Voiceovers` for an unsaved project. It is added to
   the media bin and the timeline on the selected track. The recorded source
   remains available for repeat editing after undo. **Discard** cancels
   without adding a clip.
4. If **Replace audio on this track** is checked, only the recorded interval
   on the chosen audio lane is replaced. Otherwise the new clip is layered
   with the existing audio. No other track is overwritten, moved or unlocked.

## Punch-in / punch-out

1. Position the playhead, then set **Punch in** and **Punch out** in sequence
   seconds. Punch-out must be later than punch-in and inside the existing
   timeline. Select 0, 3 or 5 seconds of **pre-roll**. The 3-second countdown
   happens *before* pre-roll playback begins.
2. Choose **Punch in/out**. Microphone capture starts before reference
   playback so that even delayed FFmpeg decoding is included in the capture.
   The punch source-in is aligned when a *presented* preview frame passes the
   in-point, not at the time the Play button was pressed. This works with the
   regular FFmpeg and GPU-first frame presentation paths.
3. Recording stops automatically when the playhead reaches punch-out, or press
   **Stop & save** for a shorter take. No edit occurs if you stop before the
   punch-in point. A successful replace splits overlapping audio clips,
   preserving their left/right sections, trims, and existing clip effects.
4. Adjust **Input sync correction (ms)** when a particular sound device
   captures slightly ahead of or behind picture. Positive values advance the
   WAV source-in position (trim further into the recorded audio). This setting
   is per take, not a global latency claim. Calibration should use a click
   reference in headphones and a microphone and then compare the recorded
   timeline transient against the video frame.

Both modes use regular audio timeline clips, so subsequent edits, volume,
automation, ducking, export, project save/reopen, and undo/redo use the same
existing services. Recorded WAVs remain normal external media; moving or
archiving projects must include them (the project consolidation/archive
workflow already collects media referenced by clips).

## Behaviour and limitations

- Input peak is a signal-level meter, **not** calibrated LUFS or hardware
  loopback. Audio monitoring is intentionally off to prevent feedback.
- Playback, seeking, switching projects, or closing the recorder during a
  take **cancels** it; use **Stop & save** first to keep a partial take.
- Timing is frame-aligned at placement; actual audio-device clock latency
  varies with drivers and can be corrected with the per-take offset control.
- In a punch replacement the existing target lane is audible during pre-roll.
  Mute/solo routing can be adjusted with the Audio workspace before recording.
- The microphone source stays in the bin when timeline placement is undone;
  this protects recorded audio from destructive deletion.

## Manual Windows regression checklist

1. With an active microphone, create an 8-second punch from 10–18 seconds
   with 3 seconds pre-roll on A1. Check in/out cuts, source alignment,
   automatic stop, waveform, and a valid standalone WAV file.
2. Punch into the centre of an existing long A1 dialogue clip. Verify the
   original portions on either side remain, their fades and original
   source-in mapping are preserved, A2/music is unchanged, and Undo/Redo
   restores the audio geometry.
3. Uncheck Replace. Punch in the same interval: the old audio must remain
   underneath the new clip. Lock A1, attempt another take, and verify
   recording is refused before opening the device.
4. Repeat with **GPU-first playback** enabled where supported. Confirm the
   in point aligns with displayed frames after startup buffering. Repeat on
   the ordinary FFmpeg preview path.
5. Record from an empty sequence, stop manually and verify insertion from
   the current playhead. Test **Discard**, closing the window, unplugging a
   microphone mid-recording, and saving to an unwritable location.
6. Save, close and reopen a project with a take. Play it, export it, perform
   project consolidation, and verify the recorded audio remains linked.
7. Run the optional headless geometry regression console project:
   `dotnet run --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj`
   (tests do not require a microphone or add CI workflows).

Live microphone/device and playback testing requires Windows with the actual
input hardware; the source cannot be validated using a Linux build alone.
