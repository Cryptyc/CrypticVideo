using System.Diagnostics;

namespace CrypticVideo.Services;

/// <summary>
/// Bounded FFmpeg still/scrub IO, independent of the idle-target timeout.
/// A decoder may hang *inside* a frame read or while exiting even if there
/// are no more seek requests; never let it hold the editor's decode gate.
/// </summary>
internal static class ScrubProcessWatchdog
{
    internal static readonly TimeSpan FrameReadLimit =
        TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan ExitLimit =
        TimeSpan.FromSeconds(10);

    internal static async Task ReadFrameAsync(Process process,
        Memory<byte> destination, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(FrameReadLimit);
        using var interrupt = deadline.Token.Register(
            () => FfmpegMediaService.Kill(process));
        try
        {
            await process.StandardOutput.BaseStream.ReadExactlyAsync(
                destination, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new TimeoutException(
                "FFmpeg did not deliver a scrub frame within " +
                FrameReadLimit.TotalSeconds.ToString("0") + " seconds.");
        }
        catch (IOException ex) when (deadline.IsCancellationRequested &&
                                     !cancellation.IsCancellationRequested)
        {
            throw new TimeoutException(
                "FFmpeg stalled while delivering a scrub frame.", ex);
        }
    }

    internal static async Task WaitForExitAsync(Process process,
        CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(ExitLimit);
        using var interrupt = deadline.Token.Register(
            () => FfmpegMediaService.Kill(process));
        try
        {
            await process.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new TimeoutException(
                "FFmpeg did not shut down within " +
                ExitLimit.TotalSeconds.ToString("0") + " seconds.");
        }
    }
}
