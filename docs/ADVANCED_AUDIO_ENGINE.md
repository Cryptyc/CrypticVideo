# PR 16 — Advanced audio engine

## Current implementation

- Managed and staged audio graphs support up to 24 audio-bearing stems, subject to hardware-aware primary and overlapping graph admission. Oversized managed/staged graphs fall back to a bounded-window single FFmpeg mix; oversized native streaming graphs use isolated prepared stems. The process cost estimate is not a measured CPU guarantee. Four seconds of 24 stereo float stems is approximately 36.9 MB of PCM before decoder overhead.
- Sample-clock gain/pan automation uses a binary-search/sequential cursor and static fast paths. FFmpeg reference gain uses sample-time evaluation. Managed/reference transfer functions still require qualification.
- Live stereo/5.1 meters use independent K-weighting, rear weighting 1.41, LFE exclusion from loudness, fixed rings, gated LUFS and estimated LRA, and ITU-R BS.1770-5 Annex 2 four-phase true-peak coefficients. Peak metering includes LFE, spectrum uses the front pair. Live data is post-16-bit conversion; export QC remains the compliance reference.
- Fast managed seeks replay up to one second of preceding audio; opt-in full history replays from zero with bounded PCM queues and cancellable progress waits. Export-reference monitoring uses the full FFmpeg graph from zero with exact sample discard, bounded to 32 inputs, four nesting levels and estimated 128 MiB delay buffers. It is not a proof of managed/FFmpeg numerical equivalence.
- Dialogue repair includes de-click, de-clip, adaptive noise tracking, smoothing, and downward expansion for quiet room tails. Stateful clip restoration is prepared continuously from the full edited clip before preview slicing, including nested clip restoration. This does not reconstruct room reflections overlapping speech or restore all downstream DSP across fallback windows. Prepared media is temporary and content-keyed; original projects and source media are unchanged.
- Per-stage managed strip and routing/master processing timings and native worker block timings are reported through RendererProfiler.

## Discrete surround

Audio Mixing Console: choose **Monitor discrete 5.1**. The selected default console WASAPI endpoint must report the actual six-channel back-speaker mask 0x3f (FL FR FC LFE BL BR). Stereo/unknown/side masks are explicitly rejected; no WaveOut downmix fallback. Side-speaker *source* layouts are mapped one-to-one into the back-speaker delivery order. Real endpoint playback remains to be qualified on Windows.

Set a track's **5.1 master speaker** to **Source51** to preserve original 5.1/5.1(side) media, including all six channels through clip/track gain, inserts, master mix and native track stem export. Source51 tracks preserve the native bed through outputs, pre/post sends, sidechain ducking and submixes. A native route automatically promotes downstream buses to 5.1; a bus can also explicitly select Source51 to receive a six-channel bed. Layout promotion is independent of mute/solo and decoder windows. Stereo signals are mapped using their speaker/object panner at the first bed boundary; subsequent bed stages preserve discrete positions. Mono/stereo sources on a Source51 track use front placement. Nested sequences deliver 5.1 when their parent is a Source51 track, otherwise stereo. Source51 rejects destructive stereo remaps and unknown source layouts. No arbitrary layouts or automatic bass management. Stereo monitoring intentionally uses the existing stereo downmix.

## VST3

The optional worker builds an MIT-licensed vendored NAudio.Vst3 v3.3.0 host. See tools/Vst3Worker/vendor/NAudio.Vst3/CRYPTICVIDEO_PATCH.md and LICENSE. The host explicitly negotiates and verifies the requested main input/output layout. Stereo processing is unchanged by default; native Source51 clips/tracks and 5.1 master inserts use six-channel float RIFF/RF64 intermediates, channel-aware native buffers and latency compensation. Incompatible layouts fail explicitly. Auxiliary plug-in buses remain disabled. The persistent worker supports CV33 stereo and CV34 six-channel sessions, with explicit channel-count/mask handshake, stage-local PCM widths, live parameter deltas, independent sample-clock compensation, nested workers and six-channel send/submix processing. Graphs beyond hardware admission or containing restoration that needs continuous preparation use prepared audio. Stereo-only plug-ins are rejected when assigned to a six-channel stage. Rebuild the worker using scripts/Build-Vst3Worker.ps1 before using 5.1 effects.

Strict export and export-reference monitoring do not substitute missing wet audio. A short native latency decrease still uses the existing bounded 240-frame interpolation. For ordinary preview only, repeated streaming latency failures or a strict offline preparation latency failure can trigger one explicitly degraded offline retry. Missing gaps of 241–4800 frames use time-aligned original chain input with short edge crossfades; the per-chain cumulative limit is 48000 frames. Larger gaps fail. The viewer and log identify recovered duration; the original wet samples cannot be reconstructed. Export never consumes degraded preview stems. Disk free space is checked before writing each intermediate, retaining a 256 MiB reserve; this is not a cross-process disk reservation.

## Validation and release gates

Run on Windows with .NET 10:

```powershell
dotnet build CrypticVideo.csproj -p:BundleFFmpeg=false
dotnet run --project tests/PlaybackEffectsChecks -p:BundleFFmpeg=false
dotnet run --project tests/PlaybackEffectsChecks -p:BundleFFmpeg=false -- --audio-stream-integration
.\scripts\Build-Vst3Worker.ps1
```

Also run the existing VST3 and audio-device smoke modes with supported stereo and 5.1 vendor plug-ins, physical back-speaker impulses, device changes, long seeks and 8/16/24-track load. Tests cover actual endpoint-format policy, admission, restoration preparation, 5.1 source/track/master impulses, six-channel WAV and bounded native recovery. Independent FFmpeg 7.1.5 checks confirmed 48,001 frames, correct six-channel WAVEFORMATEXTENSIBLE decoding, zero float error under fixed gain and exact per-channel impulse positions; side-to-back mapping retained all six amplitudes. These are independent fixtures, not execution of the C# regression suite.

No C# build, vendor-native run or Windows hardware qualification has been completed in the implementation environment. Remaining architecture: live replacement of arbitrary surround mixer topology, full blind dereverberation, certified meter conformance and managed/reference DSP parity. Keep the PR draft until those release gates are reviewed.

### PR 151 follow-up: channel-aware DAG and streaming

Independent FFmpeg 7.1.5 fixtures verified 48,001-frame six-channel native send/submix summation (maximum error 0), rear placement of stereo inputs (front leakage 0, rear error 0), and a six-channel programme plus stereo detector carried in an eight-channel pipe (unity compressor, maximum error 0). These are filter-level checks, not execution of the editor or native worker. The opt-in audio integration suite exercises a nested bed with six-channel clip, track, bus and master synthetic latency-changing sessions, stereo insert compatibility, promoted bus exports and exact impulse placement. Windows SDK, vendor plug-in and physical endpoint testing remain outstanding.

Nested fanout stages share a single 64 MiB queue budget per streaming generation. Native send conversion labels participate in nested graph namespaces, and upstream native errors are retained before cancelling dependent pipes. The ordinary playback recovery policy can therefore identify a latency-change failure rather than treating it as a generic cancellation.
