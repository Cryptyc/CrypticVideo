using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

public sealed record ManualPrerenderRange(int FirstFrame, int EndFrame,
    SequenceFrameRate Rate, int Width, int Height)
{
    internal int FirstTile => FirstFrame / BackgroundPreviewCache.SegmentFrames;
    internal int LastTile => (EndFrame - 1) / BackgroundPreviewCache.SegmentFrames;
    internal IEnumerable<int> Tiles => Enumerable.Range(FirstTile, LastTile - FirstTile + 1);

    internal static ManualPrerenderRange Create(double start, double end,
        double duration, SequenceFrameRate rate, int handles, int width)
    {
        var fps = rate.Value;
        if (!double.IsFinite(start) || !double.IsFinite(end) ||
            !double.IsFinite(duration) || !double.IsFinite(fps) || fps <= 0 ||
            start < 0 || end <= start || duration <= 0 || end > duration + 1e-6 ||
            duration * fps >= int.MaxValue - 1000 || handles is < 0 or > 600 ||
            width is not (960 or 1920 or 3840))
            throw new ArgumentException("Enter a valid timeline range, quality and 0–600 handle frames.");
        var total = SequenceTimecode.VideoFrameCount(duration, rate);
        var first = Math.Clamp((int)Math.Floor(start * fps + .0001) - handles, 0, total - 1);
        var last = Math.Clamp(SequenceTimecode.VideoFrameCount(end, rate) + handles, first + 1, total);
        var range = new ManualPrerenderRange(first, last, rate, width, width * 9 / 16);
        if (range.LastTile - range.FirstTile + 1 > 32)
            throw new ArgumentException("Render at most 32 cache tiles at a time. Choose a shorter range.");
        return range;
    }

    internal const int MaximumRegions = 8;
    internal const int MaximumTotalTiles = 64;

    internal static bool Overlaps(ManualPrerenderRange a, ManualPrerenderRange b) =>
        a.FirstTile <= b.LastTile && b.FirstTile <= a.LastTile;

    internal static ManualPrerenderRange[] Normalize(IEnumerable<ManualPrerenderRange>? ranges,
        double duration, SequenceFrameRate rate)
    {
        var result = new List<ManualPrerenderRange>();
        if (!double.IsFinite(duration) || duration <= 0 || rate is null ||
            !double.IsFinite(rate.Value) || rate.Value <= 0 || duration * rate.Value >= int.MaxValue - 1000)
            return result.ToArray();
        var total = SequenceTimecode.VideoFrameCount(duration, rate);
        var tiles = 0;
        foreach (var range in ranges ?? Array.Empty<ManualPrerenderRange>())
        {
            if (range is null || !Equals(range.Rate, rate) || range.FirstFrame < 0 ||
                range.FirstFrame >= total || range.EndFrame <= range.FirstFrame ||
                range.Width is not (960 or 1920 or 3840) || range.Height != range.Width * 9 / 16)
                continue;
            var bounded = range with { EndFrame = Math.Min(range.EndFrame, total) };
            var count = bounded.LastTile - bounded.FirstTile + 1;
            if (count > 32 || tiles + count > MaximumTotalTiles ||
                result.Any(r => Overlaps(r, bounded))) continue;
            result.Add(bounded);
            tiles += count;
            if (result.Count == MaximumRegions) break;
        }
        return result.OrderBy(r => r.FirstFrame).ToArray();
    }

    internal bool ContainsTile(int index, SequenceFrameRate rate) =>
        Equals(Rate, rate) && index >= FirstTile && index <= LastTile;
}

internal enum PreviewCacheState { Queued, Rendering, Ready, Failed }
internal sealed record PreviewCacheRange(double Start, double End, PreviewCacheState State);

/// <summary>
/// Content-addressed, disk-backed lossless composite preview. Every segment's
/// identity is derived from its exact visual filter graph, FFmpeg input seeks,
/// chosen proxies and source file timestamps/sizes, not the global edit
/// revision. An edit to another portion of the timeline therefore preserves
/// unrelated rendered segments, including across application restarts.
///
/// One low-priority FFmpeg process at a time pre-renders segments around the
/// playhead. Finished files are atomically published; incomplete files are
/// never playable. The foreground player may read a segment at any time.
/// </summary>
internal sealed class BackgroundPreviewCache : IDisposable
{
    public const int SegmentFrames = 180; // Six seconds at 30 FPS.
    private const int MaxKnownSegments = 80;
    private const string FingerprintVersion = "cv-composite-bgra-ffv1-v2";

    internal sealed record Segment(int StartFrame, int FrameCount, SequenceFrameRate Rate,
        string Key, string FilePath, RenderSequence Slice, string Graph,
        bool Manual = false, int Width = 960, int Height = 540)
    {
        internal IReadOnlyList<InputStamp> Inputs { get; init; } = Array.Empty<InputStamp>();
        internal string? ContentIdentity { get; init; }
        internal bool PreferNative { get; init; }
        internal bool NativePlayback { get; init; }
        internal bool HdrNativeInspection { get; init; }
        internal string? GraphIdentity { get; init; }
        internal long VerifiedAt { get; init; }
        public double Fps => Rate.Value;
        public double Start => StartFrame / (double)Fps;
        public double End => (StartFrame + FrameCount) / (double)Fps;
    }

    internal sealed record InputStamp(string Path, long Length, long WriteTicks)
    {
        internal static InputStamp Read(string path)
        {
            var file = new FileInfo(path);
            return new(path, file.Exists ? file.Length : -1,
                file.Exists ? file.LastWriteTimeUtc.Ticks : 0);
        }
    }

    // Immutable snapshots can be shared by a playback/scrub generation.
    // Cache descriptors weakly, rechecking only source metadata on hits.
    private readonly ConditionalWeakTable<RenderSequence,
        ConcurrentDictionary<(int Index, int Quality), Segment>> _descriptors = new();
    private readonly object _gate = new();
    private readonly object _diskGate = new();
    private readonly ConcurrentDictionary<string, (InputStamp Media, InputStamp Manifest)> _verifiedOutputs = new();
    private readonly Dictionary<int, Segment> _inspection = new();
    private readonly Dictionary<int, string> _planningFailures = new();
    private readonly Dictionary<string, string> _failureDetails = new(StringComparer.Ordinal);
    private readonly HashSet<string> _quarantined = new(StringComparer.Ordinal);
    private string? _captureFailure;
    private bool _clearing;
    private bool _manualMemoryPressure;
    // Hardware smoke must fail rather than silently qualify software fallback.
    internal bool RequireNativePrerender { get; init; }
    internal bool ManualMemoryPressure { get { lock (_gate) return _manualMemoryPressure; } }
    private bool _manualViewerBypass;
    private long _manualContentRevision;
    private readonly Dictionary<int, double> _manualTileSeconds = new();
    private const int ManualBatchSize = 4;
    private static readonly TimeSpan ContentVerificationInterval = TimeSpan.FromSeconds(30);
    internal long ManualContentRevision { get { lock (_gate) return _manualContentRevision; } }
    internal static int ManualPlanningBudget(bool highMemoryPressure) => highMemoryPressure ? 0 : ManualBatchSize;
    internal double EstimatedManualTileSeconds(int width)
    {
        lock (_gate) return _manualTileSeconds.GetValueOrDefault(width);
    }

    private bool NeedsVerification(Segment segment) =>
        segment.VerifiedAt == 0 || Stopwatch.GetElapsedTime(segment.VerifiedAt) >= ContentVerificationInterval;

    internal bool ManualNeedsPlanning
    {
        get
        {
            lock (_gate)
            {
                if (_manualRanges.Length == 0 || _captureFailure is not null || !_enabled || _disposed)
                    return false;
                return _manualRanges.Any(manual => manual.Tiles.Any(i => !_planningFailures.ContainsKey(i) &&
                    (!_known.TryGetValue(i, out var tile) || !tile.Manual ||
                        NeedsVerification(tile) ||
                        manual.Width > 960 && (!_inspection.TryGetValue(i, out var inspection) ||
                            NeedsVerification(inspection)))));
            }
        }
    }

    internal void SetManualViewerBypass(bool bypass)
    {
        lock (_gate) _manualViewerBypass = bypass;
    }

    internal int ManualPlannedTileCount
    {
        get { lock (_gate) return _known.Values.Count(s => s.Manual); }
    }

