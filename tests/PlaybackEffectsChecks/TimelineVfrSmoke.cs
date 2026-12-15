using CrypticVideo.Services;

internal static class TimelineVfrSmoke
{
    internal static async Task RunAsync(string path)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        var media = await FfmpegMediaService.ProbeAsync(Path.GetFullPath(path));
        static void Near(double? actual, double expected, string label)
        {
            if (!actual.HasValue || Math.Abs(actual.Value - expected) > .002)
                throw new InvalidOperationException($"{label}: expected {expected}, got {actual}");
        }
        // Fixture timestamps: 0, .04, .12, 3.20. The final gap exceeds the
        // original two-second forward probe, forcing a directional expansion.
        Near(await FfmpegMediaService.ProbeVideoFrameTimeAsync(media, .08, token), .04, "floor");
        Near(await FfmpegMediaService.ProbeAdjacentVideoFrameTimeAsync(media, .04, 1, token), .12, "next");
        Near(await FfmpegMediaService.ProbeAdjacentVideoFrameTimeAsync(media, .12, 1, token), 3.20, "sparse next");
        Near(await FfmpegMediaService.ProbeAdjacentVideoFrameTimeAsync(media, 3.20, -1, token), .12, "sparse previous");
        using var cache = new TrimSourceFrameCache();
        var frame = await cache.ReadFrameAsync(media, .08, token);
        Near(frame?.Time, .04, "verified frame timestamp");
        if (frame?.Pixels.Length != FfmpegMediaService.FrameByteCount)
            throw new InvalidOperationException("No verified pixels.");
        var second = await cache.ReadFrameAsync(media, .08, token);
        if (!ReferenceEquals(frame, second)) throw new InvalidOperationException("Exact frame not reused.");
    }
}
