# PR 12 — Advanced keyframe animation

## Graph and viewer workflow

Open Keyframe animation on a selected clip. The value graph has independent outgoing and incoming cubic controls in both time and value. Temporal controls are ordered within the segment so the time coordinate is monotonic. Alt permits selecting a square handle that overlaps a diamond. The velocity graph edits the two endpoint slopes of custom cubic segments; its signed units are property units per second. Ctrl+wheel zooms at the pointer, Ctrl+Shift+wheel pans, and Fit graph resets the time range.

The spatial graph shows Position X/Y paths and allows matched-time pairs to be dragged together. The viewer toolbar Motion path mode overlays the same path on the letterboxed sequence image using the same position reference as Transform mode; use + Transform keys to create paired points. It is non-exporting, disables competing transform/mask hit testing, and supports a single undo step per drag.

Select multiple dope-sheet keys and apply interpolation together. Volume-key changes in graph/dope-sheet/timeline/preset edits are planned at absolute sequence time for all linked clips; locked, out-of-range or colliding companions reject the edit. Curve paste prevalidates all linked targets and preserves relative subframe timing at one sequence-time anchor. Static volume sliders also check linked locks.

Seven built-in presets refuse to overwrite an animated lane. Save clip animation as preset captures all clip property curves to a bounded, atomically saved local AnimationPresets.json library, with apply and delete actions. Applying a custom preset scales key times to the target clip duration/frame rate; incompatible lanes or quantized collisions are rejected.

## Effect parameters

For each existing automatable video stack amount/secondary parameter with at least two keys, expand Edit parameter curve. Pick an outgoing segment, choose interpolation, drag the custom cubic handles or adjust their sliders, and Apply curve. Effect controls use ordered normalized value handles at fixed temporal positions, so interpolation remains within its authored endpoint appearance basis and software blend expressions avoid an expensive per-pixel root solver. This preserves the existing multi-parameter endpoint-rendering architecture rather than changing blur/kernel semantics. Custom stack cubics retain their exact subcurve on trim; source/static-only audio and other unsupported parameters are not made animatable.

## Rendering

Clip curves invert the monotonic temporal cubic using bisection in managed evaluation and FFmpeg root() for non-default temporal controls. Default temporal controls keep the direct polynomial. Exact parametric trimming restricts both coordinates and normalizes the resulting subsegment, including legacy easing. Inserting an evaluated key splits the segment without changing its shape. Clip key identity uses microsecond slots; project format 29 protects older readers from silently repairing away new interpolation. Pixel-evaluated adjustment and effect blends cache a time-dependent weight per expression/plane/slice instead of solving cubic timing per pixel. Native export parity sampling includes interior and extrema samples. Project DTOs, history, clipboard, templates and reusable presets retain controls; old records default to the old timing and easing. Native GPU constants use the shared managed evaluator, without an ABI change.

## Local validation

Run:
```powershell
dotnet run -c Debug --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj
```

The expanded managed contracts cover cubic endpoints, slopes, nonuniform temporal controls and trim, persistence, snapshot restore, dense keys, clipboard, user preset fitting, linked absolute-time edits and rollback, and custom stack curves.

Independent libavutil expression test on FFmpeg 7.1.5: 7,992 non-endpoint samples across eight ordered time-control pairs including degenerate extremes, with repeated root expressions. Maximum absolute error versus 48-step independent bisection: 3.67e-12 value units. A separate 41-frame 4×4 FFmpeg blend fixture for the temporal curve matched the reference within 0.995 luma code values. Neither independently executed fixture is a compiled application or full native pixel-parity test.

An opt-in regression invokes the production C# expression builders for a temporal clip curve and a custom stack curve, and checks 123 generated blend frames (all luma pixels):
```powershell
dotnet run -c Debug --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj -- --advanced-keyframe-smoke C:\\path\\to\\ffmpeg.exe
```
This managed harness has been added but has not been executed in the available environment.

Manual Windows acceptance remains required: build the application and harness; test curve/velocity/pan/zoom gestures, preview path hit testing, linked locked and offset clips, undo/redo, persistence and presets, and compare native GPU and bundled FFmpeg preview/export at 23.976/29.97/59.94/120 fps including trimmed curves and parameter effects. No CI workflows introduced.


## P1 review evidence

Independent FFmpeg 7.1.5 synthetic 640×360, 5-frame blend with a temporal root: one-thread uncached 6.861s, cached 0.503s; four-thread uncached 3.201s, cached 0.178s. All four outputs share the same SHA-256 digest. A separate 10-bit YUVA geq alpha test also produced byte-identical cached/uncached output. These are expression-level tests, not application benchmarks. Managed tests and Windows/native hardware qualification remain unexecuted.

## Second P1 review follow-up

Key removal uses the same microsecond identity as insertion and validation. Evaluated insertion and ordinary value edits share a plan-first operation; linked clips independently subdivide their own curves at the same sequence timestamp. The velocity graph includes finite endpoint limits and freezes its vertical range during a gesture. Motion template preview, application and custom-template saving scale effective bounded control points and preserve proportional subframe times; collisions are rejected, not discarded. The managed contracts now include adjacent identity slots, independently trimmed linked insertion, transform-control curve preservation, template strength/dense timing and endpoint velocity. Windows qualification remains outstanding.

Dense curves use a balanced FFmpeg segment decision tree instead of linear nesting; standalone animated audio decode uses a temporary filter option file to avoid Windows command-line limits. A regression checks bounded expression nesting at the maximum 2,048 keys.

Follow-up review additionally rejects aliased linked slots after fractional-time offsets, aligns exact Hold boundaries between native/FFmpeg evaluation, and plans multi-axis viewer transform changes before mutating any axis. Tests cover alias rejection, exact Hold boundary and atomic key-limit failure.
