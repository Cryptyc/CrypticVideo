# PR 10 — Persistent real-time audio engine (initial integration)

Timeline preview now prefers shared event-driven WASAPI, falling back to WaveOut
if initialization fails. The video clock follows the actual endpoint byte
format, including endpoint sample-rate conversion. A small remaining audio
graph keeps one FFmpeg process for its full duration rather than rebuilding every
60 seconds; complex/distant/nested graphs retain bounded, frame-aligned windows.

For flat sequences with at most four audio-bearing tracks, no active VST3,
no sidechain ducking and no master limiter/loudness normalization, each track
has a bounded float PCM stem. A persistent managed mixer applies master gain,
track gain/pan, mute/solo and sample-time automation at output, with a 5 ms
control-change ramp. Decoder graph identity is checked before publishing a
new immutable control snapshot. Unsupported edits restart through the existing
pipeline. Clip and track processing remains FFmpeg-backed; export is unchanged.
The default master limiter is intentionally not approximated: disable it only
if the project calls for an unmastered preview. VST3 playback uses the separate streaming stage graph described below; the
managed fader-only path above is not used for VST3 snapshots.

Clip and fade-lead delays use 48 kHz sample units instead of rounded
milliseconds in the shared preview/export graph. Bounded trim playback retains
the existing FFmpeg mix, and output-device start is serialized with Stop.

The output never intentionally drops queued samples: incomplete PCM frames
are accumulated, and underruns stop playback instead of silently shifting
audio relative to video. All producers are tracked and cancelled together.

## Validation
Run on Windows:
`dotnet run --project tests/PlaybackEffectsChecks -p:BundleFFmpeg=false`.
Manually verify a >60 s simple sequence, 29.97 fps complex sequence, two track
gain/pan/mute/solo edits while playing (master limiter off), master limiter
compatibility, device unplug, seeks, trim loops, and GPU-first playback. Compare
preview and exported audio, and monitor resource usage and WASAPI fallback.

## Outstanding PR 10 scope
General live DSP parameter changes, real-time master limiting/normalization
for the managed fader-only mixer, sidechain/nested mixing in staged VST3 graphs,
seamless transport loops, dynamic plug-in latency renegotiation and measured
endpoint latency still require work. The current trim loop restarts at its boundary.

## Persistent VST3 preview and delay compensation

A versioned binary PCM protocol keeps each isolated worker's effect chain
loaded across 512-frame processing blocks and FFmpeg window changes.
Clip effects run after clip processing and before track summing; track effects
run after built-in strip processing and before master summing; master effects
run after built-in master processing. Each chain drops its reported initial
latency and flushes the delayed final samples with silence, yielding exactly
its original timeline range. Downstream automation accounts for upstream
plug-in latency. The audio device starts only after compensated PCM is primed.
No IPC, native plug-in work, or waits occur on the audio-device callback.

Master-only chains run after the existing complete graph (including ducking).
Flat clip/track chains support the default master limiter and normalization;
cross-track ducking, nested clip/track graphs, nested VST3, bounded trim
playback, and staged graphs above eight tracks or twelve clip chains still
use prepared stems. Playback seeks/restarts reset native state; parameter,
preset, and topology edits restart the graph. A latency change during a block
fails explicitly rather than corrupting A/V sync. No full-history seek
preroll, seamless state migration, or real-time performance guarantee is
claimed. Export keeps the existing offline path.

Intersecting clip chains open during initial lookahead (even when the clip
starts later); normal completion requests clean worker teardown, and upstream
worker failure kills downstream FFmpeg instead of padding the rest with silence.

Run the optional synthetic graph check (requires FFmpeg, no vendor DLL):
`dotnet run --project tests/PlaybackEffectsChecks -p:BundleFFmpeg=false -- --vst3-stream-smoke`.
It verifies a pair of delayed parallel impulses through the clip, track and
master stages, exact output length, and the persistent session lifecycle.

Rebuild the optional worker with scripts/Build-Vst3Worker.ps1. Test parallel
dry/latent impulses, chains with latency exceeding a block and clip duration,
seek/trim boundaries, long playback across decoder windows, plug-in crash or
hang, latency-changing preset, and master limiter/automation parity on Windows.

