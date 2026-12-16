# PR 16 — Advanced audio engine (incremental implementation)

## Implemented
- Managed preview and eligible staged reference/VST3 graphs support up to 16 audio-bearing tracks, with the existing bounded process, graph admission and cancellation policies. Larger graphs retain compatibility rendering. A 4-second stereo float buffer per managed stem is approximately 1.54 MB; 16 stems are approximately 24.6 MB of PCM before decoder/graph overhead.
- Sample-clock gain and pan automation uses a sequential cursor within each processing block. The cursor initializes via binary search, walks segment boundaries, and handles backward time. It retains the existing interpolation formula and parameter handoff ramps. Static tracks avoid computing a timeline timestamp on every sample.
- Live K-weighted monitoring uses fixed rings, reusable FFT workspace and a precomputed Hann window. The console reports estimated loudness range (3 s windows, 1 s hop, absolute and relative gating, 0.1 LU bins) and session sample-peak hold. Integrated loudness remains a histogram estimate. Peak hold is sample peak, not true peak. Analyse exported files for compliance.
- VST3 adaptive delay interpolation sanitizes non-finite wet inputs before interpolation and uses double precision convex blends to avoid overflow on extreme finite samples. Existing gap bounds and fail/re-prime policy are retained.

## Validation
Run on Windows: `dotnet run --project tests/PlaybackEffectsChecks -p:BundleFFmpeg=false`.
New regression cases cover dense automation, reverse access, loudness range and reset, and the 16-stem admission boundary. Also run the existing audio-stream integration, VST3 streaming smoke, and audio-device smoke modes. Compare 8/12/16-track CPU cost, startup, A/V sync, and underruns on real hardware. No Windows build, native plugin execution, or hardware benchmark has been performed in this implementation environment.

## Remaining roadmap
Native multichannel monitoring and surround panning, multichannel VST3 hosting, full-history stateful seeking, larger latency-change recovery, calibrated true-peak measurement, advanced restoration and complete processing/export parity are not implemented here. The existing stereo monitor, isolated worker, offline 5.1 routing and reference restoration paths remain unchanged. Do not treat this change as final roadmap acceptance.

## Follow-up: state restoration, intersample peak and clip restoration

- Managed primary and replacement graphs consume up to one second of real programme through the same DSP and limiter before publication; retained lookahead and exact rounded sample counts preserve the requested playhead. This does not restore arbitrarily long plug-in tails or entire history.
- Live estimated true peak uses a fixed 24-tap, four-phase windowed-sinc estimator on post-quantization 48 kHz stereo PCM. It is not certified BS.1770 or calibrated endpoint measurement. Export QC remains authoritative.
- Dialogue cleanup adds opt-in de-click, de-clip, adaptive noise tracking and spectral smoothing, with typed bounded parameters and shared preview/export/analysis filter generation. Existing projects default to disabled. De-reverberation remains outstanding.
- Reference gain automation evaluates at sample time via aeval rather than FFmpeg frame-level volume evaluation. Managed and reference envelope timing now agree by construction, not necessarily their complete DSP transfer functions.
- FFmpeg 7.1.5 standalone tests confirmed de-click/de-clip output lengths and unchanged impulse location on 100, 1200, 48001 and 96000 sample input, and acceptance of the sample-time aeval syntax. Full application tests remain unexecuted.

## 5.1 monitoring

The Audio Mixing Console has an opt-in discrete 5.1 monitor. It uses the same final track/bus speaker assignment and master processing as 5.1 export, renders 48 kHz six-channel PCM with the existing bounded reference window decoder, and retains the endpoint sample clock. No stereo fallback or silent VST3 bypass is permitted: a six-channel shared WASAPI endpoint is required and outer master VST3 inserts must be bypassed. Clip/track/submix/nested stereo inserts use prepared stems, retaining pan metadata on synthetic wet bus tracks. Stereo is still the default; selection is session-local. Format-aware bounded trim loops are supported. Channel peaks are reported individually; stereo LUFS/spectrum/true-peak displays are unavailable in 5.1. Monitor-mode edits restart the reference graph rather than using stereo graph handoff. Windows channel-mask/device configuration, 5.1 master processing and speaker-order acceptance tests remain required. This is discrete speaker routing, not a continuous surround panner or multichannel native plug-in host.

### Continuous panner

Track and bus routing now offer a Pan51 mode with continuous horizontal and front/rear position, center focus, and independent LFE send. This is an equal-power mono-object panner; existing stereo/discrete speaker assignments preserve the original behavior. It affects direct master delivery only, not intermediate stereo bus processing. Controls use the existing undoable mixer transactions and settings records; monitor and export share the same filter. Stereo monitoring ignores object panning. While 5.1 monitoring, audio/video edits restart together to prevent the stereo identity/handoff path retaining stale speaker routing. No automatic crossover, spatial plug-ins, or automated surround position curves are claimed.

