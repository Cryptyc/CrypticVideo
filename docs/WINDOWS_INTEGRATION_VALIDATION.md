# PR1 — Windows integration and regression validation

This is an opt-in local integration gate, not a CI workflow or a release
certification. It runs the existing production-path regression suites in
one reproducible checkout and retains all evidence. Node compositing and
OpenFX are outside this milestone.

## Run

Use a clean Git checkout on Windows x64, .NET 10 SDK, PowerShell 7.2+ x64,
Visual Studio 2022/2026 Desktop development with C++, and internet access
for the pinned FFmpeg and NuGet dependencies. Close the editor first.
From the root:

~~~powershell
pwsh -NoProfile -File scripts/Test-WindowsIntegration.ps1 -Profile short
pwsh -NoProfile -File scripts/Test-WindowsIntegration.ps1 -Profile extended -Hardware -RequireHardware
~~~

The default profile is standard. The first command includes native C++
and all seven native shader variants even without hardware. Both CLI
executables must report the pinned 9.0.2 release. The second
also requires real D3D11VA decoding, compositor smoke, the eight-scene
SDR fidelity matrix (eight reports, five distinct native and software
pixel comparisons per scene), native H.264/HEVC export using a tagged
Rec.709 fixture (no fallback), and the
Windows audio endpoint smoke. Run on a physical test system; native
encoding requires an eligible GPU/driver. A failed hardware check is a
failure, not a pass on fallback. The compositor smoke has a conditional
decoder-pool reuse branch; a skip is recorded as IncompleteCoverage and prevents the automated gate passing.
An optional trusted ONNX model and source video enable the existing
subject-isolation inference smoke via -SubjectModel and -SubjectVideo.
No model download is initiated by the runner itself.

Each invocation creates an isolated directory under the temporary folder
(or -ReportRoot), with Release binaries, native build, generated media,
stdout/stderr logs, stress JSON reports and GPU fidelity JSON. Keep
reports outside the Git checkout. The tracked Git revision is archived and
extracted into a fresh source directory; no existing build intermediates or
extracted SDK files are trusted. Existing pinned FFmpeg ZIPs may be copied,
but are reverified and extracted by the production installers. The script
checks original checkout identity before and after.
Allow substantial disk space and time, especially for long profiles.
Every stage starts suspended in a kill-on-close Windows job, and verifies zero
remaining job processes. A timeout, leaked descendant or oversized log aborts
the run; the helper drains its job first. A startup self-test exercises
argument quoting, descendant cleanup and timeout. Nested stress jobs retain
their existing checks; stress reports must also match the expected scenario
receipts, seed, round counts and zero remaining job processes. Build servers
and shared compilation are disabled to avoid persistent compiler processes.
Logs are capped by a 64 MiB per-stream watchdog (polling, not a strict byte cap).
This is process containment, not full machine isolation. Ctrl+C during a
native call may wait for its bounded deadline; killing the runner closes jobs.

report.json is replaced atomically after each stage. Passed, Failed,
Blocked, NotRun, TimedOut, CleanupFailed, LeakedProcesses, LogLimitExceeded,
and IncompleteCoverage are distinct. Interrupted
reports are incomplete; process exit zero alone is not release acceptance.
The final status AutomatedChecksPassedManualAcceptanceOutstanding means
only the attempted automated stages passed. Nonzero exit means a failed
or incomplete automated run. Without -Hardware the hardware stages are
explicitly NotRun. Hardware adapter/driver inventory and manual evidence
are to be recorded separately, using the same commit and report folder.

## Required manual acceptance — still outstanding

Use disposable media and projects. Record OS build, GPU/driver, CPU/RAM,
display HDR state, audio endpoint, FFmpeg version and plug-in/model
versions. Repeat the hardware run on supported NVIDIA, AMD and Intel
configurations, noting unsupported optional capabilities separately.
Keep machine-specific evidence; no unsupported feature can be marked
passed by observing a software fallback.

| Area | Required evidence and acceptance |
| --- | --- |
| GUI / persistence | Edit, undo/redo, autosave interruption, reopen, compare timeline and persisted state; no silent loss or stale frames. Include source replacement, transcript edits and generated search index invalidation. |
| 120-minute mixed-media soak | Use 4K/1080p, 23.976/29.97/59.94 fps, mixed audio sample rates, repeated seek/trim and nested sequences. Compare synchronized flash/click events at start, middle and end against source frame/sample timestamps. No accumulating drift; measure residual offset in frames/ms and distinguish fixed device latency. |
| GPU memory | Record dedicated/shared GPU bytes, budgets, process private bytes and handles at matched post-warm-up intervals, after close/reopen and pressure recovery. No sustained unbounded growth, no leaked helper processes. |
| Rendering | Capture software/native references at equal frame IDs; compare per-channel metrics and report tolerances from the fidelity suite, then test masks, effects, transforms and render-in-place invalidation. No stale generation or wrong frame. |
| Delivery | Verify ffprobe decoded frame counts against the rational timeline, audio duration/sample alignment, tags, cancellation and existing-output preservation for H.264/HEVC, CFR/fractional-rate and HDR. For 10-bit PQ/HLG use documented tagged ramps and reference values; see PR17 HDR docs. |
| Devices and external integrations | Verify real HDR confidence monitor and scopes, monitor change, controlled device removal/recovery, endpoint disconnect/reconnect, vendor VST3 including bus inserts and latency changes, WhisperX and actual visual/audio search inference. Record failures, fallback and supported configuration. |

The existing reliability stress suite covers deterministic persistence,
generation rejection, pressure handling and process cleanup. Its managed
GPU policy tests are not GPU hardware measurements. The new shader smoke
compiles the actual embedded compositor and scopes HLSL with the same
entry points, profiles and compile flags as production, without needing
a GPU. It does not prove driver creation or correct pixels.

## Current validation status

Windows compilation, native execution, shaders, full integration, and
hardware acceptance must be executed on Windows. No such result has
been observed in the implementation environment. Record the first run
and fix demonstrated integration regressions before merging or marking
the milestone accepted. Existing GitHub workflows remain disabled.
