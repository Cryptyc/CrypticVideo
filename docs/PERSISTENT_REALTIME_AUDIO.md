# PR 10 — Persistent real-time audio engine

Timeline preview now prefers shared event-driven WASAPI, falling back to WaveOut
if initialization fails. The video clock follows the actual endpoint byte
format, including endpoint sample-rate conversion. A small remaining audio
graph keeps one FFmpeg process for its full duration rather than rebuilding every
60 seconds; complex/distant/nested graphs retain bounded, frame-aligned windows.

For sequences with at most eight audio-bearing tracks, no active VST3
or integrated loudness normalization, each track has a bounded float PCM stem.
The managed mixer applies live three-band EQ, linked compression, gain/pan,
mute/solo, sample-time automation, RMS sidechain ducking, master gain and a
linked sample-peak limiter. EQ changes crossfade for 5 ms; fader changes ramp.
Spectral noise reduction remains FFmpeg-backed and is part of stem identity;
a persistent strip filter now runs across dry decoder windows. The shared
48 kHz spectral denoise path compensates its 1,200-sample analysis delay.
The managed limiter uses 240 frames of pre-rendered lookahead, a linked
peak ceiling and a bounded sliding minimum; its attack/release is not claimed
bit-identical to FFmpeg. Compressor and ducking use the reference average
stereo RMS detector, soft knee and timing coefficients. Managed EQ uses the
reference biquad geometry. EBU normalization
uses the reference FFmpeg path. VST3 snapshots use the separate stage graph.
Large track automation envelopes use balanced FFmpeg expression trees and
file-backed filter graphs to avoid parser recursion and Windows command-line
limits. Decoder identity protects live parameter updates. Changes requiring a new
FFmpeg or VST3 graph (including spectral NR, loudness target and clip DSP)
prime one independent replacement at a future frame-aligned sample boundary.
The output callback crossfades 240 frames and retains the WASAPI device and
clock; the retired producer is canceled off the callback. Rapid requests
coalesce and a missed prime retries once. Edits that also change the picture
restart both clocks together rather than showing new pictures against old audio. Ineligible or repeatedly failing
graphs use the bounded ordinary restart path. Audio-only edits retain the
software video graph when its exact video signature is unchanged.
Diagnostics and the viewer record startup, PCM queue lead, estimated endpoint
lead (submitted programme minus hardware-played time), underruns and
clock-versus-wall offset. Endpoint lead is a queue estimate, not calibrated
round-trip or acoustic latency.

Clip and fade-lead delays use 48 kHz sample units instead of rounded
milliseconds in the shared preview/export graph. Bounded trim playback uses
an immutable, fully primed PCM loop of at most 3.2 seconds, including supported
streaming VST3 effects. The sound device and sample clock stay open across
repetitions; pause/seek/dialog exit releases the loop, and edit re-primes keep
the original In/Out. video deadlines advance by the exact PCM loop length. The video
producer repeats bounded queues rather than keeping hundreds of BGRA frames
resident. Edits restart the bounded loop; a discontinuity in the selected
source at the cut is not automatically crossfaded. Output-device start is
serialized with Stop.

Application-wide audio admission reserves whole graphs (not individual
nested stages), allows at most two concurrent graphs and rejects speculative
replacement under memory pressure or estimated cost pressure. Initial graph
admission is cancellable; resources are released after producer teardown.
PR #126's separate finite-helper manager is not on this PR's base. A
conditional compile-time bridge activates when its source is present: playback
refreshes interactive pressure (rate-limited), and speculative graph admission
checks the scheduler's CPU/disk capacity. Neither path takes a finite-job
lease or waits on that scheduler. Combined-branch validation is required.

The output never intentionally drops queued samples: incomplete PCM frames
are accumulated, and underruns stop playback instead of silently shifting
audio relative to video. All producers are tracked and cancelled together. A stalled video queue
is polled for endpoint/producer faults, with bounded decoder wait times.