## VST3 latency recovery and 5.1 prepared inserts

A second large native latency change in one edit revision now attempts full-history prepared stereo stems once instead of immediately stopping. The offline worker retains exact-length compensation and refuses unrecoverable wet gaps. Repeated failures stop rather than re-prime indefinitely. No arbitrary wet history reconstruction or true multichannel VST3 negotiation is implemented. The current isolated worker library and protocol remain stereo. 5.1 monitoring may prepare stereo clip/track/submix/nested inserts, but cannot host a 5.1 master insert. Prepared bus replacement preserves object-pan metadata for both monitoring and export.

Independent numerical checks: 24-tap estimator measured 0.91135 for a 0.9-amplitude 12 kHz phase-shifted sine (sample peak 0.6364), within the regression tolerance. 75 surround pan positions maintained unit non-LFE gain-square sum. FFmpeg 7.1.5 sample-time gain test output 48,001 frames; maximum error from expected float gain envelope was 7.46e-9. These are independent algorithm/filter checks, not compiled application tests.

## Extended audio engine follow-up

- 5.1 monitor now applies independent K-weighting, rear channel power weighting 1.41, LFE exclusion, gated integrated/short-term/momentary loudness and LRA. Peak measurement includes LFE. Spectrum is the front stereo pair. Both layouts use the ITU-R BS.1770-5 Annex 2 example 4-phase/12-tap coefficients (https://www.itu.int/rec/R-REC-BS.1770-5-202311-I/en), rather than a custom windowed sinc. Live readouts are still estimates pending conformance fixtures and endpoint validation.
- Opt-in full-history managed seeks replay from sequence zero in bounded PCM queues. Cancel with Pause; per-read stalls time out, and fast one-second preroll remains default. Managed full-history mode restarts on changed audio instead of speculative handoff; this does not promise exact historical decoder/filter state across FFmpeg windows or unsupported plugin graphs.
- Room-tail reduction is a dedicated opt-in downward expander with bounded threshold, depth and release. It suppresses quiet decays, not overlapping reverberation; blind or learned dereverberation remains a separate task.
- Managed/staged track cap increases to 24; existing staged cost guard still applies. PCM memory cap at four seconds is about 36.9 MB for managed stems, excluding process overhead. Hardware load remains unqualified.
- Native multichannel VST3 is blocked by the pinned NAudio.Vst3 host's stereo arrangement negotiation (https://naudio.github.io/NAudio/api/NAudio.Vst3.Vst3Plugin.html). Do not fake native surround with independent stereo instances. A replacement host or upstream multichannel negotiation is required.

## Full export-reference monitor and profiling

Optional export-reference monitoring bypasses managed/staged strip processing, builds the same complete FFmpeg audio graph as export, renders from zero and discards preceding sample-aligned PCM. Ordinary playback remains the default. The full graph is deliberately bounded to 32 audible leaves, four nesting levels and a conservative 128 MiB estimated clip-delay buffer budget; this is not a full process memory guarantee. It is unavailable for trim loops (the UI uses the normal trim path) and uses prepared VST3 stems. Startup retains a 30-second prime timeout. It is a parity inspection mode, not proof that every real-time DSP mode is numerically identical to export. The delivery codec and 16-bit monitor quantization can differ from export.

Renderer profiling now samples managed track-read/strip-DSP and routing/master work per 512-frame block, and total managed processing ms per second of PCM. Device-thread accumulation uses atomic counters rather than the profiler's locked storage; snapshots are drained off the callback. VST3 worker IPC/DSP and compensation are separately profiled on producer threads. CPU timing includes buffer read and automation work, not GPU or endpoint acoustic latency.

Standalone FFmpeg 7.1.5 check: a 144,000-frame 1 kHz signal (strong portion followed by a quiet tail) retained its sample count; strong portion changed 0 dB, quiet tail -9 dB. FFmpeg ebur128 5.1 front/center tones measured -13.5 LUFS and rear -12.0 LUFS. The ITU polyphase coefficient convolution on a phase-shifted 12 kHz, .9-amplitude sine measured .908605 peak. These are independent numerical/FFmpeg checks; application build, actual endpoint and vendor tests remain pending.

The full-reference graph explicitly pads/trims at the rounded integer sample count, and the opt-in audio-stream integration suite compares its output against the persistent staged gain automation path on a generated impulse. This test has not been executed in the C# environment. Exact numerical parity for every managed DSP and plug-in transfer function remains a qualification task; reference monitoring provides the same full graph without managed approximation.
