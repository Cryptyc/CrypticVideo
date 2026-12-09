# PR4 — Persistent caching architecture

## Ownership and lifecycle

Timeline waveforms, single-frame thumbnails, filmstrip chunks and intelligent
media-search components now share one application-wide persistent derived-data
budget (1 GiB, at most 16,384 committed entries). Existing v3 search data is
kept in its original LocalAppData/CrypticVideo/MediaSearch/v3 directory;
new timeline products live in LocalAppData/CrypticVideo/DerivedCache/v1.
Both locations are disposable caches, never project-owned data.

A single exclusive publication lock serializes writers and eviction across
updated editor processes. Eviction considers only exactly named cache
entries and prefers least recently accessed data. The staging file is
flushed before same-directory atomic replacement; one bounded in-flight
staging payload may temporarily exceed the committed quota. A subsequent
publication removes abandoned staging files; legacy search temporary files
are only removed after 24 hours. Old application versions do not participate
in this lock and should not write the same cache concurrently.

Timeline products are raw BGRA frames or little-endian float peaks, not
serialized Avalonia objects. Keys include the actual decoder source path
(original or proxy), file size and UTC write timestamp, request type,
chunk/trim position, dimensions or waveform parameters, recording generation
and schema version.
The stored key digest and SHA-256 payload digest, strict lengths and finite
peak ranges reject corrupt or incompatible entries. Missing, corrupt or
inaccessible entries fall back to normal decoding. The source stamp is
rechecked after decoding and immediately before publication; both memory
and disk keys incorporate the project's media source generation. Existing
generation cancellation and UI-thread bitmap creation/disposal are preserved.

Production timeline jobs return decoded results without waiting for quota
enumeration, cross-process locking or disk flush. At most eight payloads
(under 4 MiB of retained envelope data) can await low-priority global
resource admission. Each has a five-second cancellation deadline; when
admission or storage is unavailable, publication is best-effort and may be
skipped. Oversized entries also bypass persistence. A staged publication is
validated before evicting unrelated entries to limit cancellation churn.

Fast filesystem stamps are not full content hashes: replacing a recording
with a different file of identical size and timestamp can evade detection.
External changes while an existing in-memory timeline entry is displayed
still rely on the application's media refresh/relink invalidation. Bump the
timeline schema/suffix when decoding or serialization semantics change.

Media-search JSONL components retain their existing independent headers,
payload validation, schema version, generated-transcript isolation and
resident-header limit. They now share the same disk budget and access-based
eviction as timeline products. Authored transcripts and other project
settings are unaffected.

Manual pre-render regions, render-in-place assets and proxy media retain
their existing dedicated budgets and ownership policies; they are not
evictable as ordinary source-derived entries. In-memory preview and GPU
allocations remain owned by the existing resource and renderer managers.

## Validation

Run the normal headless suite on the .NET 10 SDK:

    dotnet run --project tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj -c Release

The new test covers reopening, exact waveform and frame reuse, source and
trim identity, corrupt bytes, mixed-cache eviction, cancellation, stale
publication, concurrent owners, abandoned staging recovery, unrelated-file
protection, oversized entries, recording-generation changes, staged-write
cancellation, nonblocking publication and cache failure fallback. Real media and Windows UI behavior
still require a Windows integration run.
