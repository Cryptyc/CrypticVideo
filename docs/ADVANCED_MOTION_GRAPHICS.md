# PR 13 — Advanced motion graphics (initial layered implementation)

The motion-template browser now has an opt-in layered composition mode. Choose
whole text, words or grapheme clusters, layer stagger, entrance duration and
vertical travel. Select the **topmost** of the contiguous empty, visible and
unlocked video tracks needed by the preview, and insert at the playhead. Shapes,
lower-third panel and text become ordinary independent timeline clips, with
frame-aligned editable position keys and fades. The existing single-title mode
is unchanged. Add video tracks before opening the browser if needed.

Three starter templates demonstrate layered lower thirds, words and short
grapheme animation. Save customised templates to retain their composition
recipe; portable .crypticmotion v3 accepts older v1/v2 recipes. The layer clips
are ordinary editable title records; the project saves them and the existing
undo transaction inserts all layers together. Reapply a whole composition by
inserting it, not by applying it to a single selected title.

The browser uses a bounded small software preview of the layer plan. Timeline
rendering uses the existing transparent PNG source and native GPU compositor
where the existing admission criteria permit it; there is no new native text
rasteriser, vector shader, or HDR qualification in this change. A composition
has at most twelve layers and surrounding video can reduce native capacity.
More stages use existing software fallback. Layered captions are rejected
to avoid duplicate subtitle cues. Complex shaping/kerning across separately
rendered text units is not yet qualified. Each generated layer retains the full
source text for layout; changing text on a single layer does not propagate to
its siblings. A live grouped composition inspector and shared parameters,
arbitrary per-layer curves, exit animation, masks and native vector/text
rasterisation remain follow-up work.

Run the existing PlaybackEffectsChecks harness on Windows for model contracts,
then compare browser/timeline, GPU/software, save/reopen, undo and delivery
with ordinary and portrait sequences. No CI or workflows were added. Managed
compilation and hardware validation are not performed by this change.
