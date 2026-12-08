# Professional audio routing and mixing

## Track routing

Each sequence owns its mixer. Select a track's output in Clip Properties → Professional Audio Mixer or the Audio Mixing Console. Outputs can target Master, any built-in submix or a user-defined bus. Expand Routing & Sends for five independently enabled sends, each with destination, level and pre/post-fader selection. Legacy single-send projects retain their original tap and gain. Pre-fader sends follow channel mapping and inserts, before gain/pan and ducking; post-fader sends follow ducking. Track mute and solo gate both tap types. Mono sum, left/right mono and stereo swap remain available.

## Buses

Four built-in buses (Dialogue, Music, Effects, Auxiliary) and up to 12 custom buses are sequence-local. Use User-defined buses to add or rename a bus, choose its output, adjust gain, mute, EQ and compressor. Stable IDs are independent of display names. Each bus has one downstream output, which may be another bus or Master. The output picker excludes cyclic routes, and model validation rejects invalid graphs on load and edit. Remove a custom bus only after reassigning every route/send and removing its inserts. A muted bus suppresses its output to downstream buses.

## VST3 inserts

Choose a built-in or custom submix from the VST3 Audio Effects scope selector. Existing scan, add, bypass, reorder, parameter and preset controls work on that bus. The optional isolated VST3 worker is required for enabled inserts. Signal order: upstream sum → bus EQ/compression → VST3 chain → bus gain → downstream bus or Master. Track plug-ins in routed graphs precede track fader/send taps. Master inserts remain after master processing. The offline preparation graph bounces submix inserts in source-to-destination order, replacing dry paths with time-aligned wet stems, and reuses those stems for preview and export. Existing worker delay compensation applies to every stage.

## Persistence and limitations

Routing and insert state travel with projects, snapshots and undo. Static .cvmix configurations omit native plug-in state and automation; existing chains are preserved for matching bus IDs, and a load that would remove a bus with inserts is rejected. Bus routing is stereo at 48 kHz. The routed path uses reference FFmpeg playback, not the managed persistent audio mixer. Edits to routed VST3 chains require a new prepared bounce; no live native bus hosting or per-bus meters yet. No stem/surround export.

## Verification

Headless regression coverage exercises multiple taps, ordered custom buses, cycle rejection, bus insert detection, static preset preservation, and isolated tap generation. Run the existing PlaybackEffectsChecks project on a .NET 10 development environment. Windows acceptance should include actual vendor plug-ins on chained buses, cancellation, undo/save/reload, and A/B preview/export comparison. Standalone FFmpeg 7.1.5 equivalent-filter tests checked three sends, chained submix sums, isolated pre-fader bus taps, wet replacement without doubling dry signal, and nested label namespacing; all four emitted 48,000 frames with the expected constant sample value. These are not executed C# integration tests.
