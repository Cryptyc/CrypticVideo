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

Set a track's **5.1 master speaker** to **Source51** to preserve original 5.1/5.1(side) media, including all six channels through clip/track gain, inserts, master mix and native track stem export. Source51 tracks must feed Master directly, with original source mapping and no sends or target ducking. Stereo-derived tracks retain discrete speaker assignments or Pan51 equal-power mono-object panning (X, Y, center focus and explicit LFE). Nested sequences and submix buses remain stereo; a nested discrete sequence must first be exported to a native source. No arbitrary layouts or automatic bass management. Stereo monitoring intentionally uses the existing stereo downmix.

## VST3

The optional worker builds an MIT-licensed vendored NAudio.Vst3 v3.3.0 host. See tools/Vst3Worker/vendor/NAudio.Vst3/CRYPTICVIDEO_PATCH.md and LICENSE. The host explicitly negotiates and verifies the requested main input/output layout. Stereo processing is unchanged by default; native Source51 clips/tracks and 5.1 master inserts use six-channel float RIFF/RF64 intermediates, channel-aware native buffers and latency compensation. Incompatible layouts fail explicitly. Auxiliary plug-in buses remain disabled. The realtime wire protocol remains stereo; surround insert playback uses prepared audio. Rebuild the worker using scripts/Build-Vst3Worker.ps1 before using 5.1 effects.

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

No C# build, vendor-native run or Windows hardware qualification has been completed in the implementation environment. Remaining architecture: general multichannel submix/nested routing, persistent 5.1 plug-in transport, full blind dereverberation, certified meter conformance and managed/reference DSP parity. Keep the PR draft until those release gates are reviewed.
