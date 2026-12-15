using System.Buffers;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Preview Engine 3.0: an independent, cancellable, full-quality paused
/// monitor frame. Realtime video and the existing frame LRU stay 960x540.
/// One bitmap is shown (plus at most one spare kept for reuse while paused)
/// and is never stored in the low-res still cache.
/// </summary>
public partial class MainWindow
{
    private readonly LatestOperation _refinement = new();
    private WriteableBitmap? _refinedPreviewBitmap;
    // The last refined bitmap, kept after a seek so the next refinement of
    // the same size reuses it instead of allocating another 33 MB at 4K.
    private WriteableBitmap? _spareRefinedBitmap;
    private int _refinedFrame = -1;
    private long _refinedRevision = -1;

    /// <param name="releaseMemory">Also free the spare bitmap: on playback,
    /// when the GPU takes over paused frames, and on close.</param>
    private void ClearHighFidelityStill(bool releaseMemory = false)
    {
        _refinement.Cancel();
        if (_viewerImage is not null && ReferenceEquals(
            _viewerImage.Source, _refinedPreviewBitmap))
            _viewerImage.Source = _previewBitmap;
        if (_refinedPreviewBitmap is { } shown)
        {
            if (!ReferenceEquals(_spareRefinedBitmap, shown))
                _spareRefinedBitmap?.Dispose();
            _spareRefinedBitmap = shown;
        }
        _refinedPreviewBitmap = null;
        if (releaseMemory)
        {
            _spareRefinedBitmap?.Dispose();
            _spareRefinedBitmap = null;
        }
        _refinedFrame = -1;
        _refinedRevision = -1;
    }

    /// <summary>True while the refined bitmap shows exactly this frame of
    /// the current project revision. A low-res still of the same frame
    /// must then not replace it.</summary>
    private bool RefinedStillCovers(double timelineTime) =>
        _refinedPreviewBitmap is not null && _viewerImage is not null &&
        ReferenceEquals(_viewerImage.Source, _refinedPreviewBitmap) &&
        _refinedRevision == _revision &&
        _refinedFrame == PreviewFrameConsistency.FrameAt(timelineTime,
            _project.SequenceSettings.FrameRate);

    private bool HighFidelityStillAvailable()
    {
        var target = HighFidelityPreviewPolicy.StillResolution(
            _project.SequenceSettings.Width, _project.SequenceSettings.Height,
            _previewResolutionMode);
        return target.Width > FfmpegMediaService.PreviewWidth;
    }

    private void ScheduleHighFidelityStill(int frame, double frameTime, long revision)
    {
        if (_closing || _playingRequested || !HighFidelityStillAvailable() ||
            _project.Clips.Count == 0)
        {
            ClearHighFidelityStill();
            return;
        }

        // Don't re-render an already-refined frame merely because another
        // UI control requested an identical still. (Graph changes without a
        // revision, such as viewer effect bypass, clear the refined frame.)
        if (_refinedPreviewBitmap is not null && _refinedFrame == frame &&
            _refinedRevision == revision)
            return;

        // Only cheap bookkeeping here: this runs on every scrub step. The
        // project snapshot is captured once the cursor has settled.
        ClearHighFidelityStill();
        var (width, height) = HighFidelityPreviewPolicy.StillResolution(
            _project.SequenceSettings.Width, _project.SequenceSettings.Height,
            _previewResolutionMode);
        var cancellation = _refinement.Start();
        _ = RefinePausedFrameAsync(frame, frameTime, revision,
            width, height, cancellation);
    }

    private async Task RefinePausedFrameAsync(int frame, double frameTime,
        long revision, int width, int height, LatestOperation.Lease cancellation)
    {
        var token = cancellation.Token;
        byte[]? pixels = null;
        try
        {
            var length = checked(width * height * 4);
            // Fast cached/seek preview appears first. A settled cursor gets
            // exactly one original-media high-quality render.
            await Task.Delay(220, token);
            // Never use proxy-substituted paths for full-fidelity inspection.
            var sequence = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                return !_closing && !_playingRequested && _refinement.IsCurrent(cancellation) &&
                    revision == _revision && PreviewFrameConsistency.FrameAt(_project.PlayheadSeconds,
                        _project.SequenceSettings.FrameRate) == frame
                    ? ApplyViewerEffectBypass(TimelineRenderService.Capture(_project))
                    : null;
            });
            if (sequence is null || frameTime >= sequence.DurationSeconds) return;

