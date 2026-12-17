# Professional audio routing and mixing

Each sequence has four built-in buses (Dialogue, Music, Effects and Auxiliary), up to 12 user-defined buses, and five independent track sends. Assign a track output and each send's destination in the Audio Mixer. Each send has gain, enable and pre/post-fader selection. Bus outputs may target another bus or Master; cycle and dangling-route validation protect project load and editing. Rename buses without changing route IDs; remove only unused buses without inserts. The inspector and Audio workspace share undoable controls.

## Signal order

Track mapping → built-in inserts → gain/pan → optional legacy VST3 track chain → sidechain ducking → output and post-fader sends. If that track has an enabled pre-fader send, its native chain runs before gain/pan so the pre-fader tap includes all inserts. Pre-fader sends occur before gain/pan and ducking. Track mute/solo gates both. Bus input sum → EQ/compressor → optional VST3 chain → gain/mute → downstream bus. Master processing follows the sum. Native plug-ins remain isolated from the editor.

## Playback

The managed stereo mixer processes eligible graphs (up to eight audio-bearing tracks) with bounded decoder stems, allocation-free per-sample routing, bus DSP, ramped send/bus gains and generation-owned peak meters. Continuous controls reuse compatible graphs; topology changes use the existing primed handoff or restart. The persistent VST3 path builds a topologically ordered streaming graph, with compensated native chains and bounded shared PCM fanout (64 MiB). Unsupported plugin graphs retain prepared-stem fallback. Meter values in the managed path are post-bus fader, pre-master; streaming VST3/reference meters measure producer lookahead, not calibrated endpoint time. Unsupported fallback paths cannot report accurate bus peaks and display unavailable. Stereo monitoring does not spatialize 5.1 positions.

## Export

In Audio Mixing Console, choose Export audio stems. Select master + tracks + buses or master + buses, then stereo/5.1 master. Files are 48 kHz, 24-bit PCM WAV (RF64 when required), all aligned to sequence zero and exactly the scheduled frame count. Track/bus files are post-fader taps: native Source51 track taps retain six channels in 5.1 delivery, while stereo tracks and submixes remain stereo. Because sends and hierarchical buses intentionally overlap, do not sum all stems to reconstruct the master. The master includes master processing. The JSON manifest records names, IDs, channels and duration. Export is staged in a new folder and published only after success; cancellation removes temporary output.

Set 5.1 master speaker for tracks/buses that feed Master. Front stereo, center, LFE, surround stereo, and individual front/surround channels are supported. The final bus's speaker assignment controls its output; inner buses remain stereo unless promoted to a native bed. Select 5.1 in MP4 Export or stem master layout. Output order is FL FR FC LFE BL BR; no automatic bass management. The existing CLI encoder handles six-channel AAC/PCM; native GPU export falls back for surround. Source51 tracks preserve probed native 5.1 sources through sends, submixes and nested native parent tracks; downstream buses are promoted automatically or explicitly using Source51. Pan51 supplies a continuous mono-object panner. Compatible 5.1 clip, track, submix and master inserts use persistent CV34 sessions when admitted, with prepared six-channel fallback. Stereo paths retain CV33. Nested sequences follow the parent track layout; stereo buses are promoted when native beds reach them. Back-mask WASAPI 5.1 monitoring is available; see ADVANCED_AUDIO_ENGINE.md for restrictions and pending acceptance.

## Persistence

Static .cvmix files retain routing, bus definitions and speaker assignment but exclude plug-in state and automation. Existing inserts are preserved for stable bus IDs; reject removal of a bus with inserts. Legacy projects default to stereo, direct-to-master and their original single send. Render snapshots detach routing and insert payloads.

## Validation

Run PlaybackEffectsChecks on .NET 10 and the optional audio/VST3 integration modes on Windows. Regression assertions cover topology, send taps, speaker routing, isolated bus/track stem taps, plug-in discovery, mixer presets, managed sample summation and meter reset. Actual Windows compilation, vendor plug-in behavior, large routing graphs and output-device testing require acceptance testing. 

Standalone FFmpeg 7.1.5 equivalent-filter verification: six checks passed for multi-send sum, discrete front/center/rear/LFE routing, and stereo/5.1 PCM WAV metadata. Each emitted exactly 48,001 frames; ffprobe confirmed both WAV files were 48 kHz/24-bit. This is not a compiled C# application test. Opt-in VST3 synthetic-delay and stem integration checks were added but not executed here.

## P1 follow-up: compatibility and graph lifetime

For legacy track VST3 chains, native inserts remain after gain/pan unless that track has an enabled pre-fader send. Such a send explicitly requires the native inserts before gain/pan; unrelated custom buses, post sends and speaker metadata never change a track's insert placement. Both streaming and offline preparation use the same per-track policy. Speculative handoff rejection or missed priming triggers a primary playback restart at the current presented playhead rather than pausing the transport. Primary failures still report normally.

VST3 intermediate audio now uses shared RIFF/RF64 float PCM headers and 64-bit sample counts; both editor and worker verify exact length. Rebuild the optional isolated worker for RF64 support. All decoder/filter/native chains in a producer share a cancellation lifetime; downstream failure cancels captured upstream tokens before awaiting feeder cleanup. Added regression checks for the policy, RF64 sizes and blocked upstream teardown. The compiled checks remain unexecuted in the review environment.
