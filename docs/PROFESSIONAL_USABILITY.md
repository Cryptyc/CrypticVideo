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