            // A paused scrub stream may be intentionally backpressured
            // after lookahead. Preempt only after its EXACT current frame
            // has reached the UI; otherwise a slow source could lose the
            // first visible low-res frame when refinement begins. Active
            // pointer motion cancels this refiner before it takes the slot.
            var eligible = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                if (_closing || _playingRequested || !_refinement.IsCurrent(cancellation) ||
                    revision != _revision || PreviewFrameConsistency.FrameAt(_project.PlayheadSeconds,
                        _project.SequenceSettings.FrameRate) != frame) return false;
                if (_scrubDecoderSession is not { } scrub) return true;
                // Register even if the 960x540 frame is not ready at the
                // end of the 220 ms debounce. MarkPresented() will close
                // its stream immediately once that exact frame appears.
                // Without this handoff the refiner waits for all lookahead
                // or an additional 650 ms idle expiry.
                scrub.RequestRefinerYield(frame);
                return true;
            });
            if (!eligible) return;
            await _stillDecodeGate.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                using var timer = RendererProfiler.Measure(
                    "High-quality paused still decode");
                pixels = ArrayPool<byte>.Shared.Rent(length);
                var buffer = pixels;
                await Task.Run(() => FfmpegTimelinePreviewPlayer.DecodeHighQualityStillAsync(
                    sequence, frameTime, width, height, buffer, token, _renderCache), token);
            }
            finally { _stillDecodeGate.Release(); }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // The refined frame reads original media only, so a proxy
                // finishing in the background does not make it stale.
                if (_closing || _playingRequested || token.IsCancellationRequested ||
                    !_refinement.IsCurrent(cancellation) ||
                    revision != _revision ||
                    PreviewFrameConsistency.FrameAt(_project.PlayheadSeconds,
                        _project.SequenceSettings.FrameRate) != frame)
                    return;

                var reuse = _spareRefinedBitmap is { } spare &&
                    spare.PixelSize == new PixelSize(width, height);
                var bitmap = reuse ? _spareRefinedBitmap! : new WriteableBitmap(
                    new PixelSize(width, height),
                    new Vector(96, 96), PixelFormats.Bgra8888,
                    AlphaFormat.Opaque);
                if (reuse) _spareRefinedBitmap = null;
                try
                {
                    using (var framebuffer = bitmap.Lock())
                    {
                        var rowBytes = checked(width * 4);
                        if (framebuffer.RowBytes == rowBytes)
                            Marshal.Copy(pixels, 0, framebuffer.Address, length);
                        else
                            for (var y = 0; y < height; y++)
                                Marshal.Copy(pixels, y * rowBytes,
                                    IntPtr.Add(framebuffer.Address,
                                        y * framebuffer.RowBytes), rowBytes);
                    }
                    if (!ReferenceEquals(_refinedPreviewBitmap, bitmap))
                        _refinedPreviewBitmap?.Dispose();
                    _refinedPreviewBitmap = bitmap;
                    _refinedFrame = frame;
                    _refinedRevision = revision;
                    if (_viewerImage is not null)
                    {
                        _viewerImage.Source = bitmap;
                        _viewerImage.IsVisible = true;
                        _viewerImage.InvalidateVisual();
                        _timelineAcceptanceSubmission?.Invoke(frame, "Refined software submission", true);
                    }
                    if (_previewPlaceholder is not null)
                        _previewPlaceholder.IsVisible = false;
                    SetViewerPreviewFeedback(
                        $"Paused • original-media quality • {width}×{height}");
                }
                catch
                {
                    bitmap.Dispose();
                    throw;
                }
            }).GetTask();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            // The low-resolution preview remains valid and visible.
            // Log while the operation still owns the request; a posted
            // callback would run after the thread-safe completion below.
            if (!token.IsCancellationRequested && _refinement.IsCurrent(cancellation))
                DiagnosticsLog.Write("High-quality still refinement failed", ex);
        }
        finally
        {
            if (pixels is not null) ArrayPool<byte>.Shared.Return(pixels);
            // Thread-safe completion must not depend on the dispatcher
            // continuing to pump after window shutdown.
            _refinement.Complete(cancellation);
        }
    }
}
