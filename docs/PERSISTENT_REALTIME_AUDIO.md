# PR 10 — Persistent real-time audio engine (initial integration)

Timeline preview now prefers shared event-driven WASAPI, falling back to WaveOut
if initialization fails. The video clock follows the actual endpoint byte
format, including endpoint sample-rate conversion. A small remaining audio
graph keeps one FFmpeg process for its full duration rather than rebuilding every
60 seconds; complex/distant/nested graphs retain bounded, frame-aligned windows.

For flat sequences with at most eight audio-bearing tracks, no active VST3
or integrated loudness normalization, each track has a bounded float PCM stem.
The managed mixer applies live three-band EQ, linked compression, gain/pan,
mute/solo, sample-time automation, RMS sidechain ducking, master gain and a
linked sample-peak limiter. EQ changes crossfade for 5 ms; fader changes ramp.
Spectral noise reduction remains FFmpeg-backed and is part of stem identity.
The default limiter now uses a zero-lookahead managed peak limiter during
eligible preview; its dynamics and the managed EQ/compressor/ducking are not
claimed to be bit-identical to the FFmpeg export reference. EBU normalization
uses the reference FFmpeg path. VST3 snapshots use the separate stage graph.
Decoder identity protects live parameter updates; unsupported edits restart.
Diagnostics record startup, queue lead, underruns and clock-versus-wall offset;
the latter is not a calibrated endpoint latency measurement.

Clip and fade-lead delays use 48 kHz sample units instead of rounded
milliseconds in the shared preview/export graph. Bounded trim playback uses
an immutable, fully primed PCM loop of at most 3.2 seconds, including supported
streaming VST3 effects. The sound device and sample clock stay open across
repetitions; video deadlines advance by the exact PCM loop length. The video
producer repeats bounded queues rather than keeping hundreds of BGRA frames
resident. Edits restart the bounded loop; a discontinuity in the selected
source at the cut is not automatically crossfaded. Output-device start is
serialized with Stop.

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
Spectral NR/EBU normalization parameter updates, arbitrary clip DSP,
staged VST3 sidechain/nested processing, seamless dynamic latency renegotiation
and measured endpoint latency remain outstanding. Live VST3 parameter/automation
updates use protocol CV32; preset/topology edits still rebuild.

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
cross-track ducking, nested clip/track graphs, nested VST3,
and staged graphs above eight tracks or twelve clip chains still
use prepared stems. Playback seeks/restarts reset native state; preset and topology edits restart
the graph. Parameter/automation edits publish immutable per-chain updates at
the next unprocessed block without restarting the native processor. Existing
buffered PCM may delay audibility. A changed reported latency rejects that block
and requests one automatic re-prime at the current playhead per edit revision;
repeated changes stop explicitly. This is not a seamless latency migration. No full-history seek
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

