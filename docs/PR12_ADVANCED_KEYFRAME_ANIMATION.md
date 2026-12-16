# PR 12 — Advanced keyframe animation

## Inspector workflow

Choose a clip and open **Keyframe animation**. The graph selector switches between:

- **Value graph:** select a key at the playhead, choose Custom Bézier, and drag either square handle of its outgoing segment vertically. The ordinary diamond still edits time and value. Handles use fixed one-third and two-third time positions and independent value offsets; arbitrary horizontal time handles are not implemented.
- **Velocity graph:** signed property units per clip second, derived from the same polynomial. Click to seek; hold jumps have no finite velocity and the display shows zero between keys. This view is read-only.
- **Spatial motion path:** clip-local transform coordinates, with yellow points for matching-time Position X/Y keys. Drag a paired point to adjust both values in one edit. Red indicates the current playhead position. The view is not a video-overlay editor and unpaired keys are edited using the value graph.

The multi-lane dope sheet supports batch interpolation, in addition to selection, translation, deletion and value nudging. The seven built-in animation presets use frame-aligned clip-local keys and refuse to overwrite any animated target lane. They do not alter existing static properties or unrelated lanes.

## Rendering and data contract

Custom Bézier is an outgoing clip-key mode. The two normalized control offsets are stored on the earlier key and bounded to the property range. The cubic is evaluated with a linear time parameter, so editable value handles, exact derivatives and exact cubic subsegments use the same polynomial. The native GPU compositor obtains per-frame values through the existing managed ClipKeyframeMath evaluator; software preview/export uses the equivalent FFmpeg polynomial expression. No shader ABI changes. The old easing modes retain their definitions. Custom cubic is intentionally not a stack-effect or transition easing mode.

The project DTO, immutable keyframe records, timeline snapshots, curve clipboard and motion templates retain control values. Existing files default to zero offsets and their old interpolation. Trimming custom cubic segments preserves their exact polynomial with a new endpoint derivative pair (except if boundaries collide in the existing project key slot). Legacy eased trim behavior remains a bounded sampled approximation.

## Qualification

Run from the repository root:

```powershell
dotnet run -c Debug --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj
```

The new contracts cover endpoints, midpoint, derivative, cropped values at 60fps, dense-key retention, old JSON defaults, snapshot/DTO restoration, curve paste, batch easing, preset collision rejection and software expression identity.

Manual Windows acceptance:
1. Apply a diagonal preset to a video clip. Switch between graph modes, drag a paired motion point, then undo/redo.
2. Set an asymmetric cubic on Rotation or Zoom, drag both controls and scrub, seek, play continuously, trim and split at noninteger seconds. Compare the original and cropped frames.
3. Change one handle while playback is active. Confirm cached previews update; compare native GPU preview/export to software preview/export at both endpoints and interior samples.
4. Repeat at 23.976, 29.97, 59.94 and 120fps. Save/reopen and copy curves between clips. Check locked tracks and linked audio/video.
5. Verify older projects, title templates and stack-effect automation still render correctly.

Not qualified by this change: actual Windows build, UI interaction, device rendering, GPU/FFmpeg frame-pixel parity, linked-volume gesture behavior, arbitrary temporal handles, editable velocity graph, user-defined standalone clip presets and effect-parameter curves. No CI workflows are added.
