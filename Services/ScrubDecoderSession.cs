namespace CrypticVideo.Services;

/// <summary>
/// One demand-driven composite decoder process for a bounded timeline
/// window. Scrub requests retarget the SAME FFmpeg output stream while its
/// frames are still reachable. The consumer reads only to latest target +
/// lookahead and pauses the pipe while idle; FFmpeg naturally backpressures.
/// No decoder can run indefinitely, outlive its cancellation token or cross
/// the captured edit/proxy generation.
/// </summary>
internal sealed class ScrubDecoderSession
{
    internal const int MaximumFrames = 120;
    internal const int BacktrackFrames = 8;
    internal const int LookAheadFrames = 10;
    internal const int KeepBehindFrames = 12;
    // Reading hundreds of intermediate frames after a distant mouse jump
    // is slower than seeking a new process to the wanted source keyframe.
    internal const int MaximumSequentialCatchUp = 24;
    internal static readonly TimeSpan IdleLimit = TimeSpan.FromMilliseconds(650);

    // Pausing or seeking also supersedes GPU frames that originally came
    // from live playback. The epoch is transport-wide, not paused-only.
    internal static bool IsSupersededNativeFrame(
        long submittedEpoch, long latestEpoch) =>
        submittedEpoch != latestEpoch;

    internal readonly record struct Window(int FirstFrame, int FrameCount)
    {
        public int LastFrame => FirstFrame + FrameCount - 1;
    }

    /// <summary>
    /// Start at the EXACT requested frame, including when moving backwards.
    /// Decoding a lookbehind before the wanted image makes one reverse
    /// arrow press wait for several expensive effects frames. Lookbehind
    /// work is separately scheduled after the requested frame is visible.
    /// Memory pressure and complex scenes reduce the process window.
    /// </summary>
    internal static Window Plan(int frame, int previousFrame, int lastFrame,
        int prefetchFrames, bool lowMemory)
    {
        if (frame < 0 || lastFrame < frame || prefetchFrames < 1)
            throw new ArgumentOutOfRangeException(nameof(frame));
        var first = frame;
        var size = Math.Clamp(prefetchFrames * 3, 24,
            lowMemory ? 36 : MaximumFrames);
        var count = (int)Math.Min((long)lastFrame - first + 1, size);
        return new Window(first, count);
    }

    private readonly object _gate = new();
    private readonly int _first;
    private readonly int _last;
    private int _nextUnread;
    private int _latestTarget;
    private int _lastPresented = -1;
    private int _refinerYieldFrame = -1;
    private bool _finished;
    private TaskCompletionSource<bool> _updated = NewUpdate();

    private static TaskCompletionSource<bool> NewUpdate() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal ScrubDecoderSession(Window window, int initialTarget)
    {
        if (window.FrameCount is < 1 or > MaximumFrames ||
            initialTarget < window.FirstFrame || initialTarget > window.LastFrame)
            throw new ArgumentOutOfRangeException(nameof(window));
        _first = window.FirstFrame;
        _last = window.LastFrame;
        _nextUnread = _first;
        _latestTarget = initialTarget;
    }

    internal int FirstFrame => _first;
    internal int LastFrame => _last;

    /// <summary>Record that the exact requested still reached the viewer.
    /// High-quality refinement may then retire the low-resolution decoder
    /// without ever cancelling the first visible frame of a slow seek.</summary>
    internal void MarkPresented(int frame)
    {
        lock (_gate)
        {
            if (!_finished && frame == _latestTarget)
            {
                _lastPresented = frame;
                if (_refinerYieldFrame == frame)
                    CompleteLocked();
            }
        }
    }

    /// <summary>Register the settled full-resolution refiner without
    /// holding the decoder gate. If a matching low-res frame is still
    /// decoding, that frame is published first; its presentation then
    /// closes the low-res pipe immediately, not after the idle timeout.</summary>
    internal void RequestRefinerYield(int frame)
    {
        lock (_gate)
        {
            if (_finished || frame != _latestTarget) return;
            _refinerYieldFrame = frame;
            if (_lastPresented == frame)
                CompleteLocked();
        }
    }

    internal bool WasPresented(int frame)
    {
        lock (_gate) return _lastPresented == frame;
    }

    internal static int ReversePrefetchStart(int frame, int previousFrame) =>
        previousFrame > frame ? Math.Max(0, frame - BacktrackFrames) : frame;

    /// <summary>When the caller already has the frame in the LRU it can
    /// move *backwards* behind stdout's read cursor without restarting the
    /// decoder. The process remains usable for a later forward request.</summary>
    internal bool RetargetCached(int frame) => Retarget(frame, alreadyCached: true);

    /// <summary>False when the requested frame was already passed without
    /// being cached or is outside the retained decoder window. The caller
    /// should then reopen a new bounded process (or use the still cache).</summary>
    internal bool TryRetarget(int frame) => Retarget(frame, alreadyCached: false);

    private bool Retarget(int frame, bool alreadyCached)
    {
        lock (_gate)
        {
            if (_finished || frame < _first || frame > _last ||
                (!alreadyCached && (frame < _nextUnread ||
                    frame - (long)_nextUnread > MaximumSequentialCatchUp)))
                return false;
            _latestTarget = frame;
            _refinerYieldFrame = -1;
            var changed = _updated;
            _updated = NewUpdate();
            changed.TrySetResult(true);
            return true;
        }
    }

    /// <summary>Only keep useful frames; large cursor jumps advance the
    /// FFmpeg pipe without sending superseded 2 MiB BGRA buffers to the UI.</summary>
    internal bool ShouldRetain(int relativeFrame)
    {
        lock (_gate)
        {
            var frame = checked(_first + relativeFrame);
            return !_finished &&
                frame >= _latestTarget - KeepBehindFrames &&
                frame <= _latestTarget + LookAheadFrames;
        }
    }

    /// <summary>Invoked before every FFmpeg stdout read. Pauses at the
    /// lookahead boundary, waking on a new cursor target. A short idle
    /// timeout releases the process and high-resolution refiner's gate.</summary>
    internal async Task<bool> BeforeReadAsync(int relativeFrame,
        CancellationToken cancellation)
    {
        var absolute = checked(_first + relativeFrame);
        if (absolute > _last) return false;
        while (true)
        {
            Task<bool> update;
            lock (_gate)
            {
                if (_finished) return false;
                _nextUnread = absolute;
                if (absolute <= _latestTarget + LookAheadFrames)
                    return true;
                update = _updated.Task;
            }
            try
            {
                await update.WaitAsync(IdleLimit, cancellation);
            }
            catch (TimeoutException)
            {
                // If a target arrived concurrently with expiry, do not
                // close the decoder before rechecking its current value.
                lock (_gate)
                {
                    if (_finished) return false;
                    if (absolute <= _latestTarget + LookAheadFrames)
                        continue;
                    _finished = true;
                    return false;
                }
            }
        }
    }

    /// <summary>Stop accepting re-targets and release any paused read.</summary>
    internal void Complete()
    {
        lock (_gate) CompleteLocked();
    }

    private void CompleteLocked()
    {
        _finished = true;
        _updated.TrySetResult(true);
    }

    /// <summary>Diagnostic counters, not a promise that FFmpeg can seek
    /// backwards within an already-consumed stdout stream.</summary>
    internal (int NextUnread, int Target, bool Finished) Snapshot()
    {
        lock (_gate) return (_nextUnread, _latestTarget, _finished);
    }
}
