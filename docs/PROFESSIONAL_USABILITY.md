# PR 19 — Professional usability

- Ctrl+Shift+P opens a searchable command palette (the shortcut can be remapped). Existing actions retain their edit/undo implementation.
- File > Recent projects stores up to 15 successful opens/saves locally; missing projects remain visible and Browse can relocate them. Clear removes history, not files.
- Options > Find sequence searches project timelines without opening another project.
- Activity at the bottom of the editor exposes a snapshot of preview/cache state and the last 100 distinct consecutive editor messages. Select and copy text using normal text shortcuts. It is session-local, not a persistent log.
- Floating panels use the same keyboard routing as the main window and detached timeline. Text, list, numeric, and keyframe controls keep their local keyboard operations.
- Inspector numeric fields support Escape to discard uncommitted input and expose range/reset information and accessible names.
- Workspace layout save/delete only publishes the in-memory list after successful persistence.

## Windows qualification (not yet executed)
Build with `dotnet build -p:BundleFFmpeg=false` and run `dotnet run --project tests/PlaybackEffectsChecks`. On Windows with real media, verify dirty-project confirmation for recent/open, cancel/recovery, missing paths, layout persistence failures, local editing keys in docked and floated controls, remapped command palette shortcut, timeline actions/undo, sequence switching, effect field Escape/Enter/reset, and cache off/ready/failed status. Verify keyboard-only and screen-reader operation at narrow widths and on multiple monitors.

## Completion pass
- The palette supports persistent favourites and recently invoked palette commands. Search results retain selection where possible; keyboard navigation works from the search field and list.
- Workspace restoration defaults on, can be disabled in Workspace Layouts, and saves the last layout only on accepted application shutdown. Project-specific saved dock geometry takes precedence when a project is opened. Window positions are not persisted.
- Activity is a singleton modeless live window with one-second updates, severity filtering for explicitly tagged errors, and direct links to existing pre-render management, GPU diagnostics, resource jobs, validation, recovery and local diagnostic export. History updates pause while the report has keyboard focus so copying is not disrupted.
- Common effect stack, grading and mixer sliders have explicit numeric entry, range hints and accessible names. VST3 normalized values reject NaN, infinity and out-of-range values for both static writes and automation keys. Existing edit transactions and locks remain authoritative.
- Toolbar shortcut hints refresh when bindings are changed; workspace/sequence and command controls have accessible names.
- Tests extend pure contract coverage for preference normalization, favourite/recency order, activity severity and finite bounded numeric input. Windows UI and assistive-technology checks are still required.

The numeric-entry pattern also covers keying, mask settings, stabilisation (commit-on-release retained), constant speed staging, title and shape properties, composition preview position and curve handles. The application and workspace toolbars scroll horizontally at narrow widths rather than clipping commands.

## P1 remediation
- Numeric fields carry a model/sequence/clip identity, reject stale or detached rows, and explicitly dispatch typed values even if equal to the slider display. Model-backed fields read their accepted value back after edits; staged speed and curve values remain local until Apply.
- All project replacement paths revalidate identity, path, revision, pending edits and shutdown under import/save gates. Startup recovery uses the same final check.
- Workspace restore fits side widths and timeline height to current client DIPs; startup layout failure falls back without blocking recovery.

Additional contract coverage verifies a replacement lease rejects changed project identity, path, revision, pending edits and shutdown; numeric targets distinguish parameter identity as well as project/sequence/clip. Small-display and standard-display workspace fits are checked independently of Avalonia.

The follow-up audit also migrated New from Template to the replacement lease and preserves recovery input files until the successful replacement has been applied.
