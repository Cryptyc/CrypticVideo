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
/// One bitmap is retained and is never stored in the low-res still cache.
/// </summary>
public partial class MainWindow
{
    private CancellationTokenSource? _refineCancellation;
    private WriteableBitmap? _refinedPreviewBitmap;
    private int _refinedFrame = -1;
    private long _refinedRevision = -1;
    private int _refinedProxyRevision = -1;

    private void ClearHighFidelityStill()
    {
        _refineCancellation?.Cancel();
        _refineCancellation = null;
        if (_viewerImage is not null && ReferenceEquals(
            _viewerImage.Source, _refinedPreviewBitmap))
            _viewerImage.Source = _previewBitmap;
        _refinedPreviewBitmap?.Dispose();
        _refinedPreviewBitmap = null;
        _refinedFrame = -1;
        _refinedRevision = -1;
        _refinedProxyRevision = -1;
    }

    private bool HighFidelityStillAvailable()
    {
        var target = HighFidelityPreviewPolicy.StillResolution(
            _project.SequenceSettings.Width, _project.SequenceSettings.Height,
            _previewResolutionMode);
        return target.Width > FfmpegMediaService.PreviewWidth;
    }

    private void ScheduleHighFidelityStill(int frame, double frameTime,
        long revision, int proxyRevision)
    {
        if (_closing || _playingRequested || !HighFidelityStillAvailable() ||
            _project.Clips.Count == 0)
        {
            ClearHighFidelityStill();
            return;
        }

        // Don't re-render an already-refined frame merely because another
        // UI control requested an identical still.
        if (_refinedPreviewBitmap is not null && _refinedFrame == frame &&
            _refinedRevision == revision &&
            _refinedProxyRevision == proxyRevision)
            return;

        ClearHighFidelityStill();
        // Never use proxy-substituted paths for full-fidelity inspection.
        var sequence = ApplyViewerEffectBypass(
            TimelineRenderService.Capture(_project));
        if (frameTime >= sequence.DurationSeconds) return;
        var (width, height) = HighFidelityPreviewPolicy.StillResolution(
            sequence.Settings.Width, sequence.Settings.Height,
            _previewResolutionMode);
        var cancellation = new CancellationTokenSource();
        _refineCancellation = cancellation;
        _ = RefinePausedFrameAsync(sequence, frame, frameTime,
            revision, proxyRevision, width, height, cancellation);
    }

    private async Task RefinePausedFrameAsync(RenderSequence sequence,
        int frame, double frameTime, long revision, int proxyRevision,
        int width, int height, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            // Fast cached/seek preview appears first. A settled cursor gets
            // exactly one original-media high-quality render.
            await Task.Delay(220, token);
            await _stillDecodeGate.WaitAsync(token);
            byte[] pixels;
            try
            {
                token.ThrowIfCancellationRequested();
                using var timer = RendererProfiler.Measure(
                    "High-quality paused still decode");
                pixels = await FfmpegTimelinePreviewPlayer.DecodeHighQualityStillAsync(
                    sequence, frameTime, width, height, token);
            }
            finally { _stillDecodeGate.Release(); }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_closing || _playingRequested ||
                    !ReferenceEquals(_refineCancellation, cancellation) ||
                    !PreviewFrameConsistency.AcceptStill(
                        token.IsCancellationRequested, revision, _revision,
                        proxyRevision, _proxies.Revision) ||
                    PreviewFrameConsistency.FrameAt(_project.PlayheadSeconds,
                        _project.SequenceSettings.FrameRate) != frame)
                    return;

                var bitmap = new WriteableBitmap(
                    new PixelSize(width, height),
                    new Vector(96, 96), PixelFormats.Bgra8888,
                    AlphaFormat.Opaque);
                try
                {
                    using (var framebuffer = bitmap.Lock())
                    {
                        var rowBytes = checked(width * 4);
                        if (framebuffer.RowBytes == rowBytes)
                            Marshal.Copy(pixels, 0, framebuffer.Address,
                                pixels.Length);
                        else
                            for (var y = 0; y < height; y++)
                                Marshal.Copy(pixels, y * rowBytes,
                                    IntPtr.Add(framebuffer.Address,
                                        y * framebuffer.RowBytes), rowBytes);
                    }
                    _refinedPreviewBitmap?.Dispose();
                    _refinedPreviewBitmap = bitmap;
                    _refinedFrame = frame;
                    _refinedRevision = revision;
                    _refinedProxyRevision = proxyRevision;
                    if (_viewerImage is not null)
                    {
                        _viewerImage.Source = bitmap;
                        _viewerImage.IsVisible = true;
                        _viewerImage.InvalidateVisual();
                    }
                    if (_previewPlaceholder is not null)
                        _previewPlaceholder.IsVisible = false;
                    SetViewerPreviewFeedback(
                        $"Paused • original-media quality • {width}×{height}");
                    RendererProfiler.Observe("High-quality still pixels (MiB)",
                        pixels.Length / (1024d * 1024d));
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
            Dispatcher.UIThread.Post(() =>
            {
                if (!_closing && !token.IsCancellationRequested &&
                    ReferenceEquals(_refineCancellation, cancellation))
                    DiagnosticsLog.Write("High-quality still refinement failed", ex);
            });
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_refineCancellation, cancellation))
                    _refineCancellation = null;
                cancellation.Dispose();
            });
        }
    }
}
