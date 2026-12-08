# Global resource management

The editor shares weighted CPU and disk admission for finite helper processes
and substantial managed I/O. The scheduler reserves one visible unit, tracks
active and waiting jobs by ID, completes only affected waiters and uses one
deadline timer for interaction cooldown, queue ageing and host sampling.
CPU capacity scales from 3–8 units and disk starts at 3 units. Fresh host
CPU/disk samples and GC memory-pressure signals reduce background concurrency;
existing jobs retain their leases. Heavy normal jobs remain admissible and
preview/audio streaming bypass the queue. These units are not OS quotas.
Low/idle work pauses admission during pressure or recent interaction.

View > Global Resource Jobs opens a modeless monitor. Renderer Diagnostics
also shows the same active and queued jobs, elapsed time, adaptive limits and
cancellation controls. Cancelling a managed job propagates its lease token;
scheduled helpers link that token to process execution and pipe reads.
The monitor cancels individual work units, not all stages of a larger job
that has already completed its current unit. Existing operation-level
cancellation controls still cancel the whole workflow.

Covered: normal/professional exports and encoder probes, metadata probes,
proxy encoding and portable copying, preview-cache renders, thumbnail and
waveform jobs, VST3 workers and audio stems, smart edit, caption transcription,
stabilisation, multicam sync, masking, dialogue/beat/colour analysis,
media conform/inspection, quality verification, duplicate and relink scans,
archive copies/checksums/compression, review packages, offline render
benchmarks and software fidelity comparisons. Live native GPU/video/audio
and interactive frame-timestamp probing remain deliberately unscheduled.
GPU admission remains separate; acquire it before any global lease. Never
nest scheduled leases, and release a completed encode before a later probe.

Helper execution deadlines begin after admission. Visible jobs default to
five minutes, other helpers to 24 hours, with shorter operation-specific
limits; Windows CPU/I/O inactivity for ten minutes triggers cancellation.
Termination retries are bounded; failed termination quarantines the process
and its reservation until a subsequent reap succeeds. The Windows job object
still provides process-tree cleanup on editor exit. Proxy generation sources
are reclaimed after the owning worker and cancellation callbacks finish.

Remaining boundaries: admission cannot enforce actual per-process CPU/VRAM
or disk bandwidth, detect all GPU hangs, or make arbitrary native calls or
uninterruptible filesystem operations cancellable. Native interactive work
must remain non-blocking. Pressure readings may be unavailable on some
machines. Windows compilation, regression execution and mixed-load runtime
benchmarks are required before merge.