## Validation
Run on Windows:
`dotnet run --project tests/PlaybackEffectsChecks -p:BundleFFmpeg=false`.
Manually verify a >60 s simple sequence, 29.97 fps complex sequence, two track
gain/pan/mute/solo edits while playing (master limiter off), master limiter
compatibility, device unplug, seeks, trim loops, and GPU-first playback. Compare
preview and exported audio, and monitor resource usage and WASAPI fallback.

## Remaining limitations and verification
Most planned functions are integrated. Remaining limitations:
arbitrary native plug-in latency migration (small transitions are mapped
in-place; large missing wet ranges require a bounded re-prime), full-history
seek state, calibrated hardware round-trip
latency and Windows/vendor validation. Remapped/mixed-rate nested VST3 and
very large graphs retain prepared-stem fallback. Live VST3 parameter/automation
updates use protocol CV33; preset/topology changes can prime a replacement
audio graph rather than rebuilding the device when eligible.

## Persistent VST3 preview and delay compensation

The worker negotiates initial latency only after queued controller changes
settle on silent preflight blocks; these blocks never enter the timeline.
An unstable initial latency fails explicitly.
A versioned binary PCM protocol keeps each isolated worker's effect chain
loaded across 512-frame processing blocks and FFmpeg window changes.
Clip effects run after clip processing and before track summing; track effects
run after built-in strip processing and before master summing; master effects
run after built-in master processing. Each chain drops its reported initial
latency and flushes the delayed final samples with silence, yielding exactly
its original timeline range. Downstream automation accounts for upstream
plug-in latency. The audio device starts only after compensated PCM is primed.
No IPC, native plug-in work, or waits occur on the audio-device callback.

Master-only chains run after the reference mix (staged when eligible).
Staged clip/track
chains retain exact FFmpeg master limiting, normalization and sidechain
ducking; paired target/detector buses use a four-channel float pipe and the
shared sidechaincompress filter. Nested VST3 streams recursively through the
parent's clip graph for forward, same-rate, frame-aligned source ranges.
Child chains are scoped by nested clip ID. Remapped/mixed-rate nested VST3,
depth above four, more than 24 total chains or staged graphs above eight
tracks or twelve special clip sources still use prepared stems. Persistent
track and master filters now span decoder windows for staged reference
audio, including non-VST3 EBU normalization; very large graphs retain the
bounded compatibility path. Live VST3 wet lookahead is bounded
to 600 ms (plus filter/endpoint buffering), with a 200 ms priming target. Playback seeks/restarts reset native state and process up to one second of
preceding programme before discarding its sample-exact output. Preset and
topology edits can prime a replacement graph or fall back to restart.
Parameter/automation edits publish immutable per-chain updates at
the next unprocessed block without restarting the native processor. Existing
buffered PCM may delay audibility. Each wet block includes its reported latency. The mapper removes duplicate
history after an increase, interpolates missing ranges up to 240 frames after
a decrease, and ramps transitions without recreating the processor. Larger
missing ranges request one bounded re-prime per edit revision; arbitrary
vendor-internal transitions cannot be guaranteed sample-identical. Indexed
parameter deltas and retained unchanged chain snapshots reduce pipe traffic. No full-history seek
preroll, seamless state migration, or real-time performance guarantee is
claimed. The offline worker uses the same per-block delay mapper, startup negotiation
and upstream automation clock. Larger missing wet ranges fail export
explicitly instead of silently shifting audio; native processing stays on
one thread in both worker modes.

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


### Additional audio integration checks

Run `dotnet run --project tests/PlaybackEffectsChecks -p:BundleFFmpeg=false -- --audio-stream-integration` with the supported FFmpeg installed. The generated WAV tests cover a 61-second decoder-window crossing, sample-exact stereo impulses, dynamic native delay changes without reopening the session, failure propagation through a downstream filter, and cancellation while a processor is blocked. The separate `--audio-device-smoke` option uses a real Windows WASAPI/WaveOut device and checks the presentation clock through natural completion. It plays a short generated audio impulse. Run the ordinary regression suite as well; unplug/reconnect, third-party VST3 and stress testing remain manual.
