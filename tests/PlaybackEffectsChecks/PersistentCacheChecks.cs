using CrypticVideo.Services;

namespace CrypticVideo.Tests;

internal static class PersistentCacheChecks
{
    internal static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "cv-derived-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "source.fake");
            File.WriteAllText(source, "first source");
            var timeline = Path.Combine(root, "timeline");
            var analysis = Path.Combine(root, "analysis");
            Directory.CreateDirectory(timeline);
            Directory.CreateDirectory(analysis);
            var budget = new PersistentCacheBudget(timeline, 200_000, 8, analysis);
            var store = new TimelineDerivedCache(timeline, budget);
            var token = CancellationToken.None;
            var audioCalls = 0;
            Task<float[]> Audio(CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                audioCalls++;
                return Task.FromResult(Enumerable.Repeat(.25f, TimelineMediaDecoder.PeaksPerChunk).ToArray());
            }
            var first = await store.AudioAsync(source, 0, Audio, token);
            var reopened = new TimelineDerivedCache(timeline,
                new PersistentCacheBudget(timeline, 200_000, 8, analysis));
            var hit = await reopened.AudioAsync(source, 0, Audio, token);
            Require(audioCalls == 1 && first.SequenceEqual(hit), "waveform did not survive reopening");

            var wave = Directory.GetFiles(timeline, "*.wave.v1.bin").Single();
            var bytes = File.ReadAllBytes(wave);
            bytes[^1] ^= 0xff;
            File.WriteAllBytes(wave, bytes);
            await reopened.AudioAsync(source, 0, Audio, token);
            Require(audioCalls == 2, "corrupt waveform was returned");
            await reopened.AudioAsync(source, 0, Audio, token);
            Require(audioCalls == 2, "corrupt waveform was not replaced");
            File.AppendAllText(source, "changed");
            await reopened.AudioAsync(source, 0, Audio, token);
            Require(audioCalls == 3, "changed source reused old waveform");

            // The filesystem stamp alone is not sufficient: an explicit
            // recording replacement can preserve path, size and timestamp.
            await reopened.AudioAsync(source, 0, Audio, token, sourceGeneration: "replacement");
            Require(audioCalls == 4, "recording generation reused old waveform");
            await store.AudioAsync(source, 0, Audio, token, sourceGeneration: "replacement");
            Require(audioCalls == 4, "recording generation was not persisted");

            var videoCalls = 0;
            Task<byte[][]> Video(CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                videoCalls++;
                var frame = new byte[TimelineMediaDecoder.ThumbnailFrameBytes];
                frame[0] = 123;
                return Task.FromResult(new[] { frame });
            }
            var thumb = await store.VideoAsync(source, 0, 100, Video, token);
            var thumbHit = await reopened.VideoAsync(source, 0, 100, Video, token);
            Require(videoCalls == 1 && thumb[0].SequenceEqual(thumbHit[0]), "thumbnail did not survive reopening");
            await reopened.VideoAsync(source, 0, 101, Video, token);
            Require(videoCalls == 2, "distinct trim positions collided");
            await reopened.VideoAsync(source, 0, -1, Video, token);
            Require(videoCalls == 3, "filmstrip collided with single frame");
            await reopened.VideoAsync(source, 0, 100, Video, token, sourceGeneration: "replacement");
            Require(videoCalls == 4, "recording generation reused old thumbnail");

            var unknown = Path.Combine(timeline, "do-not-delete.txt");
            File.WriteAllText(unknown, "user data");
            var orphan = Path.Combine(timeline,
                new string('a', 64) + ".wave.v1.bin." + Guid.NewGuid().ToString("N") + ".cvstage");
            File.WriteAllText(orphan, "incomplete publication");
            var analysisPath = Path.Combine(analysis, new string('b', 64) + ".scene.jsonl");
            var beforeEviction = Directory.GetFiles(timeline, "*.bin").Length;
            await budget.PublishAsync(analysisPath, new byte[140_000], () => true, token);
            Require(File.Exists(analysisPath) && File.Exists(unknown) && !File.Exists(orphan),
                "shared eviction or interrupted publication recovery failed");
            Require(Directory.GetFiles(timeline, "*.bin").Length < beforeEviction,
                "analysis publication did not evict timeline data");
            var total = Directory.GetFiles(timeline, "*.bin").Concat(Directory.GetFiles(analysis, "*.jsonl"))
                .Sum(path => new FileInfo(path).Length);
            Require(total <= 200_000, "combined quota exceeded");

            // A cancelled or stale replacement must preserve the old entry.
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try
            {
                await budget.PublishAsync(analysisPath, new byte[1], () => true, cancelled.Token);
                throw new Exception("cancelled write succeeded");
            }
            catch (OperationCanceledException) { }
            try
            {
                await budget.PublishAsync(analysisPath, new byte[1], () => false, token);
                throw new Exception("stale write succeeded");
            }
            catch (InvalidDataException) { }
            Require(new FileInfo(analysisPath).Length == 140_000, "previous publication was damaged");