    internal void SetManualMemoryPressure(bool pressured)
    {
        lock (_gate)
        {
            if (_disposed || _manualMemoryPressure == pressured) return;
            _manualMemoryPressure = pressured;
            if (pressured && _activeManual) CancelActiveLocked();
            if (!pressured && !SuspendedLocked()) Wake();
        }
    }

    private IEnumerable<Segment> KnownSegmentsLocked() => _known.Values.Concat(_inspection.Values);
    private bool CurrentSegmentLocked(Segment segment) =>
        (segment.Width > TimelinePreviewGraph.PreviewWidth ? _inspection : _known)
            .TryGetValue(segment.StartFrame / SegmentFrames, out var current) && current.Key == segment.Key;

    internal long ManualGeneration { get { lock (_gate) return _manualGeneration; } }
    internal string? ManualFailure
    {
        get
        {
            lock (_gate) return _captureFailure ?? _planningFailures.Values.FirstOrDefault() ??
                KnownSegmentsLocked().Where(s => s.Manual && _failed.Contains(s.Key))
                    .Select(s => _failureDetails.GetValueOrDefault(s.Key)).FirstOrDefault();
        }
    }

    internal void ReportManualPlanningFailure(long generation, string message)
    {
        lock (_gate)
        {
            if (_manualRanges.Length == 0 || generation != _manualGeneration || _disposed) return;
            _captureFailure = message;
            _pending.RemoveAll(s => s.Manual);
            if (_activeManual) CancelActiveLocked();
            foreach (var index in _known.Where(p => p.Value.Manual).Select(p => p.Key).ToArray())
                _known.Remove(index);
            _inspection.Clear();
        }
        NotifyChanged();
    }

    private void ClearManualPlanningLocked()
    {
        _inspection.Clear();
        _planningFailures.Clear();
        _captureFailure = null;
    }
    private readonly string _folder;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Task _worker;
    private List<Segment> _pending = new();
    private ManualPrerenderRange[] _manualRanges = Array.Empty<ManualPrerenderRange>();
    private long _manualGeneration;
    private bool _activeManual;
    // Compatibility for existing single-range callers and tests.
    internal ManualPrerenderRange? ManualRange { get { lock (_gate) return _manualRanges.FirstOrDefault(); } }
    internal IReadOnlyList<ManualPrerenderRange> ManualRanges
    { get { lock (_gate) return _manualRanges.ToArray(); } }

    internal sealed record RegionStatus(ManualPrerenderRange Range, int Ready,
        int Failed, int Rendering, int Total, string? Failure);

    private RegionStatus RegionStatusLocked(ManualPrerenderRange range)
    {
        int ready = 0, failed = 0, rendering = 0;
        string? failure = _captureFailure;
        foreach (var index in range.Tiles)
        {
            if (_captureFailure is not null || _planningFailures.TryGetValue(index, out var problem))
            {
                failed++;
                failure ??= _planningFailures.GetValueOrDefault(index);
                continue;
            }
            _known.TryGetValue(index, out var playback);
            _inspection.TryGetValue(index, out var inspection);
            if (playback is { Manual: true } && Ready(playback) &&
                (range.Width == 960 || inspection is not null && Ready(inspection)))
                ready++;
            else if (playback is not null && _failed.Contains(playback.Key) ||
                inspection is not null && _failed.Contains(inspection.Key))
            {
                failed++;
                failure ??= playback is not null ? _failureDetails.GetValueOrDefault(playback.Key) : null;
                failure ??= inspection is not null ? _failureDetails.GetValueOrDefault(inspection.Key) : null;
            }
            else if (_activeKey is not null &&
                (_activeKey == playback?.Key || _activeKey == inspection?.Key))
                rendering++;
        }
        return new(range, ready, failed, rendering, range.LastTile - range.FirstTile + 1, failure);
    }

    internal IReadOnlyList<RegionStatus> ManualRegionStatuses
    {
        get
        {
            lock (_gate)
            {
                QueueMissingManualLocked();
                return _manualRanges.Select(RegionStatusLocked).ToArray();
            }
        }
    }

    internal (int Ready, int Failed, int Total) ManualStatus
    {
        get
        {
            var regions = ManualRegionStatuses;
            return (regions.Sum(r => r.Ready), regions.Sum(r => r.Failed), regions.Sum(r => r.Total));
        }
    }

    internal void SetManualRange(ManualPrerenderRange? range) =>
        SetManualRanges(range is null ? Array.Empty<ManualPrerenderRange>() : new[] { range });

