# VST3 audio effects in CrypticVideo

CrypticVideo is a Windows-only .NET 10 desktop editor. **VST 3 processing is
optional** and uses a separately published .NET 10, x64 **worker executable**.
The editor itself never loads native third-party plug-in binaries into its
own process. A missing worker does not affect existing projects without enabled
VST3 effects.

## Installation (local Windows machine)

The VST3 host uses `NAudio.Vst3 3.3.0` in its own process, so plug-in crashes
cannot take down the editor. No CI or automatic build check is introduced.

Install the .NET 10 SDK locally, then from the repository root:

```powershell
dotnet build CrypticVideo.csproj -c Debug
.\scripts\Build-Vst3Worker.ps1 -TargetDirectory .\bin\Debug\net10.0
dotnet run --project CrypticVideo.csproj -c Debug --no-build
```

The worker is published self-contained at
`bin\Debug\net10.0\Vst3\CrypticVideo.Vst3Worker.exe`. To use a custom
location, set `CRYPTICVIDEO_VST3_WORKER` to its absolute `.exe` path.
For a release distribution, publish the worker with
`-TargetDirectory .\publish\CrypticVideo` after publishing the main app.
The existing FFmpeg 9 setup is unchanged.

The plug-in binaries themselves are **not** included in the repository or
exported project. Install compatible 64-bit `.vst3` effects normally under
the Windows VST3 search paths.

## Using plug-ins

Open **Effects & Properties → VST3 audio plug-ins**, then:

1. Choose **Selected clip**, **Selected clip's track**, or **Master bus**.
2. Select **Scan installed plug-ins**, filter the results by name, choose a
   module and a stereo audio-effect class, then **Add VST3 effect**.
3. The list is ordered top-to-bottom. Use **↑/↓** to reorder, **Bypass/Enable**
   to toggle without losing saved data, or **Remove** to delete an instance.
4. Choose **Parameters** for editable values. Values are normalized 0–1
   (as defined by the plug-in). **◆ Key** inserts/updates an automation point
   at the playhead, and **Clear keys** removes that parameter's automation.
5. Choose **Load preset** to import a vendor-provided `.vstpreset`,
   or **Save preset** to create a portable Steinberg `.vstpreset`. Both
   actions run in the isolated worker. The imported state stays embedded
   as Base64 in the native project JSON; preset export is committed only
   after the worker successfully writes a complete file.

Clip-local automation is in clip-relative seconds, track/master automation
in sequence seconds. The processor evaluates each curve at **512-sample
block boundaries** with linear interpolation. This is **block-rate**
automation, not sample-accurate continuous changes or a vendor custom GUI.
Only 48kHz stereo effects with a stereo input and output are supported;
instruments/MIDI, sidechains, vendor-provided floating plug-in windows and
mono/surround processing are not yet available.

## Audio processing and playback

Enabled plug-ins process audio in the following order:

**clip chain → existing built-in track controls → track chain →
ducking/mixing/master controls → master chain**

An isolated FFmpeg pass renders the relevant source to 48kHz stereo
**32-bit float WAV**. The separate VST3 worker processes the source in
512-frame blocks, compensates the latency reported by its effects and
writes a temporary processed stem. Export and unsupported preview graphs use these stems. Audio-only clips
and soundtrack embedded in a video are both supported; source-video frames
are untouched during preparation.

**Streaming preview (PR 10):** supported clip, track and master chains use
persistent isolated workers, binary float PCM blocks and per-chain automatic
delay compensation. Preview primes compensated lookahead instead of bouncing
the entire timeline. Master-only chains preserve the reference FFmpeg mix;
staged graphs retain persistent built-in track/master filters. Staged ducking uses the reference FFmpeg sidechain filter. Forward,
same-rate, frame-aligned nested VST3 streams recursively. Complex remapped
or mixed-rate nested graphs and graphs beyond staged resource limits still
use cached prepared stems; trim loops repeat fully prepared short PCM. Rebuild the optional
worker for the new protocol. See [persistent audio](PERSISTENT_REALTIME_AUDIO.md)
for eligibility, failure handling and validation.

**Project fidelity and errors:** plug-in IDs, module paths, state blobs,
parameter values and automation keys participate in project save/load,
undo/redo, clip duplication and split. A missing/corrupt plug-in, crashed
worker, unsupported channel layout or timed-out effect produces an **explicit
error**, not a silently dry export. Temporarily bypass the failing effect
to restore ordinary playback/export. Source and target files are processed
in a temporary folder; a failed export does not overwrite a prior delivery.

**Isolation limit:** running native code in an out-of-process worker protects
the editor address space against normal plug-in access violations and hangs.
It is **not an OS security sandbox**: a third-party DLL still runs with the
user's Windows permissions inside the worker. Only install trusted plug-ins.

## Local regression checks

```powershell
dotnet run -c Debug --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj
```

Additional checks cover chain validation, automation, save/undo/redo,
clip splitting and immutable render snapshots. The headless checks don't
load vendor code. Windows runtime validation should include:

- Scan normal system and user VST3 locations; verify class filtering and
  plugin name/vendor display.
- Create clip, track and master chains; reorder and bypass. Compare rendered
  audio with preview and check gain/ducking against reference.
- Load a real preset, save/reopen and confirm the state is restored. Add
  parameter automation, seek, undo/redo and render again.
- Use 25/29.97/59.94fps video with synced audio and several stereo effects.
  Check frame boundaries and A/V sync after repeated seeks.
- Preview a ten-minute edit and export MP4, ProRes and DNxHR. Confirm
  audio stem preparation is shared and video is unchanged.
- Delete/uninstall a selected VST3. The original project data remains and
  export fails with a clear explanation until it is bypassed or restored.
- Simulate plugin access violation, slow processing/hang, missing worker
  and corrupted preset; confirm the editor stays responsive and output
  files are not silently published without effects.
- Confirm a clean editor build with **no worker installed**, no VST3
  effects, and no changes to regular FFmpeg-only preview/export.

## Current known limitations

Automation remains block-rate and stereo-only; native vendor UI, explicit
transport/tempo events, live preset/state migration, full-history seek
preroll, dynamic latency renegotiation and measured dropout budgets are not
implemented. Streaming workers have a startup/block watchdog; a crash or hang stops
preview explicitly. Reported block latency changes are mapped in place when wet history is
available (small gaps are concealed); large missing ranges request one
bounded re-prime.
Compatible parameter updates keep native instances; topology/preset edits
can hand off to a separately primed audio graph without closing the device. Unsupported graphs retain
offline preparation. Windows/vendor testing is required.

The offline worker shares the streaming host's startup latency negotiation,
per-stage automation clock and adaptive delay mapping. Large missing wet
ranges fail explicitly; export never silently shifts its programme clock.

## PR 151 surround host update

Rebuild the isolated worker after updating PR 151. Its vendored NAudio.Vst3 host negotiates an exact six-channel main bus for 5.1 master or Source51 inserts. The existing CV33 stereo wire remains unchanged; CV34 explicitly negotiates six-channel count and speaker mask, with layout-aware live parameter deltas. Oversized or non-streamable graphs use prepared float RIFF/RF64 stems. Auxiliary buses remain disabled. An incompatible plug-in is rejected rather than downmixed or bypassed. Large unrecoverable latency gaps can use a labelled, bounded dry bridge for ordinary preview only; strict export/reference preparation fails. This update supersedes stereo-only limitations elsewhere in this document for the offline host. See ADVANCED_AUDIO_ENGINE.md for full scope and acceptance gates.