            // Concurrent owners, including independent store instances, must
            // not each admit a full independent disk budget.
            var other = new PersistentCacheBudget(timeline, 200_000, 8, analysis);
            var second = Path.Combine(analysis, new string('c', 64) + ".audio.jsonl");
            var third = Path.Combine(timeline, new string('d', 64) + ".thumb.v1.bin");
            await Task.WhenAll(budget.PublishAsync(second, new byte[120_000], () => true, token),
                other.PublishAsync(third, new byte[120_000], () => true, token));
            total = Directory.GetFiles(timeline, "*.bin").Concat(Directory.GetFiles(analysis, "*.jsonl"))
                .Sum(path => new FileInfo(path).Length);
            Require(total <= 200_000, "concurrent publications exceeded shared budget");

            // Cache write failures remain a miss, not an editing failure.
            var blocked = Path.Combine(root, "not-a-directory");
            File.WriteAllText(blocked, "blocked");
            var unavailable = new TimelineDerivedCache(blocked, new PersistentCacheBudget(blocked));
            var result = await unavailable.AudioAsync(source, 99, Audio, token);
            Require(result.Length == TimelineMediaDecoder.PeaksPerChunk,
                "unavailable cache prevented decode");

            // An oversized optional cache product must never turn a
            // successful decode into an error.
            var tinyRoot = Path.Combine(root, "tiny");
            var tiny = new TimelineDerivedCache(tinyRoot, new PersistentCacheBudget(tinyRoot, 128));
            var oversized = await tiny.AudioAsync(source, 0, Audio, token);
            Require(oversized.Length == TimelineMediaDecoder.PeaksPerChunk &&
                !Directory.Exists(tinyRoot), "oversized optional cache entry blocked decode");

            // A publication superseded while staging must not evict valid
            // unrelated entries to make room for its abandoned payload.
            var stageRoot = Path.Combine(root, "stage");
            var stageBudget = new PersistentCacheBudget(stageRoot, 100);
            var keep = Path.Combine(stageRoot, new string('e', 64) + ".wave.v1.bin");
            var stale = Path.Combine(stageRoot, new string('f', 64) + ".wave.v1.bin");
            await stageBudget.PublishAsync(keep, new byte[100], () => true, token);
            int checks = 0;
            try
            {
                await stageBudget.PublishAsync(stale, new byte[100], () => ++checks == 1, token);
                throw new Exception("superseded staged write succeeded");
            }
            catch (InvalidDataException) { }
            Require(File.Exists(keep) && !File.Exists(stale) &&
                Directory.GetFiles(stageRoot, "*.cvstage").Length == 0,
                "stale staged write evicted valid cache data");

            // Production mode must deliver a cold decoded result without
            // acquiring the publication lock, even when another editor
            // holds it. Cancellation retires queued work before publication.
            var asyncRoot = Path.Combine(root, "background");
            Directory.CreateDirectory(asyncRoot);
            var asyncStore = new TimelineDerivedCache(asyncRoot,
                new PersistentCacheBudget(asyncRoot), backgroundWrites: true);
            using (var stop = new CancellationTokenSource())
            using (var heldLock = new FileStream(Path.Combine(asyncRoot, ".publish.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                try
                {
                    var decoded = await asyncStore.AudioAsync(source, 0, Audio, stop.Token)
                        .WaitAsync(TimeSpan.FromSeconds(5));
                    Require(decoded.Length == TimelineMediaDecoder.PeaksPerChunk &&
                        asyncStore.PendingWrites > 0, "visible decode waited for cache publication");
                    Require(Directory.GetFiles(asyncRoot, "*.bin").Length == 0,
                        "background writer ignored exclusive publication lock");
                }
                finally
                {
                    stop.Cancel();
                    var deadline = System.Diagnostics.Stopwatch.StartNew();
                    while (asyncStore.PendingWrites != 0 && deadline.Elapsed < TimeSpan.FromSeconds(10))
                        await Task.Delay(10);
                    Require(asyncStore.PendingWrites == 0, "cancelled background writer retained a slot");
                }
            }
            Require(Directory.GetFiles(asyncRoot, "*.bin").Length == 0, "cancelled cache writer published");

            // A source replaced during decode cannot poison the old identity.
            try
            {
                await reopened.AudioAsync(source, 100, async ct =>
                {
                    File.AppendAllText(source, "mid-decode change");
                    return await Audio(ct);
                }, token);
                throw new Exception("source replacement accepted");
            }
            catch (IOException) { }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void Require(bool value, string reason)
    {
        if (!value) throw new InvalidOperationException(reason);
    }
}
