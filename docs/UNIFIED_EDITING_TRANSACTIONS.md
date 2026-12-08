# Unified editing transactions and project state (PR 12)

The existing active-sequence façade and source-media safeguards remain the
owners of mutable model data. Editing is UI-thread owned. Synchronous commands
use `TryTimelineEdit`; pointer and inspector gestures use BeginEdit/CommitEdit.
Both now validate at the commit boundary and share the same publication path.
An exception from a guarded UI action rolls back its pending timeline edit.
The commit validator checks sequence identity, layout, finite timing, unique
clip IDs and new media/nested-sequence references. Tool-specific lock, collision
and source range rules remain in their respective editing services.

ProjectEditState owns document/render revisions, dirty state and save
acknowledgement. Autosave skips open gestures; explicit save finishes a
debounced inspector edit or rejects an unfinished pointer edit. Clip collection
notifications no longer publish dirty state during an open timeline edit.
TimelineEditImpact describes old and new affected track/time ranges and
full-sequence changes. Markers, track locks and review metadata are document-only
when changed through the timeline publication path. The existing render
invalidation pipeline remains conservative for render-affecting edits.

History remains sequence-local and bounded, preserving source-replacement
compatibility checks. Adjacent snapshots share unchanged clip payloads and
restoration only removes, inserts, moves or replaces changed clips; unaffected
objects retain identity. Full snapshot indexes are retained for safe source
history pruning, and captures still scan the sequence. Source history, media
management and project-level actions keep their existing specialised policies.
This is an incremental consolidation, not an event-sourced project rewrite.

Manual regression checklist (Windows):
- Move/trim linked clips, add/delete tracks, paste multiple clips; undo and redo
  one step per command. Verify unaffected clips and selection remain correct.
- Edit effects while playing and scrub; verify current immutable render plans
  replace stale output and save/reopen preserves settings.
- Switch sequences, undo in each independently, replace a source and verify
  incompatible history remains pruned.
- Make a marker/review edit and verify dirty/save state without render revision
  churn. Save while another edit is pending and verify no incomplete snapshot.
- Exercise the opt-in PlaybackEffectsChecks console harness (new checks cover
  validation/rollback, no-op, old/new ranges, identity and save generations).
No CI workflow or build automation added.

Review hardening: rollback tolerates unserializable live clip data, invalidates
speculative render work without marking the document dirty, and history is
validated and advanced only after successful restoration. Explorer drops stage
probes before a synchronous batch transaction, pinning sequence/track identity.
Imported media intentionally remains in the library if placement is undone.
Close/replacement checks refuse an open gesture and recheck save completion.

P2 improvements: the ordinary Undo/Redo commands select the newest undo or
oldest redo across the sequence and source histories. Explicit source commands
respect that same ordering. History is count- and estimated-byte-bounded, with
conservative per-stack and project-wide limits. A blocked sequence chain can
be discarded with confirmation. Snapshot payloads compare detached nested
values before serializing; simple unchanged clips do not reserialize effects.
Save-point comparison hashes persisted content, excluding transport/navigation.
Affected-range cache promotion is limited to committed still frames; background
segments remain content-addressed and are revalidated by their existing planner.

Second static review: fixed a remaining direct write to the read-only render
revision in Render In Place, protected pre-render requests from speculative
normalization, added cross-domain eviction cutoffs and detached title shapes.
Selective still/manual-tile reuse is limited to simple local graphs, and all
ready manual tiles continue to be checked against fresh graph identities.

Final static checks also removed redundant sequence-settings revision publication
and added targeted still-cache and mixed source/timeline ordering regressions.
