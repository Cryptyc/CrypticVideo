# PR 17 — AI-assisted editing

Open Edit > AI-Assisted Editing with an ordinary online timeline clip selected. Existing Professional Transcript Editing and Intelligent Media Search supply the analyses; this workflow does not install models or overwrite transcripts.

- Use saved / indexed transcript: select all passages or search by text and exact anonymous speaker label. Authored transcripts take precedence over generated indexes. Mixed-speaker passages use explicit aligned word bounds where available; no identity recognition is performed.
- Suggest neural speech cut: requires complete aligned speech analysis for the selected source interval. Retains VAD and transcript evidence, with configurable handles. Review before creating the new sequence. Non-speech is not necessarily silence.
- Detect silence and Suggest speech rough cut retain the level-based fallback, now requiring explicit creation rather than automatically creating a sequence.
- Find matching footage: enter a visual query and choose a window length. Uses existing visual index for the selected recording; configure CLIP in Intelligent Media Search or uncheck semantic search for cached tag matching. Ranked, non-overlapping sampled windows are presented chronologically, up to 30. Samples are approximate and can miss subjects. This is single-source footage selection, not a multi-source automated montage.
- Track and reframe source clip opens the existing subject tracking workflow on the selected source clip. Reframing edits the original clip, unlike rough cuts; undo is available. It follows a mask or frame centre rather than detecting subjects automatically and does not compensate clip rotation.

Rough-cut creation retains the original sequence and media. Source replacement, source settings changes, recording changes, active sequence changes and frame rate changes invalidate suggestions. More than 500 ranges blocks creation rather than silently dropping the tail. Unsupported nested, multicam, still and time-remapped sources are excluded.

## Qualification

Run on Windows: `dotnet run --project tests/PlaybackEffectsChecks -p:BundleFFmpeg=false`. Added checks cover clipped source coordinates, mixed-speaker timing, incomplete VAD coverage, transcript evidence, ranking and overlap suppression. Build and runtime results have not been verified in this environment.

Manually qualify: trimmed two-speaker recording; partial VAD rejection; stale source replacement; cancellation and overlapping file pickers; actual CLIP model and cached tags; no-hit and over-limit selections; linked A/V rough cut and export; tracking a masked subject in a portrait sequence, existing animated positions, source replacement during tracking and undo. Confirm model inference and playback responsiveness with representative footage.

Remaining scope: project-wide multi-source montage planning, automatic subject discovery/reframe without a user anchor, comprehensive integration/runtime qualification, and broader semantic ranking improvements.
