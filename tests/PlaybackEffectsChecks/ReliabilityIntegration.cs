using System.Diagnostics;
using System.Security.Cryptography;
using CrypticVideo.Models;
using CrypticVideo.Services;

// Optional actual FFmpeg integration. Uses disposable, generated media only;
// no audio endpoint, native GPU, or third-party plugin is required.
internal static class ReliabilityIntegration
{
    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private sealed class InlineProgress(Action<RenderProgress> callback) : IProgress<RenderProgress>
    {
        public void Report(RenderProgress value) => callback(value);
    }

    internal static async Task RunAsync(int seed, int rounds)
    {
        var root = Environment.GetEnvironmentVariable("CRYPTICVIDEO_STRESS_ARTIFACTS") ?? Path.GetTempPath();
        var folder = Path.Combine(root, "integration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        // Keep all production staging scripts under the disposable fixture.
        Environment.SetEnvironmentVariable("TEMP", folder);
        Environment.SetEnvironmentVariable("TMP", folder);
        try
        {
            using var setup = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var sourceA = Path.Combine(folder, "moving-a.mp4");
            var sourceB = Path.Combine(folder, "moving-b.mp4");
            await Generate(sourceA, false, setup.Token);
            await Generate(sourceB, true, setup.Token);
            var paths = new[] { sourceA, sourceB };
            var projects = new string[2];
            for (var i = 0; i < paths.Length; i++)
            {
                var asset = await FfmpegMediaService.ProbeAsync(paths[i], setup.Token);
                Require(asset.HasVideo && asset.DurationSeconds >= 7, "Generated source probe failed.");
                var project = new EditorProject { ProjectName = "Stress project " + i };
                project.Media.Add(asset);
                project.Clips.Add(new TimelineClip { Name = "moving", MediaId = asset.Id,
                    TrackIndex = 2, Duration = 6 });
                projects[i] = Path.Combine(folder, "project-" + i + ".crypticvideo");
                await ProjectFileService.SaveAsync(ProjectFileService.Capture(project, projects[i],
                    false, 300, 300), projects[i], setup.Token);
            }

            var random = new Random(seed);
            var destination = Path.Combine(folder, "delivery.mp4");
            var referenceHashes = new Dictionary<(int Project, int Frame), byte[]>();
            using var player = new FfmpegTimelinePreviewPlayer { ResolutionMode = PreviewResolutionMode.Balanced };
            var cache = new CompositeStillCache();
            for (int round = 0; round < rounds; round++)
            {
                Console.WriteLine("integration round=" + round);
                ReliabilityCoverage.Measure(round, cache.EstimatedBytes);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                var token = deadline.Token;
                int which = round % 2;
                player.Stop();
                await player.DrainPlaybackAsync().WaitAsync(token);
                cache.Clear();
                var path = projects[which];
                var project = ProjectFileService.ToModel(await ProjectFileService.ReadAsync(path, token), path);
                Require(project.ProjectName == "Stress project " + which, "Project switch loaded wrong document.");
                var sequence = TimelineRenderService.Capture(project);
                int frame = round % 10 is 0 or 1 ? 25 : random.Next(5, 100);
                var position = SequenceTimecode.SecondsAt(frame, sequence.FrameRate);
                byte[]? direct = null;
                await FfmpegTimelinePreviewPlayer.DecodeStillBurstAsync(sequence, position, 1,
                    PreviewDecodeMode.Software, (_, pixels) =>
                    {
                        direct = pixels;
                        return Task.CompletedTask;
                    }, token, resolution: PreviewResolutionMode.Balanced);
                Require(direct is not null && direct.Length == FfmpegMediaService.FrameByteCount,
                    "Real decoder returned incomplete image.");
                var digest = SHA256.HashData(direct!);
                if (referenceHashes.TryGetValue((1 - which, frame), out var otherDigest))
                    Require(!otherDigest.SequenceEqual(digest), "Distinct project sources returned identical pixels.");
                if (referenceHashes.TryGetValue((which, frame), out var reference))
                    Require(reference.SequenceEqual(digest), "Repeated seek returned different pixels.");
                else referenceHashes[(which, frame)] = digest;
                cache.Store(round, frame, 0, direct!);
                Require(!cache.TryGet(round - 1, frame, 0, out _), "Previous project still was returned.");

                // Use an actual decoder window and cancel after the first frame
                // is received, not before a process starts.
                using (var abort = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    int received = 0;
                    try
                    {
                        await FfmpegTimelinePreviewPlayer.DecodeStillBurstAsync(sequence, position, 30,
                            PreviewDecodeMode.Software, (_, pixels) =>
                            {
                                Require(pixels.Length == FfmpegMediaService.FrameByteCount, "Truncated burst frame.");
                                long difference = 0;
                                for (int i = 0; i < pixels.Length; i += 4)
                                    difference += Math.Abs(pixels[i] - direct![i]) +
                                        Math.Abs(pixels[i + 1] - direct[i + 1]) +
                                        Math.Abs(pixels[i + 2] - direct[i + 2]);
                                Require(difference / (pixels.Length / 4d * 3) <= 10,
                                    "Real burst first frame differs from independent seek.");
                                received++;
                                abort.Cancel();
                                return Task.CompletedTask;
                            }, abort.Token, resolution: PreviewResolutionMode.Balanced);
                        throw new InvalidOperationException("Cancelled decoder completed successfully.");
                    }
                    catch (OperationCanceledException) when (received == 1 && !token.IsCancellationRequested) { }
                    Require(received == 1, "Decoder continued publishing after cancellation.");
                }

                // Actual software playback and bounded generation retirement.
                var frames = new List<(int Generation, double Time)>();
                var complete = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
                Func<PreviewFrame, Task> onFrame = f =>
                {
                    lock (frames) frames.Add((f.Generation, f.TimelineTime));
                    return Task.CompletedTask;
                };
                Action<int, double> onFinish = (_, time) => complete.TrySetResult(time);
                Action<int, string> onFailure = (_, message) =>
                    complete.TrySetException(new InvalidOperationException(message));
                player.FrameReady += onFrame;
                player.SegmentFinished += onFinish;
                player.PlaybackFailed += onFailure;
                try
                {
                    double end = position + .5;
                    int generation = player.Play(sequence, position, PreviewDecodeMode.Software, endAt: end);
                    var finished = await complete.Task.WaitAsync(token);
                    Require(Math.Abs(finished - end) < .04, "Playback completed at wrong position.");
                    lock (frames)
                        Require(frames.Count > 0 && frames.All(f => f.Generation == generation &&
                            f.Time >= position - .001 && f.Time < end + .001), "Wrong playback generation or frame range.");
                }
                finally
                {
                    player.Stop();
                    await player.DrainPlaybackAsync().WaitAsync(token);
                    player.FrameReady -= onFrame;
                    player.SegmentFinished -= onFinish;
                    player.PlaybackFailed -= onFailure;
                }

                // Interrupt active playback and switch documents while its
                // producer is still retiring. The next generation must not
                // inherit its frame queue or its admission lease.
                var firstFrame = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                Func<PreviewFrame, Task> onFirst = f =>
                {
                    firstFrame.TrySetResult(f.Generation);
                    return Task.CompletedTask;
                };
                Action<int, string> onRetiringFailure = (_, message) =>
                    firstFrame.TrySetException(new InvalidOperationException(message));
                player.FrameReady += onFirst;
                player.PlaybackFailed += onRetiringFailure;
                try
                {
                    var retiring = player.Play(sequence, 0, PreviewDecodeMode.Software);
                    Require(await firstFrame.Task.WaitAsync(token) == retiring, "Wrong retiring generation.");
                    player.Stop();
                    var otherPath = projects[1 - which];
                    var other = ProjectFileService.ToModel(
                        await ProjectFileService.ReadAsync(otherPath, token), otherPath);
                    var nextSequence = TimelineRenderService.Capture(other);
                    await player.DrainPlaybackAsync().WaitAsync(token);
                    Require(!player.IsPlaying && !PreviewFrameConsistency.AcceptPlayback(
                        retiring, false, player.Generation, 0, 0), "Retired playback generation remained acceptable.");
                    var replacement = await FfmpegTimelinePreviewPlayer.DecodeStillAsync(
                        nextSequence, 0, PreviewDecodeMode.Software, token);
                    Require(replacement is not null && replacement.Length == FfmpegMediaService.FrameByteCount,
                        "Replacement project could not decode after retirement.");
                }
                finally
                {
                    player.Stop();
                    await player.DrainPlaybackAsync().WaitAsync(token);
                    player.FrameReady -= onFirst;
                    player.PlaybackFailed -= onRetiringFailure;
                }

                // Edit/undo/redo, then save the result through the same project
                // path used by the next switch. Keep source timing valid.
                var clip = project.Clips[0];
                var selection = new[] { clip.Id };
                var before = TimelineState.Capture(project, selection);
                Require(TimelineEditTransaction.TryApply(project, before, () => selection, () =>
                {
                    clip.Duration = clip.Duration == 6 ? 5 : 6;
                    return true;
                }, out var after, out _, out _) && after is not null, "Session edit failed.");
                var history = new TimelineEditHistory();
                Require(history.Record(before, after!), "Session history missing.");
                history.Undo(after!)!.Restore(project);
                Require(before.SameClips(TimelineState.Capture(project, selection)), "Session undo differs.");
                history.Redo(before)!.Restore(project);
                await ProjectFileService.SaveAsync(ProjectFileService.Capture(project, path,
                    false, 300, 300), path, token);

                if (round == 0)
                {
                    var settings = new ExportSettings(destination, "libx264", 1920, 1080, 2000);
                    await TimelineRenderService.RenderAsync(sequence, settings, null, token);
                    var rendered = await FfmpegMediaService.ProbeAsync(destination, token);
                    Require(rendered.HasVideo && rendered.DurationSeconds >= 5, "Baseline export invalid.");
                }
                // Run real export cancellation repeatedly at a progress event
                // from the encoder's stdout, after actual encoding has begun.
                if (round % 5 == 0 || round == rounds - 1)
                {
                    var baseline = SHA256.HashData(await File.ReadAllBytesAsync(destination, token));
                    using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
                    bool encoding = false;
                    try
                    {
                        await TimelineRenderService.RenderAsync(sequence,
                            new ExportSettings(destination, "libx264", 1920, 1080, 2000),
                            new InlineProgress(p =>
                            {
                                if (p.Fraction <= 0 || p.Fraction >= 1) return;
                                encoding = true;
                                cancel.Cancel();
                            }), cancel.Token);
                        throw new InvalidOperationException("Interrupted export reported success.");
                    }
                    catch (OperationCanceledException) when (encoding && !token.IsCancellationRequested) { }
                    Require(encoding && baseline.SequenceEqual(SHA256.HashData(
                        await File.ReadAllBytesAsync(destination, token))), "Cancelled export replaced completed output.");
                    Require(!Directory.EnumerateFiles(folder, ".crypticvideo-*.mp4").Any(), "Export staging leaked.");
                }

                // Reopen the project while its source is absent, reject rendering,
                // restore media and ensure the same project renders again.
                if (round % 5 == 0)
                {
                    var offline = paths[which] + ".offline";
                    File.Move(paths[which], offline);
                    try
                    {
                        var reopened = ProjectFileService.ToModel(await ProjectFileService.ReadAsync(path, token), path);
                        Require(reopened.Clips.Count == 1, "Offline project lost its timeline.");
                        try { TimelineRenderService.Capture(reopened); throw new InvalidOperationException("Offline render accepted."); }
                        catch (FileNotFoundException) { }
                    }
                    finally { File.Move(offline, paths[which]); }
                    var corrupt = Path.Combine(folder, "corrupt.mp4");
                    await File.WriteAllTextAsync(corrupt, "not a media file", token);
                    try { await FfmpegMediaService.ProbeAsync(corrupt, token); throw new Exception("Corrupt media accepted."); }
                    catch (InvalidOperationException) { }
                    File.Delete(corrupt);
                    Require(TimelineRenderService.Capture(project).Clips.Count > 0, "Restored media did not recover.");
                }
                var snapshot = GlobalResourceManager.Shared.GetSnapshot();
                Require(snapshot.Active == 0 && snapshot.Waiting == 0 &&
                    AudioGraphAdmission.Shared.Snapshot == (0, 0, 0), "Session left resource leases outstanding.");
            }

            ReliabilityCoverage.Measure(rounds, cache.EstimatedBytes);
            // Corrupt the latest disposable project and use actual recovery
            // candidate selection. Existing good recovery copies must survive.
            using var recoveryDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var target = projects[0];
            var good = await ProjectFileService.ReadAsync(target, recoveryDeadline.Token);
            await ProjectFileService.SaveAsync(good, target, recoveryDeadline.Token);
            await File.WriteAllTextAsync(target, "{ truncated", recoveryDeadline.Token);
            var recovered = await RecoveryJournal.FirstValidAsync(target, recoveryDeadline.Token);
            Require(recovered is not null && recovered.Value.Document.ProjectName == "Stress project 0",
                "Recovery journal did not recover a readable prior project.");
            await ProjectFileService.SaveAsync(recovered!.Value.Document, target, recoveryDeadline.Token);
            Require((await ProjectFileService.ReadAsync(target, recoveryDeadline.Token)).ProjectName == "Stress project 0",
                "Recovered document could not be saved and reopened.");
        }
        catch
        {
            Console.Error.WriteLine("Preserved integration fixture: " + folder);
            throw;
        }
        Directory.Delete(folder, recursive: true);
    }

    private static async Task Generate(string path, bool alternate, CancellationToken token)
    {
        var info = new ProcessStartInfo(FfmpegMediaService.FindTool("ffmpeg"))
        {
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin",
            "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=30:duration=8",
            "-vf", alternate ? "hue=h=120" : "null", "-an", "-c:v", "libx264",
            "-pix_fmt", "yuv420p", "-y", path }) info.ArgumentList.Add(arg);
        await using var child = await ChildProcess.StartScheduledAsync(info, "Generate stress fixture",
            token, GlobalResourceManager.Priority.Normal);
        await child.WaitForSuccessAsync("Synthetic video generation failed", token);
    }
}