    internal void SetManualRanges(IEnumerable<ManualPrerenderRange> ranges,
        ManualPrerenderRange? retry = null)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var next = ranges.OrderBy(r => r.FirstFrame).ToArray();
            if (next.Length > ManualPrerenderRange.MaximumRegions ||
                next.Any(r => r.FirstFrame < 0 || r.EndFrame <= r.FirstFrame ||
                    r.Width is not (960 or 1920 or 3840) || r.Height != r.Width * 9 / 16 ||
                    r.LastTile - r.FirstTile + 1 > 32) ||
                next.Sum(r => r.LastTile - r.FirstTile + 1) > ManualPrerenderRange.MaximumTotalTiles ||
                next.Zip(next.Skip(1)).Any(p => ManualPrerenderRange.Overlaps(p.First, p.Second)))
                throw new ArgumentException("Pre-render regions must own distinct tiles and fit the region limits.");
            var retained = _manualRanges.Intersect(next).Where(r => r != retry)
                .SelectMany(r => r.Tiles).ToHashSet();
            _manualRanges = next;
            ++_manualGeneration;
            // Preserve independent regions, including their completed tiles
            // and in-flight jobs. Only removed/retried regions lose ownership.
            if (_activeManual && !retained.Contains(_activeTileIndex))
                CancelActiveLocked();
            _pending.RemoveAll(s => s.Manual && !retained.Contains(s.StartFrame / SegmentFrames));
            foreach (var index in _known.Where(p => p.Value.Manual && !retained.Contains(p.Key))
                .Select(p => p.Key).ToArray())
            {
                _failed.Remove(_known[index].Key);
                _failureDetails.Remove(_known[index].Key);
                _known.Remove(index);
            }
            foreach (var index in _inspection.Keys.Where(i => !retained.Contains(i)).ToArray())
            {
                _failed.Remove(_inspection[index].Key);
                _failureDetails.Remove(_inspection[index].Key);
                _inspection.Remove(index);
            }
            foreach (var index in _planningFailures.Keys.Where(i => !retained.Contains(i)).ToArray())
                _planningFailures.Remove(index);
            _captureFailure = null;
        }
        NotifyChanged();
    }

    // An edit withdraws outdated manual status immediately. The existing
    // debounced planner will rebuild only the current content identities.
    internal void InvalidateManualPlan(TimelineEditImpact? impact = null, SequenceFrameRate? rate = null)
    {
        lock (_gate)
        {
            if (_manualRanges.Length == 0 || _disposed) return;
            ++_manualGeneration;
            bool Affected(int tile)
            {
                if (impact is not { CanReuseStills: true } || rate is null) return true;
                var start = (double)tile * SegmentFrames / rate.Value;
                var end = ((double)tile + 1) * SegmentFrames / rate.Value;
                var margin = 1d / rate.Value;
                return impact.Ranges.Any(r => start-margin <= r.End && end+margin >= r.Start);
            }
            // Ready tiles are still checked against the fresh graph identity
            // at lookup. This only preserves unaffected ownership/planning.
            _captureFailure = null;
            if (_activeManual && Affected(_activeTileIndex)) CancelActiveLocked();
            _pending.RemoveAll(s => s.Manual && Affected(s.StartFrame / SegmentFrames));
            foreach (var index in _known.Where(p => p.Value.Manual && Affected(p.Key))
                .Select(p => p.Key).ToArray()) _known.Remove(index);
            foreach (var index in _inspection.Keys.Where(Affected).ToArray()) _inspection.Remove(index);
            foreach (var index in _planningFailures.Keys.Where(Affected).ToArray()) _planningFailures.Remove(index);
        }
        NotifyChanged();
    }
    private Dictionary<int, Segment> _known = new();
    private readonly HashSet<string> _failed = new(StringComparer.Ordinal);
    private CancellationTokenSource? _activeCancellation;
    private Task? _activeCancellationTask;

    // Called only under _gate. Mark cancelled immediately; callbacks run
    // outside both the cache and publication gates. Worker owns disposal.
    private void CancelActiveLocked()
    {
        if (_activeCancellation is { IsCancellationRequested: false } active)
            _activeCancellationTask = active.CancelAsync();
    }
    private Task? _activeTask;
    private string? _activeKey;
    private int _activeTileIndex = -1;
    private bool _foregroundBusy;
    private bool _gpuFirstPlayback;
    private bool _pressureThrottled;
    private long _clearVersion;
    private bool _enabled;
    private int _limitMb;
    private bool _disposed;
    private double _estimatedTileRenderSeconds;

    // Optional, internal test seam. The real FFmpeg job still runs when
    // this delegate returns, and cancellation is the real worker token.
    // Enables deterministic cancellation tests without racing process
    // startup on an unusually fast Windows machine.
    internal Func<Segment, CancellationToken, Task>? BeforeRenderAsync { get; set; }

    public event Action? Changed;

    public BackgroundPreviewCache(bool enabled = true, int limitMb = 2048,
        string? folder = null)
    {
        _folder = folder ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CrypticVideo", "render-cache");
        _limitMb = Math.Clamp(limitMb, 256, 16384);
        try
        {
            Directory.CreateDirectory(_folder);
            _enabled = enabled;
        }
        catch (IOException) { _enabled = false; }
        catch (UnauthorizedAccessException) { _enabled = false; }
        _worker = Task.Run(WorkerAsync);
        // Reopen a previous session within the configured budget without
        // blocking the window; abandoned partial files expire after one day.
        _ = Task.Run(Prune);
    }

    public bool Enabled { get { lock (_gate) return _enabled && !_disposed; } }
    public int LimitMb { get { lock (_gate) return _limitMb; } }
    /// <summary>EWMA of successfully completed FFV1 tile jobs, including
    /// process startup. Read while planning a future tile; never block the
    /// viewer or use this value to create an additional render worker.</summary>
    internal double EstimatedTileRenderSeconds
    {
        get { lock (_gate) return _estimatedTileRenderSeconds; }
    }

    /// <summary>Foreground video and interactive scrubbing always outrank
    /// low-priority FFV1 generation. Keep completed files and the planned
    /// tile list; cancel only an unfinished job. No new renderer/worker
    /// process is created while suspended.</summary>
    internal void SetForegroundDemand(bool interactiveSeek, bool gpuFirstPlayback,
        int? foregroundTile = null, bool sustainedScrub = false)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var wasSuspended = SuspendedLocked();
            _foregroundBusy = interactiveSeek;
            _gpuFirstPlayback = gpuFirstPlayback;
            // A single nearby frame-step may borrow a busy CPU for a
            // moment, but must not destroy an expensive, still-valid tile.
            // Three quick seeks constitute a drag and preempt it. Test
            // this on every seek, not just the initial suspension edge.
            var preempt = gpuFirstPlayback || interactiveSeek &&
                PreviewSchedulingPolicy.PreemptForForeground(
                    _activeTileIndex, foregroundTile, sustainedScrub);
            if (SuspendedLocked() && preempt &&
                _activeCancellation is { IsCancellationRequested: false })
            {
                CancelActiveLocked();
                RendererProfiler.Observe("Cache foreground preemptions", 1);
            }
            if (!SuspendedLocked() && wasSuspended) Wake();
        }
    }

    /// <summary>Reversible pressure response; does not evict completed
    /// cache data or abandon planned tiles.</summary>
    internal void SetPlaybackPressure(bool throttled)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var wasSuspended = SuspendedLocked();
            _pressureThrottled = throttled;
            if (SuspendedLocked() && !wasSuspended)
                CancelActiveLocked();
            else if (!SuspendedLocked() && wasSuspended)
                Wake();
        }
    }

    internal bool RenderingSuspended
    {
        get { lock (_gate) return SuspendedLocked(); }
    }

    private bool SuspendedLocked() =>
        _clearing || _foregroundBusy || _gpuFirstPlayback || _pressureThrottled;

    public void Configure(bool enabled, int limitMb)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _limitMb = Math.Clamp(limitMb, 256, 16384);
            _enabled = enabled && Directory.Exists(_folder);
            if (!_enabled)
            {
                _manualRanges = Array.Empty<ManualPrerenderRange>();
                ++_manualGeneration;
                ClearManualPlanningLocked();
                _pending.Clear();
                _known.Clear();
                CancelActiveLocked();
            }
            else
            {
                _failed.Clear();
                _failureDetails.Clear();
                QueueMissingManualLocked();
                Wake();
            }
        }
        if (enabled) _ = Task.Run(Prune);
        NotifyChanged();
    }

    /// <summary>
    /// Replan based on the UI thread's immutable RenderSequence snapshot.
    /// Jobs prioritize the current tile plus nearby tiles in the user's
    /// movement direction. Under memory pressure, planning is reduced.
    /// Existing content-addressed FFV1 tiles are reused unchanged.
    /// </summary>
    public void Schedule(RenderSequence sequence, double playhead,
        CancellationToken token = default,
        PreviewSchedulingPolicy.CacheHints hints = default, long? requestGeneration = null,
        RenderSequence? canonicalSequence = null, Func<Action, bool>? publishPlan = null)
    {
        token.ThrowIfCancellationRequested();
        if (!Enabled || sequence.DurationSeconds <= 0) return;
        using var profiling = RendererProfiler.Measure("Cache planning and fingerprinting");
        var fps = sequence.FramesPerSecond;
        var total = TotalFrames(sequence);
        var center = Math.Clamp((int)Math.Floor(playhead * fps / SegmentFrames),
            0, Math.Max(0, (total - 1) / SegmentFrames));
        var tiles = Math.Max(1, (int)Math.Ceiling(
            total / (double)SegmentFrames));
        var priority = PreviewSchedulingPolicy.CachePriority(
            center, tiles, hints);
        int[] older;
        Dictionary<int, Segment> previousManual;
        Dictionary<int, Segment> previousInspection;
        Dictionary<int, string> previousFailures;
        ManualPrerenderRange[] manuals;
        long manualGeneration;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_disposed || !_enabled || _clearing ||
                requestGeneration is { } requestedGeneration && requestedGeneration != _manualGeneration)
                return;
            // Planning is read-only until its owner authorizes publication.
            manuals = _manualRanges.ToArray();
            manualGeneration = _manualGeneration;
            older = _known.Keys.ToArray();
            previousManual = _known.Where(p => p.Value.Manual).ToDictionary(p => p.Key, p => p.Value);
            previousInspection = new(_inspection);
            previousFailures = new(_planningFailures);
        }
        canonicalSequence ??= sequence;
        // Normalize locally; only the current generation may publish.
        manuals = ManualPrerenderRange.Normalize(manuals, sequence.DurationSeconds, sequence.FrameRate);
        var owners = manuals.SelectMany(r => r.Tiles.Select(i => (Index: i, Range: r)))
            .ToDictionary(x => x.Index, x => x.Range);
        var manualTiles = owners.Keys.OrderBy(i => i).ToArray();
        var manualSet = manualTiles.ToHashSet();
        var planned = previousManual.Where(p => manualSet.Contains(p.Key))
            .ToDictionary(p => p.Key, p => p.Value);
        var inspections = previousInspection.Where(p => manualSet.Contains(p.Key))
            .ToDictionary(p => p.Key, p => p.Value);
        var planningFailures = previousFailures.Where(p => manualSet.Contains(p.Key))
            .ToDictionary(p => p.Key, p => p.Value);
        // Bound newly compiled explicit graphs independently of the range
        // size. Never hash or build a new explicit graph under high pressure.
        // Previously verified descriptors remain available for playback.
        var batch = manualTiles.Where(i => !planningFailures.ContainsKey(i))
            .OrderBy(i => planned.ContainsKey(i) ? 1 : 0)
            .ThenBy(i => planned.TryGetValue(i, out var p) ? p.VerifiedAt : 0)
            .Where(i => !planned.TryGetValue(i, out var p) || NeedsVerification(p) ||
                owners[i].Width > 960 && (!inspections.TryGetValue(i, out var h) || NeedsVerification(h)))
            .Take(ManualPlanningBudget(hints.HighMemoryPressure)).ToArray();
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var index in batch)
        {
            token.ThrowIfCancellationRequested();
            if (ManualMemoryPressure) break;
            try
            {
                var playback = Describe(canonicalSequence, index, 960);
                planned[index] = VerifyManualDescriptor(playback, hashes, token);
                if (owners[index].Width > 960)
                    inspections[index] = VerifyManualDescriptor(
                        Describe(canonicalSequence, index, owners[index].Width), hashes, token);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or ArgumentException or InvalidOperationException or InvalidDataException
                or NotSupportedException)
            {
                planned.Remove(index);
                inspections.Remove(index);
                planningFailures[index] = ex.Message;
            }
        }
        // Manual descriptors are retained but only a bounded number of new
        // graphs are built per planning pass. Keep ordinary viewer priority.
        var budget = hints.HighMemoryPressure ? 12 : 32;
        var ordinary = priority.Concat(older).Where(i => i >= 0 && i < tiles &&
            !manualSet.Contains(i)).Distinct().Take(Math.Max(0,
                Math.Min(MaxKnownSegments, budget) - batch.Sum(i => owners[i].Width > 960 ? 2 : 1)));
        foreach (var index in ordinary)
        {
            token.ThrowIfCancellationRequested();
            try { planned[index] = Describe(sequence, index); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or ArgumentException or InvalidOperationException or InvalidDataException
                or NotSupportedException) { }
        }

        // Build the complete queue and inspect readiness outside the
        // publication gate. Worker rechecks readiness/failure before
        // opening any process, including files changed since this snapshot.
        var candidates = manualTiles.Concat(priority).Distinct().Where(planned.ContainsKey)
            .Select(i => planned[i]).Concat(inspections.Values)
            .DistinctBy(segment => segment.Key).ToList();
        var readyKeys = candidates.Where(Ready).Select(segment => segment.Key)
            .ToHashSet(StringComparer.Ordinal);
        token.ThrowIfCancellationRequested();
        var committed = false;
        void CommitPlan()
        {
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (_disposed || !_enabled || _clearing || manualGeneration != _manualGeneration) return;
                if (!_manualRanges.SequenceEqual(manuals))
                {
                    _manualRanges = manuals;
                    ++_manualGeneration;
                    if (_activeManual) CancelActiveLocked();
                }
                // A changed content digest (even with identical file metadata)
                // withdraws the old identity and invalidates foreground stills.
                if (previousManual.Any(p => planned.TryGetValue(p.Key, out var next) &&
                        p.Value.Key != next.Key || planningFailures.ContainsKey(p.Key)) ||
                    previousInspection.Any(p => inspections.TryGetValue(p.Key, out var next) &&
                        p.Value.Key != next.Key || planningFailures.ContainsKey(p.Key)))
                    ++_manualContentRevision;
                _known = planned;
                _inspection.Clear();
                foreach (var pair in inspections) _inspection.Add(pair.Key, pair.Value);
                _planningFailures.Clear();
                foreach (var pair in planningFailures) _planningFailures.Add(pair.Key, pair.Value);
                _captureFailure = null;
                _pending = candidates;
                // Do not preempt an ordinary job for an already-ready manual
                // tile. Quarantine and failure state are checked at commit;
                // the worker also revalidates every queued candidate.
                if (!_activeManual && _activeKey is not null && !_manualMemoryPressure &&
                    _pending.Any(s => s.Manual && !_failed.Contains(s.Key) &&
                        (!readyKeys.Contains(s.Key) || _quarantined.Contains(s.Key))))
                    CancelActiveLocked();
                if (_activeKey is not null &&
                    !(_activeManual && KnownSegmentsLocked().Any(s => s.Manual && s.Key == _activeKey)) &&
                    PreviewSchedulingPolicy.PreemptChangedCacheJob(
                        _activeTileIndex, center, _activeKey,
                        planned.TryGetValue(_activeTileIndex, out var expected)
                            ? expected.Key : null))
                {
                    CancelActiveLocked();
                    RendererProfiler.Observe("Cache obsolete graph preemptions", 1);
                }
                if (!SuspendedLocked()) Wake();
                committed = true;
            }
        }
        // The owner gate must be acquired before the cache gate. Taking it
        // only after Schedule returned left a check-to-commit race inside
        // the cache itself. Expensive hashing remains outside both locks.
        if (publishPlan is null) CommitPlan();
        else if (!publishPlan(CommitPlan)) return;
        if (committed) NotifyChanged();
    }

    public IReadOnlyList<PreviewCacheRange> Ranges
    {
        get
        {
            lock (_gate)
            {
                if (!_enabled) return Array.Empty<PreviewCacheRange>();
                var ranges = _known.Values.Select(segment =>
                    new PreviewCacheRange(segment.Start, segment.End, StateLocked(segment))).ToList();
                foreach (var manual in _manualRanges)
                    foreach (var index in manual.Tiles.Where(i => !_known.ContainsKey(i)))
                    {
                        var start = index * SegmentFrames;
                        ranges.Add(new PreviewCacheRange(start / manual.Rate.Value,
                            Math.Min(start + SegmentFrames, manual.EndFrame) / manual.Rate.Value,
                            _captureFailure is not null || _planningFailures.ContainsKey(index)
                                ? PreviewCacheState.Failed : PreviewCacheState.Queued));
                    }
                return ranges.OrderBy(r => r.Start).ToArray();
            }
        }
    }

    private PreviewCacheState StateLocked(Segment segment)
    {
        var index = segment.StartFrame / SegmentFrames;
        _inspection.TryGetValue(index, out var inspection);
        if (segment.Manual && (_captureFailure is not null || _planningFailures.ContainsKey(index)) ||
            _failed.Contains(segment.Key) || inspection is not null && _failed.Contains(inspection.Key))
            return PreviewCacheState.Failed;
        if (Ready(segment) && (inspection is null || Ready(inspection))) return PreviewCacheState.Ready;
        if (_activeKey == segment.Key || inspection is not null && _activeKey == inspection.Key)
            return PreviewCacheState.Rendering;
        return PreviewCacheState.Queued;
    }

    /// <summary>Find an exact, completed segment containing a timeline frame.</summary>
    public bool TryGet(RenderSequence sequence, double time,
        out Segment? segment, out int frameOffset) =>
        TryGetCore(sequence, time, false, 960, out segment, out frameOffset);

    internal bool TryGetManual(RenderSequence sequence, double time,
        out Segment? segment, out int frameOffset) =>
        TryGetCore(sequence, time, true, 960, out segment, out frameOffset);

    internal bool TryGetInspection(RenderSequence sequence, double time, int width,
        out Segment? segment, out int frameOffset) =>
        TryGetCore(sequence, time, true, width, out segment, out frameOffset);

    private bool TryGetCore(RenderSequence sequence, double time, bool manualOnly,
        int width, out Segment? segment, out int frameOffset, bool hdrInspection = false)
    {
        segment = null;
        frameOffset = 0;
        if (!Enabled || time < 0 || time >= sequence.DurationSeconds) return false;
        var fps = sequence.FramesPerSecond;
        var frame = Math.Max(0, (int)Math.Round(time * fps));
        var index = frame / SegmentFrames;
        if (frame >= TotalFrames(sequence)) return false;
        try
        {
            long generation;
            Segment? published;
            lock (_gate)
            {
                generation = _manualGeneration;
                published = null;
                var manual = _manualRanges.FirstOrDefault(r => r.ContainsTile(index, sequence.FrameRate));
                if (!_manualViewerBypass && manual is not null &&
                    (width == 960 || manual.Width == width) &&
                    (width == 960 ? _known : _inspection).TryGetValue(index, out var found) &&
                    found.Manual)
                {
                    if (Ready(found)) { if (found.HdrNativeInspection == hdrInspection) published = found; }
                    else QueueMissingLocked(found);
                }
            }
            // Do not compile an extra graph for absent or incomplete tiles.
            // For ready tiles verify the current immutable snapshot against
            // the prepared descriptor, reusing memoized slice/graph data.
            Segment? candidate = published is not null ? Describe(sequence, index, width) : null;
            lock (_gate)
            {
                if (candidate is not null && (candidate.Key != published!.GraphIdentity ||
                    generation != _manualGeneration || !_enabled || _disposed ||
                    _clearing || _manualViewerBypass ||
                    !CurrentSegmentLocked(published) || !Ready(published)))
                    candidate = null;
                else if (candidate is not null)
                    candidate = published;
            }
            if (candidate is null)
            {
                if (manualOnly) return false;
                lock (_gate)
                    if (!_manualViewerBypass && _manualRanges.Any(r =>
                        r.ContainsTile(index, sequence.FrameRate))) return false;
                candidate = Describe(sequence, index);
                if (!Ready(candidate)) return false;
            }
            lock (_gate)
            {
                if (!_enabled || _disposed || _clearing || !Ready(candidate) ||
                    candidate.Manual && (generation != _manualGeneration || _manualViewerBypass ||
                        !CurrentSegmentLocked(candidate))) return false;
                segment = candidate;
                frameOffset = frame - candidate.StartFrame;
            }
            Touch(candidate.FilePath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or InvalidDataException
            or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>End the live FFmpeg window before the next ready cache tile.</summary>
    // Snapshot ownership is checked again after asynchronous probe/open.
    // The actual media files and source inputs are pinned by the playback lease.
    internal Segment[] NativePlaybackTiles(RenderSequence sequence, out long generation,
        out long contentRevision)
    {
        generation = ManualGeneration;
        contentRevision = ManualContentRevision;
        int frames = TotalFrames(sequence);
        if (!NativeGpuPrerender.PlaybackEnabled || frames <= 0 ||
            !NativeGpuExportService.IsFrameAligned(sequence.DurationSeconds, sequence.FrameRate))
            throw new NotSupportedException("GPU cached playback requires an aligned SDR sequence.");
        // Only inspect explicitly requested tiles, not every six seconds of
        // an arbitrarily long sequence. Unavailable tiles stay live.
        var ranges = ManualRanges;
        var result = new List<Segment>();
        foreach (var index in ranges.SelectMany(r => r.Tiles).Distinct().OrderBy(i => i))
        {
            int start = checked(index * SegmentFrames);
            if (start >= frames) continue;
            if (TryGetManual(sequence, SequenceTimecode.SecondsAt(start, sequence.FrameRate),
                    out var tile, out var offset) &&
                tile is { NativePlayback: true } && offset == 0 &&
                tile.StartFrame == start && tile.FrameCount == Math.Min(SegmentFrames, frames - start))
                result.Add(tile);
        }
        if (result.Count == 0 || !NativePlaybackCurrent(generation, contentRevision, result))
            throw new NotSupportedException("No current native H264 pre-render tiles are ready.");
        return result.ToArray();
    }

    internal bool NativePlaybackCurrent(long generation, long contentRevision,
        IReadOnlyList<Segment> tiles)
    {
        lock (_gate)
            return _enabled && !_disposed && !_clearing && !_manualViewerBypass &&
                generation == _manualGeneration && contentRevision == _manualContentRevision &&
                tiles.Count != 0 && tiles.All(s => s.NativePlayback &&
                    CurrentSegmentLocked(s) && Ready(s));
    }

    internal Segment[] HdrInspectionTiles(RenderSequence sequence, out long generation, out long revision)
    {
        generation = ManualGeneration;
        revision = ManualContentRevision;
        var total = TotalFrames(sequence);
        var ranges = ManualRanges.Where(r=>r.Width>960).OrderBy(r=>r.FirstFrame).ToArray();
        if (!NativeGpuPrerender.HdrEnabled || total <= 0 ||
            Math.Abs(sequence.Settings.AspectRatio - 16d / 9d) > .001 ||
            !NativeGpuExportService.IsFrameAligned(sequence.DurationSeconds, sequence.FrameRate))
            return Array.Empty<Segment>();
        var result = new List<Segment>();
        foreach(var index in ranges.SelectMany(r=>r.Tiles).Distinct().OrderBy(i=>i))
        {
            var frame=checked(index*SegmentFrames);
            var owner=ranges.Single(r=>r.ContainsTile(index,sequence.FrameRate));
            // A tile can include context outside its requested region. The
            // playback selector separately clips the interval to that region.
            if(frame>=total || !TryGetCore(sequence, frame / sequence.FramesPerSecond, true,
                owner.Width, out var tile, out var offset, hdrInspection:true) ||
                tile is null || offset!=0 || tile.StartFrame!=frame ||
                tile.FrameCount!=Math.Min(SegmentFrames,total-frame)) continue;
            result.Add(tile);
        }
        return HdrInspectionCurrent(generation, revision, result) ? result.ToArray() : Array.Empty<Segment>();
    }

    internal bool HdrInspectionCurrent(long generation, long revision, IReadOnlyList<Segment> tiles)
    {
        lock (_gate)
            return _enabled && !_disposed && !_clearing && !_manualViewerBypass &&
                generation == _manualGeneration && revision == _manualContentRevision &&
                tiles.Count != 0 && tiles.All(s => s.HdrNativeInspection && CurrentSegmentLocked(s) && Ready(s));
    }

    public double SecondsUntilNextReady(RenderSequence sequence,
        double position, double maximumSeconds)
    {
        if (!Enabled) return maximumSeconds;
        var fps = sequence.FramesPerSecond;
        var now = Math.Max(0, (int)Math.Round(position * fps));
        var next = (now / SegmentFrames + 1) * SegmentFrames;
        var end = Math.Min(TotalFrames(sequence),
            now + (int)Math.Ceiling(maximumSeconds * fps));
        for (var frame = next; frame < end; frame += SegmentFrames)
        {
            if (TryGet(sequence, frame / (double)fps, out _, out _))
                return Math.Max(1.0 / fps, (frame - now) / (double)fps);
        }
        return maximumSeconds;
    }

    public void InvalidateFile(Segment segment)
    {
        // A decoder may still hold the bad file open. Quarantine by key
        // immediately, regardless of whether Windows allows deletion.
        lock (_gate)
        {
            if (_disposed) return;
            _quarantined.Add(segment.Key);
            _failed.Remove(segment.Key);
            _failureDetails.Remove(segment.Key);
            if (_enabled && !_disposed && !_clearing && CurrentSegmentLocked(segment) &&
                _activeKey != segment.Key && !_pending.Any(s => s.Key == segment.Key))
                _pending.Insert(0, segment);
            if (!SuspendedLocked()) Wake();
        }
        NotifyChanged();
    }

    private void QueueMissingManualLocked()
    {
        if (!_enabled || _disposed || _clearing) return;
        foreach (var segment in KnownSegmentsLocked().Where(s => s.Manual))
            QueueMissingLocked(segment);
    }

    private void QueueMissingLocked(Segment segment)
    {
        if (!_enabled || _disposed || _clearing || Ready(segment) ||
            _failed.Contains(segment.Key) || _activeKey == segment.Key ||
            _pending.Any(s => s.Key == segment.Key)) return;
        _pending.Add(segment);
        if (!SuspendedLocked()) Wake();
    }

    public void ResetProject()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _pending.Clear();
            _known.Clear();
            _manualRanges = Array.Empty<ManualPrerenderRange>();
            ++_manualGeneration;
            ClearManualPlanningLocked();
            CancelActiveLocked();
        }
        NotifyChanged();
    }

    public async Task ClearAsync()
    {
        Task? active;
        lock (_gate)
        {
            if (_disposed || _clearing) return;
            _clearing = true;
            _clearVersion++;
            _manualRanges = Array.Empty<ManualPrerenderRange>();
            ++_manualGeneration;
            ClearManualPlanningLocked();
            _pending.Clear();
            _known.Clear();
            _failed.Clear();
            _failureDetails.Clear();
            CancelActiveLocked();
            active = _activeTask;
        }
        try
        {
            if (active is not null)
            {
                try { await active.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception ex)
                {
                    DiagnosticsLog.LogIgnored("Waiting for canceled preview render", ex);
                }
            }
            lock (_diskGate)
                foreach (var file in Directory.EnumerateFiles(_folder))
                    TryDelete(file);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally
        {
            lock (_gate) { _clearing = false; if (!SuspendedLocked()) Wake(); }
        }
        NotifyChanged();
    }

    private static int TotalFrames(RenderSequence sequence) =>
        SequenceTimecode.VideoFrameCount(sequence.DurationSeconds, sequence.FrameRate);

    private Segment Describe(RenderSequence sequence, int index, int quality = 0)
    {
        var entries = _descriptors.GetValue(sequence, _ => new());
        if (entries.TryGetValue((index, quality), out var existing) &&
            existing.Inputs.All(stamp => stamp == InputStamp.Read(stamp.Path)))
            return existing;
        var described = BuildDescriptor(sequence, index, quality);
        // Bound the lifetime and per-snapshot footprint even on a long timeline.
        if (entries.Count >= 96) entries.Clear();
        entries[(index, quality)] = described;
        return described;
    }

    private Segment BuildDescriptor(RenderSequence sequence, int index, int quality)
    {
        var start = index * SegmentFrames;
        var total = TotalFrames(sequence);
        if (start < 0 || start >= total)
            throw new ArgumentOutOfRangeException(nameof(index));
        var count = Math.Min(SegmentFrames, total - start);
        var fps = sequence.FramesPerSecond;
        RenderSequence slice;
        // 540p explicit playback matches the active viewer, including proxies.
        // Higher-resolution inspection always uses original inputs.
        var width = quality == 0 ? TimelinePreviewGraph.PreviewWidth : quality;
        var height = width * 9 / 16;
        string graph;
        if (quality == 960)
        {
            // Ordinary and explicit playback share the very same filter
            // graph; only their cache namespace differs.
            var ordinary = Describe(sequence, index);
            slice = ordinary.Slice;
            graph = ordinary.Graph;
        }
        else
        {
            slice = TimelinePreviewGraph.ForVideo(TimelinePreviewGraph.Slice(
                sequence, start / (double)fps, count / (double)fps));
            if (quality > 960) slice = WithoutProxies(slice);
            graph = TimelinePreviewGraph.VideoFilter(slice, renderWidth: width,
                renderHeight: height, outputWidth: width, outputHeight: height);
        }
        var inputs = TimelineNestedGraph.LeafInputs(slice).Select(clip =>
            InputStamp.Read(Path.GetFullPath(clip.PreviewVideoPath is { Length: > 0 }
                ? clip.PreviewVideoPath : clip.SourcePath)))
            .Concat(IntermediateDependencies.EffectPaths(slice).Select(InputStamp.Read))
            .Distinct().ToArray();
        var hash = Fingerprint(slice, sequence.FrameRate, graph, quality != 0,
            start, count, width, height);
        return new Segment(start, count, sequence.FrameRate, hash,
            Path.Combine(_folder, hash + ".mkv"), slice, graph,
            quality != 0, width, height) { Inputs = inputs };
    }

    private Segment VerifyManualDescriptor(Segment descriptor,
        IDictionary<string, string> batch, CancellationToken token)
    {
        // Schedule runs on the background planner, never the foreground
        // decoder. Force reads before trusting any persistent manual file.
        var identity = RenderingFidelitySourceIdentity.FingerprintPathsAsync(
            descriptor.Inputs.Select(s => s.Path), true, token, batch)
            .GetAwaiter().GetResult();
        if (!descriptor.Inputs.All(stamp => stamp == InputStamp.Read(stamp.Path)))
            throw new IOException("A source changed while validating the pre-render.");
        // A GPU-preferred policy never reuses an existing software-only
        // tile. A validated native tile or its canonical fallback is usable
        // by the same FFV1 playback path; the key denotes the policy, not
        // proof that GPU execution occurred.
        bool preferNative = NativeGpuPrerender.Enabled &&
            NativeGpuPrerender.Candidate(descriptor.Slice) is not null;
        if (RequireNativePrerender && !preferNative)
            throw new NotSupportedException("Required native pre-render is not eligible.");
        bool nativePlayback = preferNative && descriptor.Width == 960 &&
            NativeGpuPrerender.PlaybackEnabled && !RequireNativePrerender;
        bool hdrInspection = descriptor.Width > 960 && NativeGpuPrerender.HdrEnabled &&
            NativeGpuPrerender.CanCacheHdr(descriptor.Slice) && !RequireNativePrerender;
        var policy = hdrInspection ? "\n" + NativeGpuPrerender.HdrPolicyVersion + "|" +
            descriptor.Slice.ColourSettings : nativePlayback ? "\n" + NativeGpuPrerender.PlaybackPolicyVersion :
            preferNative ? "\n" + NativeGpuPrerender.CachePolicyVersion +
            (RequireNativePrerender ? "-required" : "") : "";
        if ((preferNative || hdrInspection) && GpuOpticalFlowTiming.Enabled &&
            descriptor.Slice.Clips.Any(GpuOpticalFlowTiming.WantsFlow))
            policy += "\noptical-flow-abi31-v6";
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            descriptor.Key + "\ncontent-v1|" + identity + policy))).ToLowerInvariant();
        var verified = descriptor with { Key = key, FilePath = Path.Combine(_folder, key + (nativePlayback || hdrInspection ? ".mp4" : ".mkv")),
            GraphIdentity = descriptor.Key, ContentIdentity = identity, PreferNative = preferNative,
            NativePlayback = nativePlayback, HdrNativeInspection = hdrInspection,
            VerifiedAt = Stopwatch.GetTimestamp() };
        // Forced digest verification stays on the background planner.
        // A legacy file without a manifest is rendered again.
        lock (_diskGate)
        {
            var media = InputStamp.Read(verified.FilePath);
            var manifest = InputStamp.Read(IntermediateManifest.PathFor(verified.FilePath));
            if (IntermediateManifest.Verify(verified, token) &&
                media == InputStamp.Read(verified.FilePath) &&
                manifest == InputStamp.Read(IntermediateManifest.PathFor(verified.FilePath)))
                _verifiedOutputs[verified.Key] = (media, manifest);
            else _verifiedOutputs.TryRemove(verified.Key, out _);
        }
        return verified;
    }

    private static RenderSequence WithoutProxies(RenderSequence sequence) =>
        sequence with
        {
            Clips = sequence.Clips.Select(c => c with
            {
                PreviewVideoPath = null,
                NestedSequence = c.NestedSequence is { } nested ? WithoutProxies(nested) : null
            }).ToArray()
        };

    private static string Fingerprint(RenderSequence slice, SequenceFrameRate rate,
        string graph, bool manual, int start, int count, int width, int height)
    {
        var fps = rate.Value;
        var fingerprint = new StringBuilder(graph.Length + 512);
        fingerprint.Append(FingerprintVersion).Append('\n').Append(rate.Ffmpeg)
            .Append('\n').Append(graph);
        // Preserve the automatic tile identity; explicit files have their
        // own namespace, dimensions and exact frame span.
        if (manual) fingerprint.Append("\nmanual-v1|").Append(start).Append('|')
            .Append(count).Append('|').Append(width).Append('|').Append(height);
        foreach (var clip in TimelineNestedGraph.LeafInputs(slice))
        {
            var input = !clip.IsAudio && clip.PreviewVideoPath is { Length: > 0 }
                ? clip.PreviewVideoPath : clip.SourcePath;
            var (seek, span) = TimeRemapFilterBuilder.InputSpan(
                clip, fps);
            fingerprint.Append('\n').Append(Path.GetFullPath(input))
                .Append('|').Append(seek.ToString("R", CultureInfo.InvariantCulture))
                .Append('|').Append(span.ToString("R", CultureInfo.InvariantCulture))
                .Append('|').Append(clip.IsStillImage);
            var file = new FileInfo(input);
            fingerprint.Append('|').Append(file.Exists ? file.Length : -1)
                .Append('|').Append(file.Exists ? file.LastWriteTimeUtc.Ticks : 0);
        }
        foreach (var path in IntermediateDependencies.EffectPaths(slice).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var stamp = InputStamp.Read(path);
            fingerprint.Append("\nresource|").Append(path).Append('|').Append(stamp.Length).Append('|').Append(stamp.WriteTicks);
        }
        return Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(fingerprint.ToString()))).ToLowerInvariant();
    }

    private bool Ready(Segment segment)
    {
        lock (_gate) if (_quarantined.Contains(segment.Key)) return false;
        try
        {
            if (segment.Manual)
                return _verifiedOutputs.TryGetValue(segment.Key, out var verified) &&
                    verified.Media == InputStamp.Read(segment.FilePath) &&
                    verified.Manifest == InputStamp.Read(IntermediateManifest.PathFor(segment.FilePath));
            return new FileInfo(segment.FilePath) is { Exists: true, Length: > 1024 };
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static void Touch(string path)
    {
        try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void Wake()
    {
        if (_wake.CurrentCount == 0)
            try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    private async Task WorkerAsync()
    {
        try
        {
            while (!_shutdown.IsCancellationRequested)
            {
                Segment? job;
                CancellationTokenSource? cancellation = null;
                long version = 0;
                lock (_gate)
                {
                    job = SuspendedLocked() ? null : _pending.FirstOrDefault(s =>
                        !s.Manual || !_manualMemoryPressure);
                    if (job is not null)
                    {
                        _pending.Remove(job);
                        if (Ready(job) || _failed.Contains(job.Key)) job = null;
                        else
                        {
                            cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                                _shutdown.Token);
                            _activeCancellation = cancellation;
                            _activeCancellationTask = null;
                            _activeKey = job.Key;
                            _activeManual = job.Manual;
                            _activeTileIndex = job.StartFrame / SegmentFrames;
                            version = _clearVersion;
                        }
                    }
                }
                if (job is null || cancellation is null)
                {
                    bool hasMore;
                    lock (_gate) hasMore =
                        !SuspendedLocked() && _pending.Any(s => !s.Manual || !_manualMemoryPressure);
                    if (!hasMore) await _wake.WaitAsync(_shutdown.Token);
                    continue;
                }

                NotifyChanged();
                bool admissionPreempted = false;
                async Task<double> RenderAdmittedAsync()
                {
                    using var admission = await GpuWorkloadAdmission.Shared.AcquireAsync(
                        job.Manual ? GpuWorkloadAdmission.Work.ExplicitRender :
                            GpuWorkloadAdmission.Work.Cache, cancellation.Token);
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(
                        cancellation.Token, admission.Preemption);
                    // Measure actual work, not arbitrary queue/admission delay.
                    var startedAt = Stopwatch.GetTimestamp();
                    try
                    {
                        await RenderSegmentAsync(job, version, attempt.Token);
                        return Stopwatch.GetElapsedTime(startedAt).TotalSeconds;
                    }
                    finally { admissionPreempted = admission.Preemption.IsCancellationRequested; }
                }
                var task = RenderAdmittedAsync();
                lock (_gate) _activeTask = task;
                try
                {
                    var seconds = await task;
                    if (!cancellation.IsCancellationRequested && !admissionPreempted && Ready(job))
                    {
                        lock (_gate)
                        {
                            if (seconds > 0 && double.IsFinite(seconds))
                            {
                                double previous = job.Manual
                                    ? _manualTileSeconds.GetValueOrDefault(job.Width)
                                    : _estimatedTileRenderSeconds;
                                double estimate = previous <= 0 ? seconds :
                                    .25 * Math.Min(seconds, 60) + .75 * previous;
                                if (job.Manual) _manualTileSeconds[job.Width] = estimate;
                                else _estimatedTileRenderSeconds = estimate;
                            }
                        }
                        RendererProfiler.Observe(
                            job.Manual ? $"Explicit FFV1 {job.Width} tile wall ms" :
                                "FFV1 cache completed tile wall ms",
                            seconds * 1000);
                    }
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested || admissionPreempted) { }
                catch (Exception ex)
                {
                    if (!cancellation.IsCancellationRequested && !admissionPreempted)
                    {
                        lock (_gate)
                        {
                            if (!cancellation.IsCancellationRequested && !admissionPreempted &&
                                (!job.Manual || CurrentSegmentLocked(job)))
                            {
                                _failed.Add(job.Key);
                                _failureDetails[job.Key] = ex.Message;
                            }
                        }
                        if (job.Manual)
                            DiagnosticsLog.LogIgnored("Explicit pre-render failed", ex);
                    }
                }
                finally
                {
                    Task? cancellationTask;
                    lock (_gate)
                    {
                        // Foreground preemption pauses, rather than loses,
                        // an explicit request; superseded jobs are never retried.
                        var retry = job.Manual && (cancellation.IsCancellationRequested || admissionPreempted) &&
                            CurrentSegmentLocked(job) ||
                            admissionPreempted && !job.Manual &&
                            KnownSegmentsLocked().Any(s => s.Key == job.Key);
                        if (retry && _enabled && !_disposed && _clearVersion == version &&
                            !_pending.Any(s => s.Key == job.Key) && !Ready(job))
                        {
                            // Manual ranges retain priority over speculative tiles.
                            if (job.Manual) _pending.Insert(0, job);
                            else _pending.Add(job);
                        }
                        _activeKey = null;
                        _activeManual = false;
                        _activeTileIndex = -1;
                        cancellationTask = _activeCancellationTask;
                        _activeCancellationTask = null;
                        _activeCancellation = null;
                        _activeTask = null;
                    }
                    if (cancellationTask is not null)
                    {
                        try { await cancellationTask.ConfigureAwait(false); }
                        catch (Exception ex) { DiagnosticsLog.LogIgnored("Cache cancellation callback", ex); }
                    }
                    cancellation.Dispose();
                    NotifyChanged();
                    // Immediately pick the next priority job, if any.
                    lock (_gate)
                        if (_pending.Count > 0 && !SuspendedLocked()) Wake();
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RenderSegmentAsync(Segment segment, long version,
        CancellationToken token)
    {
        using var profiling = RendererProfiler.Measure("Background cache tile render");
        if (segment.Manual && !string.Equals(
            await RenderingFidelitySourceIdentity.FingerprintPathsAsync(
                segment.Inputs.Select(s => s.Path), true, token),
            segment.ContentIdentity, StringComparison.Ordinal))
            throw new IOException("A source changed before pre-render; render again.");
        Directory.CreateDirectory(_folder);
        var temp = Path.Combine(_folder,
            segment.Key + "." + Guid.NewGuid().ToString("N") +
            (segment.NativePlayback || segment.HdrNativeInspection ? ".partial.mp4" : ".partial.mkv"));
        string? script = null;
        var manifestTemp = IntermediateManifest.PathFor(temp);
        using var dependencies = segment.Manual ? new IntermediateDependencies(segment.Inputs.Select(i => i.Path), token) : null;
        ChildProcess? child = null;
        Task<string>? progressDrain = null;
        OpticalReversePreparation? reverse=null;
        try
        {
            if (BeforeRenderAsync is { } before)
                await before(segment, token);
            token.ThrowIfCancellationRequested();
            script = Path.Combine(Path.GetTempPath(),
                "crypticvideo-cache-" + Guid.NewGuid().ToString("N") + ".txt");
            if(!segment.HdrNativeInspection)reverse=await OpticalReversePreparation.PrepareAsync(segment.Slice,token,preview:true);
            var softwareSlice=reverse?.Sequence??segment.Slice;
            var referenceSegment=reverse?.Changed==true?segment with {Graph=TimelinePreviewGraph.VideoFilter(softwareSlice,
                renderWidth:segment.Width,renderHeight:segment.Height,outputWidth:segment.Width,outputHeight:segment.Height)}:segment;
            await File.WriteAllTextAsync(script, referenceSegment.Graph, token);
            var info = new ProcessStartInfo
            {
                FileName = FfmpegMediaService.FindTool("ffmpeg"),
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = segment.Manual
            };
            foreach (var arg in new[] { "-hide_banner", "-loglevel", "error",
                "-nostdin", "-filter_complex_threads", "2" })
                info.ArgumentList.Add(arg);
            foreach (var clip in TimelineNestedGraph.LeafInputs(softwareSlice))
            {
                var input = !clip.IsAudio && clip.PreviewVideoPath is { Length: > 0 }
                    ? clip.PreviewVideoPath : clip.SourcePath;
                info.ArgumentList.Add("-threads");
                info.ArgumentList.Add("2");
                if (clip.IsStillImage)
                {
                    info.ArgumentList.Add("-loop");
                    info.ArgumentList.Add("1");
                    info.ArgumentList.Add("-framerate");
                    info.ArgumentList.Add(segment.Rate.Ffmpeg);
                }
                var (seek, span) = TimeRemapFilterBuilder.InputSpan(
                    clip, segment.Fps);
                if (!clip.IsStillImage)
                {
                    info.ArgumentList.Add("-ss");
                    info.ArgumentList.Add(seek.ToString("0.######",
                        CultureInfo.InvariantCulture));
                }
                info.ArgumentList.Add("-t");
                info.ArgumentList.Add(span.ToString("0.######",
                    CultureInfo.InvariantCulture));
                info.ArgumentList.Add("-i");
                info.ArgumentList.Add(input);
            }
            long maximum = 0;
            if (segment.Manual)
            {
                lock (_gate)
                {
                    var used = KnownSegmentsLocked().Where(s => s.Manual &&
                        s.Key != segment.Key && Ready(s))
                        .Sum(s => new FileInfo(s.FilePath).Length);
                    maximum = _limitMb * 1024L * 1024L - used;
                }
                var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_folder))!).AvailableFreeSpace;
                maximum = Math.Min(maximum, free - 128L * 1024 * 1024);
                if (maximum < 1024 * 1024)
                    throw new IOException("Insufficient disk space for render in place.");
            }

            // The native worker owns a single scheduled lease and exits
            // before software parity validation or fallback starts. Reuse
            // this method's final source checks and atomic publication.
            string? hdrCodec=null;
            if (segment.HdrNativeInspection)
                hdrCodec=await NativeGpuPrerender.RenderHdrAsync(segment, temp, maximum, token);
            var nativeRendered = segment.HdrNativeInspection || segment.PreferNative &&
                await NativeGpuPrerender.TryRenderAsync(referenceSegment, info, script, temp,
                    maximum, token, RequireNativePrerender || segment.NativePlayback,
                    gpuEncode: segment.NativePlayback);
            if (!nativeRendered)
            {
                if (segment.Manual)
                    foreach (var arg in new[] { "-progress", "pipe:1", "-nostats",
                        "-fs", maximum.ToString(CultureInfo.InvariantCulture), "-threads", "2" })
                        info.ArgumentList.Add(arg);
                foreach (var arg in new[] {
                    "-/filter_complex", script, "-map", "[vout]", "-an",
                    "-c:v", "ffv1", "-level", "3", "-pix_fmt", "bgra",
                    "-frames:v", segment.FrameCount.ToString(CultureInfo.InvariantCulture),
                    "-f", "matroska", "-y", temp })
                    info.ArgumentList.Add(arg);

                token.ThrowIfCancellationRequested();
                child = await ChildProcess.StartScheduledAsync(info, "preview cache FFmpeg", token,
                    segment.Manual ? GlobalResourceManager.Priority.Normal : GlobalResourceManager.Priority.Low,
                    cpu: 2, disk: 2);
                token = child.ExecutionToken;
                var process = child.Process;
                try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
                catch (Exception ex) when (ex is InvalidOperationException or
                    System.ComponentModel.Win32Exception) { }
                var progress = progressDrain = segment.Manual
                    ? ChildProcess.ReadTailAsync(process.StandardOutput, 8192) : Task.FromResult("");
                await process.WaitForExitAsync(token);
                var message = await child.Errors.WaitAsync(token);
                var report = await progress.WaitAsync(token);
                token.ThrowIfCancellationRequested();
                if (process.ExitCode != 0 || !File.Exists(temp) ||
                    new FileInfo(temp).Length <= 1024)
                    throw new InvalidOperationException(
                        "Background preview render failed: " + message);

                if (segment.Manual)
                {
                    var finalFrame = report.Split('\n').Select(line => line.Trim())
                        .LastOrDefault(line => line.StartsWith("frame=", StringComparison.Ordinal));
                    if (finalFrame is null ||
                        !int.TryParse(finalFrame.AsSpan(6), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out var written) ||
                        written != segment.FrameCount ||
                        !report.Contains("progress=end", StringComparison.Ordinal))
                        throw new IOException("Incomplete pre-render (disk limit or short input).");
                }
            }
            if (segment.Manual)
            {
                if (Fingerprint(segment.Slice, segment.Rate, segment.Graph, true,
                    segment.StartFrame, segment.FrameCount, segment.Width, segment.Height) != segment.GraphIdentity ||
                    !string.Equals(await RenderingFidelitySourceIdentity.FingerprintPathsAsync(
                        segment.Inputs.Select(s => s.Path), true, token),
                        segment.ContentIdentity, StringComparison.Ordinal))
                    throw new IOException("A source changed during pre-render; render again.");
            }
            if (segment.Manual)
            {
                var codec = segment.HdrNativeInspection ? hdrCodec ?? throw new InvalidDataException("Missing HDR cache codec.") : segment.NativePlayback ? "h264" : nativeRendered ? "png" : "ffv1";
                IntermediateManifest.Create(segment, temp, codec, token).Write(manifestTemp);
            }
            // Serialize publication with disk pruning. Retry a transient
            // sharing violation outside both locks while a reader exits.
            for (var attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                bool retry = false;
                lock (_diskGate)
                lock (_gate)
                {
                    if (_clearVersion != version || !_enabled || _disposed || token.IsCancellationRequested)
                        return;
                    if (segment.Manual)
                    {
                        if (!CurrentSegmentLocked(segment)) return;
                        long used = KnownSegmentsLocked().Where(s => s.Manual && s.Key != segment.Key && Ready(s))
                            .Sum(s => new FileInfo(s.FilePath).Length);
                        if (used + new FileInfo(temp).Length > _limitMb * 1024L * 1024L)
                            throw new IOException("Selected pre-render exceeds the configured cache budget.");
                    }
                    try
                    {
                        File.Move(temp, segment.FilePath, overwrite: true);
                        if (segment.Manual)
                        {
                            var manifestPath = IntermediateManifest.PathFor(segment.FilePath);
                            File.Move(manifestTemp, manifestPath, overwrite: true);
                            _verifiedOutputs[segment.Key] = (InputStamp.Read(segment.FilePath), InputStamp.Read(manifestPath));
                        }
                        _quarantined.Remove(segment.Key);
                    }
                    catch (IOException) when (attempt < 10 && _quarantined.Contains(segment.Key))
                    {
                        retry = true;
                    }
                }
                if (!retry) break;
                await Task.Delay(150, token);
            }
            Touch(segment.FilePath);
            Prune();
        }
        finally
        {
            try
            {
                if (child is not null)
                {
                    await ChildProcess.StopAndWaitAsync(child.Process);
                    try
                    {
                        await child.Errors.WaitAsync(TimeSpan.FromSeconds(5));
                        if (progressDrain is not null)
                            await progressDrain.WaitAsync(TimeSpan.FromSeconds(5));
                    }
                    catch (TimeoutException ex) { DiagnosticsLog.LogIgnored("Cache pipe cleanup", ex); }
                }
            }
            finally
            {
                if (child is not null) await child.DisposeAsync();
                if(reverse is not null)await reverse.DisposeAsync();
                TryDelete(temp);
                TryDelete(manifestTemp);
                if (script is not null) TryDelete(script);
            }
        }
    }

    private void Prune()
    {
        lock (_diskGate)
        try
        {
            // Partial outputs from an interrupted previous session are
            // never publishable. Don't touch another active process's job.
            foreach (var leftover in Directory.EnumerateFiles(_folder, "*.partial.mkv")
                .Concat(Directory.EnumerateFiles(_folder, "*.partial.mp4")))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(leftover) < DateTime.UtcNow.AddDays(-1))
                        TryDelete(leftover);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            HashSet<string> protectedPaths;
            lock (_gate) protectedPaths = KnownSegmentsLocked().Where(s => s.Manual)
                .Select(s => s.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var cacheDirectory = new DirectoryInfo(_folder);
            var files = cacheDirectory.EnumerateFiles("*.mkv").Concat(cacheDirectory.EnumerateFiles("*.mp4"))
                .Where(x => !x.Name.EndsWith(".partial.mkv", StringComparison.Ordinal) &&
                    !x.Name.EndsWith(".partial.mp4", StringComparison.Ordinal))
                .OrderBy(x => protectedPaths.Contains(x.FullName))
                .ThenBy(x => x.LastAccessTimeUtc).ToArray();
            var bytes = files.Sum(x => x.Length);
            long maximum;
            lock (_gate) maximum = _limitMb * 1024L * 1024L;
            foreach (var file in files)
            {
                if (bytes <= maximum) break;
                try
                {
                    lock (_gate)
                    {
                        var current = KnownSegmentsLocked().FirstOrDefault(s =>
                            string.Equals(s.FilePath, file.FullName, StringComparison.OrdinalIgnoreCase));
                        if (current is { Manual: true } && !protectedPaths.Contains(file.FullName))
                            continue; // Became protected after the enumeration.
                        var length = file.Length;
                        file.Delete();
                        TryDelete(IntermediateManifest.PathFor(file.FullName));
                        if (current is not null) _verifiedOutputs.TryRemove(current.Key, out _);
                        bytes -= length;
                        // A reduced budget cannot be fixed by endlessly
                        // re-rendering and evicting the same manual files.
                        if (current is { Manual: true })
                        {
                            _failed.Add(current.Key);
                            _failureDetails[current.Key] = "Cache budget reduced; retry with a larger budget or shorter range.";
                            _pending.RemoveAll(s => s.Key == current.Key);
                        }
                    }
                }
                catch (IOException) { } // Active playback might hold the file.
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally
        {
            lock (_gate) QueueMissingManualLocked();
            NotifyChanged();
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void NotifyChanged() => Changed?.Invoke();

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _enabled = false;
            _pending.Clear();
            CancelActiveLocked();
            _shutdown.Cancel();
            Wake();
        }
    }
}
