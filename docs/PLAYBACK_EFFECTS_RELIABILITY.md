# Playback & Effects Reliability — local verification

The primary application remains **Windows 10/11 x64, .NET 10/Avalonia 11**. No CI, GitHub Actions or default build checks are introduced by this work.

## Automated headless regression checks (run locally)

From the repository root in Windows PowerShell:

```powershell
dotnet restore tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj
dotnet run -c Debug --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj
```

The standalone console test application references the production editor assembly and exercises:

- Rejection of stale playback generations and project graph revisions.
- Rejection of cancelled or old project/proxy still renders.
- Exact forward/backward stepping at all supported frame rates, including 23.976, 29.97 and 59.94.
- End-of-timeline seek bounds.
- Static 180° → 0° rotation and 2× → 1× zoom resets.
- Adjacent 59.94/60fps keyframes, reset at one key and removal of one key without deleting the neighbour.
- Timeline edit history undo/redo for effects.
- Preview FFmpeg filter-graph changes and exact return to the neutral graph after an effect reset.
- Project/proxy/frame-scoped still cache lookups.

The command exits nonzero on any failed check. These checks do **not** launch FFmpeg or prove device-specific timing or UI behaviour; verify those in the following real-media scenarios.

## Manual Windows validation using real media

Use a short H.264 clip containing motion and dialogue (plus another video layer and an independent music track). Set up 1080p/30 and a **59.94fps** sequence; also test at 29.97fps. For each scenario, repeat once in **GPU: Off** and, when available, **GPU: Auto**, with the background render cache first Off and then On.

1. **Static effect resets:** Select footage and type Rotation 180, press Enter; then type 0, press Enter. Repeat with slider, Reset and Zoom 2 → 1. The preview must show the current angle/scale after each change, never stick on an earlier value.
2. **Active playback edits:** Play a sequence with dialogue, change rotation/zoom multiple times while the playhead moves, and pause. The old audio and video generation should stop together while the new graph is prepared, then resume in sync from the most recent displayed frame. A delayed old frame must never overwrite the edited frame.
3. **Edits away from the playhead:** While playing before a clip, change a later clip's effect; continue playback into it. The updated effect must appear, even if the playhead moved outside the edited clip before refresh completed. Repeat with an effect on a lower visible layer.
4. **Rapid slider changes:** Drag an effect slider repeatedly through opposite extremes, including the neutral value. The preview should eventually agree with the last submitted value and should not launch a separate FFmpeg worker for every slider event.
5. **Animated values:** Key rotation/zoom at two adjacent 59.94fps frames. Reset the first point and verify the second remains. Scrub between them, undo, redo and save/reopen the project. Check export against preview.
6. **Frame stepping:** At 23.976, 29.97, 59.94 and 60fps, seek to a frame far into a long timeline. Step 100 times right and then 100 times left. The initial timecode/frame must return exactly. Check first frame and the sequence end.
7. **Scrub under load:** Seek rapidly back and forth while previews and thumbnails are being generated; then stop at a known frame. Only that frame's current render should appear, never an old result from a cancelled seek or stale proxy.
8. **Undo and redo during playback:** Apply and undo rotation, zoom, keyframes, effect-stack changes, track gain and masks. Validate updated image/audio against saved values, including when the edited clip is not selected.
9. **Proxy and cache switching:** Toggle Proxy Auto/Off and background cache On/Off, then alter effects and step backward. Old frames from an earlier proxy, graph or render-cache fingerprint must not be shown.
10. **Mixed audio / sync:** Play a 60fps video with dialogue and background music, seek across multiple video windows and edit audio gain while playing. Check lip sync at start, during multiple seeks and near the final audio tail; no duplicate or abandoned audio output should persist.
11. **GPU-native fallback:** With optional native GPU support, enable GPU FX on a supported SDR timeline, then add an unsupported effect. Verify the fallback software composite displays the new effect. Repeat with native GPU disabled.
12. **Export comparison:** Export a representative sequence with animated transforms, stacked effects, audio ducking and transitions. Compare sampled frames and audio at known timecodes with the live preview and a freshly opened saved project.

### Notes

- This work prevents stale *playback* generation frames from reaching the viewer and invalidates previous *still* generations after edits; it does not replace the FFmpeg composition/render pipeline.
- Editing the render graph during playback briefly stops its old video and audio clock while the replacement is built. This is intentional to avoid drifting audio against rejected video.
- GPU/native fallback, FFmpeg codec support, output device scheduling and visual equivalence must still be checked on real Windows hardware.
