# PR 17 — AI-assisted editing

The editor uses existing local, opt-in transcription, voice activity detection, media search and subject inference components. No new network service, model installer or credential store is introduced.

## Selected source clip

Open Edit > AI-Assisted Editing with an ordinary online timeline clip selected.

- Use saved / indexed transcript: select all passages or search by text and exact anonymous speaker label. Authored transcripts take precedence over generated indexes. Mixed-speaker passages use explicit aligned word bounds where available. Speaker-filtered cuts exclude conflicting annotations, disable handles and retain only complete frames inside selected evidence; very short words may be omitted.
- Suggest neural speech cut: requires complete aligned speech analysis for the selected source interval. Retains VAD and transcript evidence, with configurable handles. Non-speech is not necessarily silence.
- Detect silence and Suggest speech rough cut retain the level-based fallback. Review and explicitly create a sequence.
- Find matching footage: enter a visual query and choose a window length. Uses the existing visual index for the selected recording; configure CLIP in Intelligent Media Search or uncheck semantic search for cached tag matching. Ranked non-overlapping sampled windows are presented chronologically, up to 30.
- Track and reframe source clip follows an existing mask or frame-centre anchor.
- Detect subject and reframe uses a locally configured U²-Net ONNX model (or prompts for a trusted model) to identify the dominant foreground component at the current playhead, finds an interior anchor excluding holes, then tracks it forwards and backwards. No mask is added to the clip. This is foreground saliency, not person recognition; tracking uses the sequence timebase and confidence reports. Bounded foreground reacquisition is attempted after loss. Low confidence, incomplete coverage or reacquisition requires explicit approval before applying interpolated or held positions; clip rotation is not compensated. Split difficult multi-shot recordings into individual shots. Both reframe actions change the original clip and support undo.

Rough-cut creation retains the original sequence and media. Source replacement, source settings changes, recording changes, linked group changes, active sequence changes and canvas/timebase changes invalidate suggestions. Speech analysis requires original audio mapping and rejects any incompatible audible linked recording, including embedded audio on linked video. Final edit ranges are integer frames; partial end frames are excluded. More than 500 ranges blocks creation rather than silently dropping the tail. Nested, multicam, still and time-remapped sources are excluded.

## Project montage

Open Edit > AI-Assisted Project Montage without needing a selected clip. Index video assets in Intelligent Media Search beforehand. Enter a visual query, shot length (0.25–30 seconds), and maximum total duration (up to 1800 seconds); optionally use the configured local CLIP model. Candidate search removes overlapping temporal windows before limiting each recording to 12 hits; the global 500-hit cap prioritizes the strongest distinct candidate from each recording before repeat candidates. Single-source search applies the trimmed window before ranking. Text and embedding evidence are calibrated and repeated sources and nearby shots are discounted. The planner selects frame-aligned, non-overlapping source windows, capped at 100 shots and the requested duration. It may produce a shorter montage if indexed material is insufficient.

Review the proposed order, remove unwanted shots, move shots up or down, and explicitly create an independent sequence. Optional source audio creates aligned linked audio clips; otherwise embedded audio is suppressed. The sequence uses the active canvas and frame rate with default tracks and clean source footage, not effects from existing timeline instances. Source identity is rechecked at publication. Project count and serialized size are checked on a detached model before publishing, and creation marks the project dirty. Original sequences and media remain untouched.

Visual sampling is approximate; no guarantee of comprehensive subject coverage or narrative continuity. This is query-driven montage construction, not generative script-to-video editing.

## Animated zoom safety

Auto-reframe preserves authored zoom and other non-position animation. It retains zoom boundaries and interior Bezier extrema, then bounds both ends of each generated linear position segment by the minimum available pan room over that entire interval. This covers eased interpolation, Hold jumps and subframe extrema, not just the quarter-second subject samples. It may deliberately reduce pan near rapid zoom changes to avoid introducing canvas edges. If zoom itself exposes the canvas even at zero pan, or required keys exceed the remaining project key budget, no reframe is committed. Existing clip rotation is not compensated.

## Qualification

Run on Windows:

    dotnet run --project tests/PlaybackEffectsChecks -p:BundleFFmpeg=false

Registered checks cover animated zoom envelope safety at every supported frame rate, narrow subframe Bezier dips, Hold jumps and impossible zoom/key budgets, plus fractional-rate frame-plan idempotence, linked-source snapshot invalidation, candidate deduplication, coverage union, tracking-window clock, plus trimmed source coordinates, mixed-speaker timing, VAD coverage, transcript evidence, ranking, overlap suppression, multi-source diversity, exact frame budgets, original timeline preservation, linked audio alignment, stale recordings, foreground anchor geometry and deterministic 480-candidate planning. They have not been executed in this environment.

Manual qualification:
- Trimmed two-speaker recording, partial VAD rejection, cancelled analysis and overlapping file pickers.
- Actual CLIP inference, cached tags, stale index, no-hit and over-limit selections.
- Montage from several videos at fractional frame rates; reordering, deletion, optional linked audio, save/reopen, export and preservation of the original sequence.
- Automatic reframing with the trusted model on a moving subject in a portrait sequence; multi-subject, occluded or lost tracks, existing animated positions, source replacement during tracking, and undo.
- Realistic footage playback responsiveness, cancellation and resource admission.

Windows build, runtime, actual model inference and performance qualification are outstanding. No CI workflow is added.
