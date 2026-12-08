# PR 13 — Global resource management

Finite helper processes share weighted CPU and disk admission, with visible,
normal, low and idle priorities. CPU capacity scales with the machine (3–8
units); disk capacity is three concurrent work units. These are admission
weights, not OS-enforced CPU percentages or disk bandwidth quotas. All non-visible
work leaves one unit of each budget available for visible requests, with separate
accounting for visible work. Normal jobs waiting two seconds behind only visible
work get the next suitable admission rather than starving. Interactive
audio and preview remain outside the wait queue. Low/idle admission waits for
750 ms of inactivity; existing GPU admission continues to preempt cache/proxy
attempts. Explicit exports and user-requested analyses are not automatically
cancelled on playback. Project replacement cancels existing project-operation
tokens and resets the proxy queue without deleting reusable cached media.
Export jobs own immutable snapshots and are not cancelled by a project swap.

GPU leases precede global process leases; no global lease is held across a
nested process launch. Scheduled process disposal releases its lease after
process exit; scheduled callers await disposal before staging-file cleanup and
outer lease release. The existing Windows kill-on-close job object remains responsible
for crash cleanup.

Current limits: this is finite-process admission, not a universal CPU/GPU/disk
quota; native preview and VST3 worker resource use and arbitrary managed tasks
are not charged. Idle is available for future opportunistic indexing. There is
no user-facing task monitor in this change. Windows build, mixed workload
benchmarks and integration tests are required before merge.
