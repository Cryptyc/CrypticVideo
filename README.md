# CrypticVideo — FFmpeg preview milestone 0.2.0

Windows-focused video-editor shell built in C# / Avalonia 11.3.22 (.NET 8).
The preview monitor now decodes real video using FFmpeg. Project persistence,
render/export and compositing are future milestones.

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
  (video) or A2 (audio). Existing keyboard shortcuts and clip drag work as before.
- The timeline does not yet mix independent A1/A2 audio tracks; the new audio
  clips are staged for editing but are not audible in the preview mix.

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

**Current limitations:** No animation/keyframes, no effect persistence across
application restarts (project save/load is not implemented), no exported
rendering, and no mixdown of independent A1/A2 timeline audio clips. The
volume control is audible for video clips with embedded audio; audio-only
timeline clips store their levels for a future dedicated audio mixer.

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

The viewer renders a CPU-decoded, letterboxed **960x540, 30fps BGRA** preview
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

- **No export, project save/load, undo/redo or video effects yet.**
- Preview currently displays the highest-priority *single* video clip, rather
  than compositing multiple video tracks. It stops at empty timeline gaps.
- Audio from the currently previewed video is played; independent A1/A2 audio
  tracks are **not mixed into preview**, and audio-only assets are not yet
  previewed from the timeline.
- Software decoding, fixed 30fps preview cadence and basic wall-clock/PCM
  playback do **not** guarantee frame-perfect A/V sync, low-latency scrubbing
  or hardware acceleration on large media.
- The media importer requires a usable finite duration and local files.
- Scrubbing starts a new short-lived FFmpeg process after a debounce; a long-
  running native decoder and advanced caching should replace this later.
- Waveform decorations in the timeline are synthetic UI placeholders.
- A full compositor, proxy/cache system, GPU preview and audio clock are future
  milestones.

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
