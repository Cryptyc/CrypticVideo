# Advanced Inspector & Keyframe Workflow

The **Effects & Properties** inspector now has a multi-lane keyframe dope
sheet, multi-selection movement, typed curve copying, persistent effect
groups, and animated/static property indicators. These use existing clip
data, clip snapshot undo/redo, project serialization and preview refresh.
No separate graphics or render backend is introduced.

## Animation dope sheet

Open **Keyframe animation** in the inspector (expanded by default). All
applicable clip properties are displayed in parallel lanes: Rotation,
Zoom, Position X, Position Y, Volume and Adjustment strength.

- **Click** a diamond to select it and seek to its frame.
- **Ctrl/Shift-click** additional diamonds to build a selection across
  multiple lanes. **Ctrl+A** selects all visible keyframes.
- **Drag** any selected diamond horizontally to shift the selected set by
  whole sequence frames, preserving easing and relative spacing. The batch
  clamps to clip boundaries and stops at unselected keys on the same
  property. A drag is one existing timeline undo step.
- **Left/Right** nudges all selected keys by one sequence frame;
  **Shift+Left/Right** nudges by 10 frames, stopping at neighbours.
- **Up/Down** adjusts all selected values by 1% of each property's
  allowed range; **Shift+Up/Down** adjusts by 10% per press, preserving
  their times and easing. Each nudge is one undo step.
- **Delete** / **Delete selected** removes all selected keys in one undo
  operation. **Select all** provides a mouse alternative to Ctrl+A.
- The existing property-specific **curve graph**, click-to-seek,
  double-click-to-add, easing editor, and per-property add/remove/jump
  buttons remain available.

## Copy and paste a curve

Select an animated property and choose **Copy curve**. Change the
selected clip or the property, position the playhead, then choose
**Paste curve**. The first copied key is anchored to the destination
playhead; the original spacing, values and outgoing easing survive.
The destination property's previous curve is replaced as one undo step.

Supported targets are the **same property** or **Position X ↔ Position Y**.
Other property pairs are intentionally rejected rather than silently
changing scale/units. The paste is rejected if its keys would leave the
destination clip or collide after frame quantisation. Volume curves are
prevalidated and applied together to linked audio/video companions; an
invalid companion prevents a partial edit.

Curve copying is an **in-memory inspector clipboard**, independent of the
system text/media clipboard. It remains available when switching clips
during a session, but is not saved in project files.

## Static, animated and keyed indicators

Animatable controls display:
- **STATIC** — no animation points on this property.
- **◇ ANIMATED** — curve exists and the playhead is between/away from keys.
- **◆ KEYED** — an animation point exists at the current playhead frame.

The ordered effect stack likewise labels parameter panels as
**STATIC** or **ANIMATED (N keys)**; both labels only reflect model
state and cannot generate keyframes during inspector refresh.

## Grouped effect sections

Under **Effect stack**, select two or more adjacent, currently
ungrouped filter rows using **Select**, then choose **Group selected**.
The resulting group persists in the clip, save file, undo history,
splits, duplicates and reusable presets, and includes:

- A collapsible expander whose state is remembered in the inspector.
- An editable group name.
- **Bypass group** / **Restore group**: store each member's original
  enabled state, turn every member off, then restore the exact prior
  mixture of individually enabled and disabled effects.
- Whole-group **↑/↓** ordering (moves past another group as a unit).
- **Ungroup** or **Ungroup selected** without deleting any effects.
- **Select group** for the member selection toolbar.

Individual effect order buttons are disabled while grouped, preventing
an accidental split. Editing parameter values within a bypassed group is
also disabled until the group is restored. Rendering/export sees ordinary
ordered stack filters with their existing `Enabled` flags — no custom
group-specific GPU or FFmpeg filters are needed.

Older projects without grouping metadata keep the same effect ordering
and remain valid.

## Local regression checks (no CI)

From the repository root:

```powershell
dotnet run -c Debug --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj
```

The existing headless harness now includes **18** checks in total,
including 6 new scenarios for multi-key time/value editing, neighbour collision
boundaries, compatible/incompatible curve paste, effect group bypass
roundtripping and grouped ordering/undo/redo.

## Manual Windows acceptance matrix

1. Place keyframes on Rotation, Zoom and Position X at a 59.94/60fps
   playhead; select one key from each lane and drag 20 frames right.
   Verify all shift together, easing is intact, and one Ctrl+Z restores
   the original positions.
2. Try dragging keys through an unselected neighbour on the same lane.
   The group must stop before that key, not delete it or change its value.
   Repeat beyond the clip start/end and against a locked track.
3. Use Ctrl+A and Delete on the dope sheet; undo and redo. Confirm only
   the selected clip's eligible animation is affected.
4. Copy a Position X curve to Position Y on another clip. Verify the
   first key lands on the playhead, remaining keys retain spacing and
   easing, and save/reopen/export match preview.
5. Attempt incompatible Rotation → Zoom paste and a paste whose last
   point falls after clip end. Neither should change the model.
6. Copy/paste a Volume curve between linked video/audio. If one partner
   cannot fit the curve, neither is modified.
7. With a selected clip, move the playhead onto and off a keyframe.
   Confirm STATIC / ◇ ANIMATED / ◆ KEYED values update without
   creating an unwanted history entry.
8. Select two adjacent stack filters, group and rename them. Disable
   one filter before group bypass; on restore, the original mixed
   enabled states must return exactly. Compare export to preview.
9. Move a whole group up/down next to another group, undo, redo and
   save/reopen. Verify the order, member identity and bypass status.
10. Search effects while groups are collapsed, then clear the search.
    Original expander state and selected effect values should survive.
11. Verify GPU FX/native and FFmpeg software preview paths reflect
    grouped bypass/restore, including changes while playback is active.
12. Open an older ungrouped project and confirm its effects, animation,
    masks and transitions remain unchanged.

The headless tests require .NET 10. Real Avalonia interaction, FFmpeg
filter output, export, GPU fallback and long-running UI reliability
still require a Windows workstation; no CI or new build checks are added.
