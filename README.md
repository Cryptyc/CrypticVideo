# CrypticVideo — FFmpeg preview milestone 0.2.0

Windows-focused video-editor shell built in C# / Avalonia 11.3.22 (.NET 8).
The preview monitor now decodes real video using FFmpeg. Project persistence,
render/export and compositing are future milestones.

## Requirements

- Windows 10/11 and .NET 8 SDK
- Visual Studio 2022+ / JetBrains Rider, or use the dotnet CLI
- FFmpeg tools: **ffmpeg.exe** and **ffprobe.exe** from a trusted distribution
- NuGet restore access for Avalonia and NAudio packages

Install FFmpeg using a Windows package manager, e.g.:

```powershell
winget install Gyan.FFmpeg
```

Open a **new** terminal or restart Visual Studio after updating PATH. Verify
that both executables are available:

```powershell
ffmpeg -version
ffprobe -version
```

Alternatively, copy both executables into the app output directory (alongside
CrypticVideo.exe), place them in an `ffmpeg` subdirectory of the output
directory, or set `CRYPTICVIDEO_FFMPEG_DIR` to their containing directory.

FFmpeg native libraries and binaries are **not** shipped with this repository.
Redistributors should check FFmpeg's LGPL/GPL licensing and the licensing of
included codecs/build options.

## Run

```powershell
dotnet restore CrypticVideo.csproj
dotnet run --project CrypticVideo.csproj
```

Or open `CrypticVideo.csproj` in Visual Studio and press F5.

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

The `.github/workflows/windows-build.yml` workflow runs `dotnet restore`
and `dotnet build -c Release` on Windows pull requests.

Manual Windows smoke test:

- Start the app both with and without FFmpeg on PATH; missing executables
  should show an actionable status message rather than crashing.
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
