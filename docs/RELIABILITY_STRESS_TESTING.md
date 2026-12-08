# PR 14 — Reliability and stress testing

The existing PlaybackEffectsChecks executable remains the ordinary regression suite.
This PR adds an opt-in, seeded, process-isolated reliability suite without enabling
GitHub Actions, installing third-party test frameworks or changing editor runtime defaults. Save checkpoints are per operation; recovery
copies are now staged and atomically published individually.

## Run on Windows (.NET 10 SDK)

From the repository root:

```powershell
dotnet build tests/PlaybackEffectsChecks -c Release -p:BundleFFmpeg=false
dotnet run --project tests/PlaybackEffectsChecks -c Release --no-build
dotnet run --project tests/PlaybackEffectsChecks -c Release --no-build -- --reliability-stress 142026 100
dotnet run --project tests/PlaybackEffectsChecks -c Release --no-build -- --reliability-stress 142027 500
```

The stress mode runs instead of the ordinary suite. Optional arguments are seed,
round count (1–10000), and report root. Defaults are 142026, 100 and the
CrypticVideo-reliability directory under the OS temporary directory. A unique
subdirectory is created for every invocation. GPU arbitration and actual helper
launches are capped at 40 iterations per invocation; save checkpoints occur every
10 rounds and at the final round. Larger soaks can exceed the five-minute
per-scenario watchdog; use multiple seeds and invocations rather than disabling
the watchdog. The seed reproduces generated inputs, not OS thread scheduling.

Each case is a separate process in a strict Windows kill-on-close job. Workers
wait for a startup gate before running tests, so no helper can launch before
assignment. Ctrl+C interrupts the current case; the runner drains the job and
checks that it has zero active processes. Unverified cleanup aborts the remaining
cases with a cleanup-failed status and an incomplete report. An abrupt parent
termination regression kills only the parent and verifies the descendant exits.
A failed or timed-out case is not counted as a pass. The overall exit code is
nonzero on any failure. report.json is atomically updated after every case;
Complete=false means the run did not finish. It records scenario status,
duration, exit code when available, environment, seed and log names.
Successful workers also log peak working set and cumulative managed allocation;
these are observations, not evidence of a leak or a portable performance gate.
Failed or interrupted editing/integration fixtures are retained under the report
directory. Successful fixtures are deleted. A hard-killed save may leave an
unpublished staging file; the test checks all published snapshots first and
then removes only abandoned files inside its disposable fixture.

## Automated scenarios

| Scenario | Assertions |
| --- | --- |
| resources | Concurrent mixed-priority jobs, saturated admission, cancellation/release races, pressure with spare capacity, recovery transitions, idempotent lease disposal, hard CPU/disk limits and zero outstanding jobs |
| audio-admission | Competing primary/replacement graphs, pressure refusal, cancellation races, waiting-primary priority and zero remaining graph cost |
| editing-persistence | Randomized transactional edits and injected failures, exact undo/redo snapshots, repeated project saves/reloads, cancellation at first write, flush, recovery copy and commit; hard-kill interruption at three checkpoints; readable primary/recovery copies and stale-save rejection |
| scrub-generations | Decoder read backpressure, retarget, retirement and cancellation; rejection of old playback and native generations |
| large-timeline-cache | 10,000 clips over a four-hour time domain, live multi-clip edits checked against linear queries, bounded cache capacity, pixel identity and stale cache rejection |
| gpu-admission | Export preemption, cancellation of queued cache work, no overlap before proxy cleanup, GPU memory-pressure hysteresis and recovery |
| helper-faults | Real subprocess stderr flooding, bounded error tail, nonzero exit, stalled helper monitor cancellation, process exit and released resources |
| runner-lifetime | Abruptly terminate a nested owner and verify its descendant exits before outer case cleanup |

All cases use production classes rather than replacement implementations.
No video fixtures, vendor VST3 plug-ins, GPU or audio device are required for
the stress mode. GPU and audio admission tests are managed policy tests, not
hardware rendering or audio endpoint tests.

## Generated-media integration session (optional)

