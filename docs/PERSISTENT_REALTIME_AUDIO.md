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
if the project calls for an unmastered preview. Prepared VST3 stems retain
their existing workflow; live plug-in processing is not implemented here.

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
Persistent native VST3 DSP/state, automatic plug-in latency compensation,
general live DSP parameter changes, real-time master limiting/normalization,
sidechain/nested mixing, seamless transport loops, and measured endpoint
latency still require work. The current trim loop restarts at its boundary.