Set `CRYPTICVIDEO_FFMPEG_DIR` to the supported FFmpeg directory, or put
ffmpeg.exe and ffprobe.exe in PATH. The integration run fails explicitly if
the tools are missing; it never silently counts unavailable coverage as a pass.

```powershell
dotnet run --project tests/PlaybackEffectsChecks -c Release --no-build -- --reliability-integration 142026 20
dotnet run --project tests/PlaybackEffectsChecks -c Release --no-build -- --reliability-integration 142027 100
```

This is a distinct, process-isolated scenario with a 30-minute watchdog.
It creates two moving video fixtures, alternates between saved projects,
decodes independent stills and cancels live FFmpeg bursts after a decoded
frame, compares RGB output, runs bounded software playback, drains retired
generations, edits/undoes/redoes and saves, creates a valid export and
cancels further exports after encoder progress, verifies the completed
output and staging cleanup, handles missing/corrupt media, checks admission
balances and restores a deliberately corrupted project via the recovery journal.
The seed reproduces seek choices. Project switches are headless document
reloads, not Avalonia window automation. The generated sources are silent
so the suite can run without an audio device. This is not a two-hour
continuous playback, device-loss or vendor VST3 test.

## Real media and hardware acceptance matrix

Run the existing opt-in checks separately with the supported FFmpeg binaries.
Use copies of test media and disposable projects, not originals.

```powershell
dotnet run --project tests/PlaybackEffectsChecks -c Release --no-build -- --vst3-stream-smoke
dotnet run --project tests/PlaybackEffectsChecks -c Release --no-build -- --audio-stream-integration
dotnet run --project tests/PlaybackEffectsChecks -c Release --no-build -- --audio-device-smoke
dotnet run --project tests/PlaybackEffectsChecks -c Release --no-build -- --scrub-smoke "C:\Videos\sample.mp4"
dotnet run --project tests/PlaybackEffectsChecks -c Release --no-build -- --trim-smoke "C:\Videos\sample.mp4"
dotnet run --project tests/PlaybackEffectsChecks -c Release --no-build -- --cache-worker-smoke "C:\Videos\sample.mp4"
```

Record app commit, OS, GPU/driver, RAM, codec, sequence settings, device and
plug-in versions. Capture DiagnosticsLog output and stress report directories.
For a release candidate additionally exercise the following manual cases:

| Exercise | Expected result |
| --- | --- |
| 30–120 minute mixed 4K/1080p timeline, repeated play/pause/seek, trim loops and live parameter changes | No freeze, stale picture, persistent audio offset or unbounded growth after warm-up |
| Repeated open/close/reopen of large projects while proxy/cache/export work is active | Old generations do not publish; cancelled helpers terminate and new projects remain editable |
| GPU device removal/driver reset and software fallback (controlled test system only) | Editor remains usable or reports failure explicitly; no repeated recovery loop |
| Audio device disconnect/reconnect, third-party VST3 crash/hang and plug-in latency change | Explicit recovery or bounded failure; no stuck audio callback, silent time shift or orphan workers |
| Offline media, changed source, corrupt project copy, disk-full/read-only destination | Clear errors; prior good project and source media remain intact |
| Cancel export and proxy generation at multiple phases; repeat start/cancel cycles | No invalid output promoted; staging and helper resources released |
| Kill editor during autosave/export, reopen disposable project | Recoverable last good project; no corrupt file replaces valid snapshot, no orphan FFmpeg processes |

Use Task Manager or Process Explorer to sample private bytes, handle count,
child processes and GPU memory after warm-up and after each repeated cycle.
Compare equivalent workloads and investigate a persistent upward trend rather
than enforcing hardware-specific absolute memory or FPS limits. Record failure
reproduction steps, seed, logs, expected vs actual behaviour and whether a
restart was necessary. A passing managed run does not substitute for the
Windows, native GPU, FFmpeg and vendor plug-in matrix.

## Validation status

The new suite must be compiled and executed on a Windows machine with the
.NET 10 SDK. No compile, execution, native or hardware result is claimed by this implementation.
The Windows job containment and checkpoint tests must also be run locally.
