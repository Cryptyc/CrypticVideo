using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using CrypticVideo.Models;
using CrypticVideo.Services;

internal static class ReliabilityStress
{
    private static readonly string[] Scenarios =
        ["resources", "audio-admission", "editing-persistence", "scrub-generations", "large-timeline-cache", "gpu-admission", "helper-faults", "runner-lifetime", "deep-history", "cache-cycles", "runner-regression"];
    private static readonly TimeSpan CaseTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(15);

    internal static bool IsMode(string[] args) => args.Length > 0 && args[0] is
        "--reliability-stress" or "--reliability-integration" or "--reliability-stress-worker" or "--reliability-stress-helper";

    internal static async Task<int> RunAsync(string[] args)
    {
        try
        {
            if (args[0] == "--reliability-stress-helper")
            {
                if (args.Length == 4 && args[1] == "save-crash" &&
                    Enum.TryParse<ProjectFileService.SaveStage>(args[3], out var crashStage) &&
                    Enum.IsDefined(crashStage))
                {
                    if (await Console.In.ReadLineAsync() != "START") return 2;
                    var path = args[2];
                    var project = ProjectFileService.ToModel(await ProjectFileService.ReadAsync(path), path);
                    project.ProjectName = "uncommitted crash";
                    await ProjectFileService.SaveWithCheckpointsAsync(
                        ProjectFileService.Capture(project, path, false, 300, 300), path, stage =>
                        {
                            if (stage != crashStage) return;
                            Console.WriteLine("SAVE-READY");
                            Thread.Sleep(Timeout.Infinite);
                        }, CancellationToken.None);
                    return 1; // A successful write without reaching the checkpoint is failure.
                }
                if (args.Length != 2) return 2;
                if (args[1] == "flood")
                {
                    for (var i = 0; i < 2048; i++) Console.Error.WriteLine(new string('x', 128));
                    Console.Error.WriteLine("END-OF-ERROR-TAIL");
                    return 17;
                }
                if (args[1] == "contained-stall")
                {
                    if (await Console.In.ReadLineAsync() != "START") return 2;
                    Console.WriteLine("READY");
                    await Task.Delay(Timeout.InfiniteTimeSpan);
                }
                if (args[1] == "owner")
                {
                    if (await Console.In.ReadLineAsync() != "START") return 2;
                    using var job = new StressProcessJob();
                    using var child = Process.Start(Self("--reliability-stress-helper", "contained-stall"))!;
                    job.Assign(child);
                    await child.StandardInput.WriteLineAsync("START");
                    child.StandardInput.Close();
                    if (await child.StandardOutput.ReadLineAsync() != "READY") return 1;
                    Console.WriteLine(child.Id);
                    await Task.Delay(Timeout.InfiniteTimeSpan);
                }
                if (args[1] == "stall")
                {
                    Console.WriteLine("READY");
                    await Task.Delay(Timeout.InfiniteTimeSpan);
                }
                return 2;
            }
            if (args[0] == "--reliability-stress-worker")
            {
                if (args.Length != 4 || !(Scenarios.Contains(args[1]) || args[1] == "integration") ||
                    !int.TryParse(args[2], out var workerSeed) ||
                    !int.TryParse(args[3], out var workerRounds) || workerRounds is < 1 or > 10000)
                    return 2;
                if (await Console.In.ReadLineAsync() != "START") return 2;
                Console.WriteLine($"BEGIN {args[1]} seed={workerSeed} rounds={workerRounds}");
                switch (args[1])
                {
                    case "resources": await Resources(workerSeed, workerRounds); break;
                    case "audio-admission": await Audio(workerSeed, workerRounds); break;
                    case "editing-persistence": await Editing(workerSeed, workerRounds); break;
                    case "scrub-generations": await Scrub(workerSeed, workerRounds); break;
                    case "large-timeline-cache": LargeTimeline(workerSeed, workerRounds); break;
                    case "gpu-admission": await Gpu(workerRounds); break;
                    case "helper-faults": await Helpers(workerRounds); break;
                    case "runner-lifetime": await RunnerLifetime(); break;
                    case "integration": await ReliabilityIntegration.RunAsync(workerSeed, workerRounds); break;
                    case "deep-history": ReliabilityCoverage.DeepHistory(workerRounds); break;
                    case "cache-cycles": ReliabilityCoverage.CacheCycles(workerSeed, workerRounds); break;
                    case "runner-regression": await RunnerRegression(); break;
                }
                ReliabilityCoverage.Measure(workerRounds, final: true);
                using (var self = Process.GetCurrentProcess())
                    Console.WriteLine($"METRICS managedAllocatedBytes={GC.GetTotalAllocatedBytes()} peakWorkingSetBytes={self.PeakWorkingSet64}");
                Console.WriteLine("PASS " + args[1]);
                if (Environment.GetEnvironmentVariable("CRYPTICVIDEO_STRESS_COMPLETION") is { } completion)
                    await File.WriteAllTextAsync(completion, JsonSerializer.Serialize(new
                    {
                        Scenario = args[1], Rounds = workerRounds,
                        Completed = args[1] is "runner-lifetime" or "runner-regression" ? 1 :
                            args[1] == "deep-history" ? Math.Max(120, workerRounds) : workerRounds
                    }));
                return 0;
            }
            int seed = 142026, rounds = args[0] == "--reliability-integration" ? 20 : 100;
            if (args.Length > 4 ||
                (args.Length >= 2 && !int.TryParse(args[1], out seed)) ||
                (args.Length >= 3 && (!int.TryParse(args[2], out rounds) || rounds is < 1 or > 10000)))
            {
                Console.Error.WriteLine("Usage: --reliability-stress|--reliability-integration [seed] [rounds 1..10000] [report-root]");
                return 2;
            }
            var root = Path.GetFullPath(args.Length == 4 ? args[3] :
                Path.Combine(Path.GetTempPath(), "CrypticVideo-reliability"));
            var folder = Path.Combine(root, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" +
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            return await RunParent(seed, rounds, folder,
                args[0] == "--reliability-integration" ? ["integration"] : Scenarios);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static ProcessStartInfo Self(params string[] args)
    {
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("Missing process path.");
        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        };
        // Supports apphost.exe and dotnet <assembly.dll>.
        if (Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    private sealed record Result(string Scenario, string Status, int? ExitCode,
        double Seconds, string Stdout, string Stderr, string? Error);

    private static async Task<int> RunParent(int seed, int rounds, string folder, string[] scenarios)
    {
        var results = new List<Result>();
        var report = Path.Combine(folder, "report.json");
        async Task Publish(bool complete)
        {
            var data = new
            {
                Schema = 1, Seed = seed, Rounds = rounds, Complete = complete,
                Runtime = Environment.Version.ToString(), OS = Environment.OSVersion.ToString(),
                Scenarios = scenarios, IntegrationTimeoutSeconds = 1800,
                Environment.ProcessorCount, CaseTimeoutSeconds = CaseTimeout.TotalSeconds,
                Passed = complete && results.Count == scenarios.Length && results.All(x => x.Status == "passed"),
                Results = results
            };
            await File.WriteAllTextAsync(report + ".tmp",
                JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(report + ".tmp", report, overwrite: true);
        }
        Console.WriteLine($"Reliability seed={seed} rounds={rounds} report={report}");
        using var cancelled = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) => { e.Cancel = true; cancelled.Cancel(); };
        Console.CancelKeyPress += cancelHandler;
        try
        {
            await Publish(false);
            foreach (var scenario in scenarios)
            {
                if (cancelled.IsCancellationRequested) return 1;
                var watch = Stopwatch.StartNew();
                string stdout = scenario + ".stdout.log", stderr = scenario + ".stderr.log";
                string status = "failed";
                string? error = null;
                int? exit = null;
                Process? process = null;
                StressProcessJob? job = null;
                Task? output = null, errors = null;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancelled.Token);
                deadline.CancelAfter(scenario == "integration" ? TimeSpan.FromMinutes(30) : CaseTimeout);
                await using var outFile = File.Create(Path.Combine(folder, stdout));
                await using var errFile = File.Create(Path.Combine(folder, stderr));
                try
                {
                    job = new StressProcessJob();
                    var info = Self("--reliability-stress-worker", scenario,
                        seed.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        rounds.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    info.Environment["CRYPTICVIDEO_STRESS_ARTIFACTS"] = folder;
                    process = Process.Start(info) ?? throw new InvalidOperationException("Failed to launch stress worker.");
                    // No test or descendant can start before strict assignment.
                    job.Assign(process);
                    output = process.StandardOutput.BaseStream.CopyToAsync(outFile);
                    errors = process.StandardError.BaseStream.CopyToAsync(errFile);
                    await process.StandardInput.WriteLineAsync("START");
                    process.StandardInput.Close();
                    await Task.WhenAll(process.WaitForExitAsync(), output, errors).WaitAsync(deadline.Token);
                    exit = process.ExitCode;
                    status = exit == 0 ? "passed" : "failed";
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                    status = cancelled.IsCancellationRequested ? "cancelled" : "timeout";
                    error = "Worker interrupted or exceeded its case deadline.";
                }
                catch (Exception ex) { error = ex.ToString(); }
                finally
                {
                    try
                    {
                        // Close the gate even if assignment failed.
                        if (process is not null)
                        {
                            try { process.StandardInput.Close(); } catch (ObjectDisposedException) { }
                            if (status == "passed" && job!.Active != 0)
                            {
                                status = "failed";
                                error = "Worker exited but descendants remained active.";
                            }
                            if (job is not null) await job.DrainAsync(OperationTimeout);
                            ChildProcess.Kill(process);
                            await process.WaitForExitAsync().WaitAsync(OperationTimeout);
                        }
                        if (output is not null && errors is not null)
                            await Task.WhenAll(output, errors).WaitAsync(OperationTimeout);
                    }
                    catch (Exception ex)
                    {
                        status = "cleanup-failed";
                        error = (error ?? "") + " Cleanup: " + ex;
                    }
                    finally { job?.Dispose(); process?.Dispose(); }
                }
                results.Add(new(scenario, status, exit, watch.Elapsed.TotalSeconds, stdout, stderr, error));
                Console.WriteLine($"{status.ToUpperInvariant()} {scenario} ({watch.Elapsed.TotalSeconds:F2}s)");
                await Publish(false);
                if (status is "cleanup-failed" or "cancelled" || cancelled.IsCancellationRequested) return 1;
            }
            await Publish(true);
            return results.All(x => x.Status == "passed") ? 0 : 1;
        }
        finally { Console.CancelKeyPress -= cancelHandler; }
    }

    private static async Task RunnerLifetime()
    {
        // The outer case job is only a safety net: assert the inner owner's
        // kill-on-close job stops its child before outer cleanup happens.
        using var deadline = new CancellationTokenSource(OperationTimeout);
        using var owner = Process.Start(Self("--reliability-stress-helper", "owner"))!;
        await owner.StandardInput.WriteLineAsync("START");
        owner.StandardInput.Close();
        var line = await owner.StandardOutput.ReadLineAsync(deadline.Token);
        Require(int.TryParse(line, out var pid), "Owner did not report a ready descendant.");
        using var child = Process.GetProcessById(pid);
        _ = child.Handle; // Hold the original process handle across termination.
        owner.Kill(); // Deliberately kill only the owner, not its process tree.
        await owner.WaitForExitAsync(deadline.Token);
        await child.WaitForExitAsync(deadline.Token);
        Require(child.HasExited, "Descendant survived abrupt parent termination.");
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static void Step(int round)
    {
        if (round % 25 == 0) Console.WriteLine($"round={round}");
        ReliabilityCoverage.Measure(round);
    }

    private static void Empty(GlobalResourceManager manager)
    {
        var s = manager.GetSnapshot();
        Require(s.Active == 0 && s.Waiting == 0 && s.CpuInUse == 0 && s.DiskInUse == 0 &&
            manager.GetJobs().Count == 0, "Finite helper leases or queued jobs leaked.");
    }

    private static async Task Resources(int seed, int rounds)
    {
        var random = new Random(seed);
        var manager = new GlobalResourceManager(6, 4);
        for (int round = 0; round < rounds; round++)
        {
            Step(round);
            using var stop = new CancellationTokenSource(OperationTimeout);
            // Prove pressure admission with spare resources, not saturation.
            manager.ApplyPressure(true, true, true);
            using (var normal = await manager.AcquireAsync(GlobalResourceManager.Priority.Normal, 1, 1, stop.Token))
            {
                var low = manager.AcquireAsync(GlobalResourceManager.Priority.Low, 1, 1, stop.Token);
                var idle = manager.AcquireAsync(GlobalResourceManager.Priority.Idle, 1, 1, stop.Token);
                Require(!low.IsCompleted && !idle.IsCompleted, "Pressure admitted speculative work despite spare capacity.");
                using (var visible = await manager.AcquireAsync(GlobalResourceManager.Priority.Visible, 1, 1, stop.Token))
                {
                    var pressure = manager.GetSnapshot();
                    Require(pressure.Active == 2 && pressure.CpuLimit == 3 && pressure.DiskLimit == 2,
                        "Pressure removed interactive headroom or did not shrink capacity.");
                }
                manager.ApplyPressure(false, false, false);
                using (var resumed = await low.WaitAsync(stop.Token))
                    Require(!idle.IsCompleted, "Idle work overlapped active work.");
                normal.Dispose();
                using var idleLease = await idle.WaitAsync(stop.Token);
            }
            Empty(manager);
            // Saturate the manager, then race queued cancellations against release.
            using var held = await manager.AcquireAsync(GlobalResourceManager.Priority.Visible, 6, 4, stop.Token);
            manager.ApplyPressure(true, true, true);
            var specs = Enumerable.Range(0, 16).Select(i => (
                Priority: (GlobalResourceManager.Priority)random.Next(4),
                Cpu: random.Next(1, 3), Disk: random.Next(1, 3),
                Cancel: random.Next(3) == 0, Delay: random.Next(4), Id: i)).ToArray();
            var tokens = specs.Select(_ => CancellationTokenSource.CreateLinkedTokenSource(stop.Token)).ToArray();
            try
            {
                var pending = specs.Select(s => manager.AcquireAsync(s.Priority, s.Cpu, s.Disk,
                    tokens[s.Id].Token, "stress-" + s.Id)).ToArray();
                Require(manager.GetSnapshot().Waiting == specs.Length, "Saturated manager admitted queued work.");
                var workers = specs.Select(async s =>
                {
                    try
                    {
                        using var lease = await pending[s.Id];
                        var snapshot = manager.GetSnapshot();
                        Require(snapshot.CpuInUse is >= 0 and <= 6 && snapshot.DiskInUse is >= 0 and <= 4,
                            "Resource hard cap exceeded.");
                        await Task.Delay(s.Delay, stop.Token);
                        // Multiple completion paths may dispose the same lease.
                        await Task.WhenAll(Task.Run(lease.Dispose), Task.Run(lease.Dispose));
                    }
                    catch (OperationCanceledException) when (tokens[s.Id].IsCancellationRequested && !stop.IsCancellationRequested) { }
                }).ToArray();
                var cancel = Task.Run(async () =>
                {
                    foreach (var s in specs.Where(x => x.Cancel))
                    {
                        await Task.Yield();
                        tokens[s.Id].Cancel();
                    }
                });
                manager.ApplyPressure(false, false, false);
                held.Dispose();
                await Task.WhenAll(workers.Append(cancel)).WaitAsync(stop.Token);
                Empty(manager);
            }
            finally
            {
                manager.ApplyPressure(false, false, false);
                foreach (var token in tokens) { token.Cancel(); token.Dispose(); }
            }
        }
    }

    private static async Task Audio(int seed, int rounds)
    {
        var random = new Random(seed ^ 0x451);
        var admission = new AudioGraphAdmission(12);
        for (int round = 0; round < rounds; round++)
        {
            Step(round);
            using var deadline = new CancellationTokenSource(OperationTimeout);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var cost = random.Next(6, 12);
            using var primary = await admission.AcquirePrimaryAsync(cost, deadline.Token);
            Require(admission.TryAcquireReplacement(12 - cost, true) is null,
                "Pressure admitted replacement despite available capacity.");
            using var replacement = admission.TryAcquireReplacement(12 - cost, false)
                ?? throw new InvalidOperationException("Replacement unexpectedly rejected.");
            Require(admission.TryAcquireReplacement(1, false) is null, "Third graph admitted.");
            var pending = admission.AcquirePrimaryAsync(12, cancel.Token);
            Require(!pending.IsCompleted && admission.Snapshot.WaitingPrimary == 1, "Primary failed to queue.");
            Require(admission.TryAcquireReplacement(1, true) is null, "Pressure admitted speculation.");
            if (random.Next(2) == 0)
            {
                await Task.WhenAll(Task.Run(cancel.Cancel), Task.Run(replacement.Dispose),
                    Task.Run(primary.Dispose));
            }
            else
            {
                replacement.Dispose();
                Require(admission.TryAcquireReplacement(1, false) is null, "Replacement bypassed waiting primary.");
                primary.Dispose();
            }
            try
            {
                using var next = await pending.WaitAsync(deadline.Token);
                Require(admission.Snapshot.Graphs == 1 && admission.Snapshot.Cost == 12,
                    "Incorrect accounting after graph handoff.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested && !deadline.IsCancellationRequested) { }
            Require(admission.Snapshot == (0, 0, 0), "Persistent audio admission leaked.");
        }
    }

    private static async Task Editing(int seed, int rounds)
    {
        var random = new Random(seed ^ 0x852);
        var folder = Path.Combine(Environment.GetEnvironmentVariable("CRYPTICVIDEO_STRESS_ARTIFACTS")
            ?? Path.GetTempPath(), "cv-stress-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "project.crypticvideo");
        try
        {
            var project = new EditorProject();
            var media = new MediaAsset { FilePath = Path.Combine(folder, "offline.mp4"),
                DurationSeconds = 600, HasVideo = true, Width = 1920, Height = 1080, FramesPerSecond = 30 };
            project.Media.Add(media);
            for (int i = 0; i < 128; i++)
                project.Clips.Add(new TimelineClip { Name = "clip-" + i, MediaId = media.Id,
                    TrackIndex = 2, Start = i * 4, Duration = 3 });
            ReliabilityCoverage.EnrichProject(project);
            var history = new TimelineEditHistory();
            for (int round = 0; round < rounds; round++)
            {
                Step(round);
                var index = random.Next(project.Clips.Count);
                var clip = project.Clips[index];
                var selected = new[] { clip.Id };
                var before = TimelineState.Capture(project, selected);
                var changed = TimelineEditTransaction.TryApply(project, before, () => selected, () =>
                {
                    clip.Duration = clip.Duration == 3 ? 2 : 3;
                    if (round % 4 == 0) throw new InvalidOperationException("Injected transaction fault.");
                    return true;
                }, out var after, out var error, out var restored);
                if (round % 4 == 0)
                {
                    Require(!changed && restored && after is null && error is InvalidOperationException &&
                        before.SameClips(TimelineState.Capture(project, selected)), "Faulted edit was not rolled back.");
                }
                else
                {
                    Require(changed && after is not null && history.Record(before, after), "Valid edit was lost.");
                    history.Undo(after!)!.Restore(project);
                    Require(before.SameClips(TimelineState.Capture(project, selected)), "Undo diverged.");
                    history.Redo(before)!.Restore(project);
                    Require(after!.SameClips(TimelineState.Capture(project, selected)), "Redo diverged.");
                }
                // Bound disk work during long soaks, but always save the final state.
                if (round % 10 != 0 && round != rounds - 1) continue;
                using var deadline = new CancellationTokenSource(OperationTimeout);
                var doc = ProjectFileService.Capture(project, path, false, 300, 300);
                await ProjectFileService.SaveAsync(doc, path, deadline.Token);
                var loaded = await ProjectFileService.ReadAsync(path, deadline.Token);
                ReliabilityCoverage.CheckFingerprint(project, doc, path, loaded);
                var reopened = ProjectFileService.ToModel(loaded, path);
                Require(project.Clips.Select(c => (c.Id, c.MediaId, c.TrackIndex, c.Start, c.Duration, c.SourceIn, c.Name))
                    .SequenceEqual(reopened.Clips.Select(c =>
                        (c.Id, c.MediaId, c.TrackIndex, c.Start, c.Duration, c.SourceIn, c.Name))) &&
                    reopened.Media.Count == project.Media.Count, "Saved timeline diverged on reload.");
                var original = await File.ReadAllBytesAsync(path, deadline.Token);
                var name = project.ProjectName;
                project.ProjectName = "uncommitted-" + round;
                var modified = ProjectFileService.Capture(project, path, false, 300, 300);
                project.ProjectName = name;
                foreach (var target in Enum.GetValues<ProjectFileService.SaveStage>())
                {
                    using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                    bool reached = false;
                    try
                    {
                        await ProjectFileService.SaveWithCheckpointsAsync(modified, path, stage =>
                        {
                            if (stage != target) return;
                            reached = true;
                            cancelled.Cancel();
                        }, cancelled.Token);
                        throw new InvalidOperationException("Interrupted save succeeded at " + target);
                    }
                    catch (OperationCanceledException) when (reached && !deadline.IsCancellationRequested) { }
                    Require(reached && original.SequenceEqual(await File.ReadAllBytesAsync(path, deadline.Token)),
                        "Interrupted save replaced the last good file at " + target);
                    var readable = await ProjectFileService.ReadAsync(path, deadline.Token);
                    Require(readable.ProjectName == name, "Previous project not readable.");
                    foreach (var backup in Directory.EnumerateFiles(folder, "project.crypticvideo.recovery*"))
                    {
                        var recovery = await ProjectFileService.ReadAsync(backup, deadline.Token);
                        ProjectFileService.ToModel(recovery, backup);
                    }
                    Require(!Directory.EnumerateFiles(folder, "*.tmp").Any(), "Save staging file leaked.");
                }
                // Simulate an I/O error after the first real staging write.
                // This tests rollback on an I/O fault, not physical disk exhaustion.
                bool injected = false;
                try
                {
                    await ProjectFileService.SaveWithCheckpointsAsync(modified, path, stage =>
                    {
                        if (stage != ProjectFileService.SaveStage.FirstWrite) return;
                        injected = true;
                        throw new IOException("Injected staging-write failure");
                    }, deadline.Token);
                    throw new InvalidOperationException("Faulted staging write reported success.");
                }
                catch (IOException) when (injected) { }
                Require(injected && original.SequenceEqual(await File.ReadAllBytesAsync(path, deadline.Token)) &&
                    !Directory.EnumerateFiles(folder, "*.tmp").Any(), "Staging I/O fault damaged prior project.");
                var state = new ProjectEditState();
                state.Changed(render: true);
                var saving = state.DocumentRevision;
                state.Changed(render: true);
                state.Saved(saving);
                Require(state.IsDirty, "Stale save completion cleared newer edit.");
            }

            // A hard kill bypasses managed finally blocks. Verify the prior
            // primary and every published recovery file, then remove only the
            // abandoned staging files in this disposable fixture.
            var lastGood = await File.ReadAllBytesAsync(path);
            foreach (var stage in new[] { ProjectFileService.SaveStage.FirstWrite,
                ProjectFileService.SaveStage.RecoveryCopied, ProjectFileService.SaveStage.BeforeCommit })
            {
                using var deadline = new CancellationTokenSource(OperationTimeout);
                using var child = Process.Start(Self("--reliability-stress-helper", "save-crash", path, stage.ToString()))!;
                await child.StandardInput.WriteLineAsync("START");
                child.StandardInput.Close();
                Require(await child.StandardOutput.ReadLineAsync(deadline.Token) == "SAVE-READY",
                    "Crash helper did not reach " + stage);
                child.Kill();
                await child.WaitForExitAsync(deadline.Token);
                Require(lastGood.SequenceEqual(await File.ReadAllBytesAsync(path, deadline.Token)),
                    "Hard kill replaced prior project at " + stage);
                ProjectFileService.ToModel(await ProjectFileService.ReadAsync(path, deadline.Token), path);
                foreach (var backup in Directory.EnumerateFiles(folder, "project.crypticvideo.recovery*")
                    .Where(p => !p.EndsWith(".tmp", StringComparison.Ordinal)))
                    ProjectFileService.ToModel(await ProjectFileService.ReadAsync(backup, deadline.Token), backup);
                foreach (var abandoned in Directory.EnumerateFiles(folder, "*.tmp")) File.Delete(abandoned);
            }
        }
        catch { Console.Error.WriteLine("Preserved editing fixture: " + folder); throw; }
        Directory.Delete(folder, recursive: true);
    }

    private static async Task Scrub(int seed, int rounds)
    {
        var random = new Random(seed ^ 0x1234);
        for (int round = 0; round < rounds; round++)
        {
            Step(round);
            int start = random.Next(0, 100000);
            var session = new ScrubDecoderSession(new ScrubDecoderSession.Window(start, 65), start);
            using var cancel = new CancellationTokenSource();
            var paused = session.BeforeReadAsync(20, cancel.Token);
            Require(!paused.IsCompleted, "Decoder did not backpressure.");
            try
            {
                switch (random.Next(3))
                {
                    case 0:
                        Require(session.TryRetarget(start + 25), "Reachable forward target rejected.");
                        Require(await paused.WaitAsync(OperationTimeout), "Retarget failed to wake read.");
                        Require(session.ShouldRetain(25), "Current target not retained.");
                        break;
                    case 1:
                        session.Complete();
                        Require(!await paused.WaitAsync(OperationTimeout), "Retired decoder resumed.");
                        break;
                    default:
                        cancel.Cancel();
                        try { await paused.WaitAsync(OperationTimeout); throw new InvalidOperationException("Cancelled read returned."); }
                        catch (OperationCanceledException) { }
                        break;
                }
            }
            finally { session.Complete(); }
            Require(!session.TryRetarget(start + 25) &&
                !await session.BeforeReadAsync(21, CancellationToken.None), "Completed decoder remained live.");
            int generation = round + 1, revision = round + 2;
            Require(PreviewFrameConsistency.AcceptPlayback(generation, true, generation, revision, revision) &&
                !PreviewFrameConsistency.AcceptPlayback(generation - 1, true, generation, revision, revision) &&
                !PreviewFrameConsistency.AcceptPlayback(generation, true, generation, revision - 1, revision) &&
                !PreviewFrameConsistency.AcceptStill(true, revision, revision, generation, generation) &&
                ScrubDecoderSession.IsSupersededNativeFrame(generation - 1, generation),
                "Stale output passed generation checks.");
        }
    }

    private static void LargeTimeline(int seed, int rounds)
    {
        var random = new Random(seed ^ 0x675);
        var project = new EditorProject();
        for (int i = 0; i < 10000; i++)
            project.Clips.Add(new TimelineClip { TrackIndex = i % 5,
                Start = random.NextDouble() * 14400, Duration = 1 + random.NextDouble() * 15 });
        var index = TimelineClipIndex.For(project);
        var cache = new CompositeStillCache();
        for (int round = 0; round < rounds; round++)
        {
            Step(round);
            var track = random.Next(5);
            var first = random.NextDouble() * 14400;
            void Compare()
            {
                Require(index.Visible(first, first + 15, track).SequenceEqual(project.Clips.Where(c =>
                    c.TrackIndex == track && c.Start <= first + 15 && c.Start + c.Duration >= first)),
                    "Large timeline visible index differs from linear reference.");
                Require(index.Hit(track, first) == project.Clips.LastOrDefault(c =>
                    c.TrackIndex == track && c.Start <= first && c.Start + c.Duration >= first),
                    "Large timeline hit differs from linear reference.");
            }
            index.BeginLiveEdits();
            try
            {
                var builds = index.BuildCount;
                for (int j = 0; j < 80; j++)
                {
                    var clip = project.Clips[random.Next(project.Clips.Count)];
                    clip.TrackIndex = track;
                    clip.Start = first + j / 10d;
                }
                Compare();
                Require(index.BuildCount == builds, "Live drag rebuilt the complete index.");
            }
            finally { index.CommitEdits(); }
            Compare();

            int capacity = random.Next(6, 49);
            cache.SetCapacity(capacity);
            for (int frame = 0; frame < 60; frame++)
            {
                var pixels = cache.RentBuffer();
                pixels[0] = (byte)frame;
                cache.Store(round, frame, round, pixels);
                Require(cache.Count <= capacity && cache.EstimatedBytes <=
                    (long)capacity * FfmpegMediaService.FrameByteCount, "Still cache exceeded capacity.");
            }
            Require(cache.TryGet(round, 59, round, out var current) && current[0] == 59,
                "Newest still was missing or overwritten.");
            Require(!cache.TryGet(round, 0, round, out _) &&
                !cache.TryGet(round, 59, round + 1, out _) &&
                !cache.TryGet(round + 1, 59, round, out _), "Evicted or stale still was returned.");
            cache.Clear();
            Require(cache.Count == 0 && cache.EstimatedBytes == 0, "Still cache did not clear.");
        }
    }

    private static async Task Gpu(int rounds)
    {
        var admission = new GpuWorkloadAdmission();
        var workload = new GpuPreviewWorkloadBudget();
        for (int round = 0; round < rounds; round++)
        {
            Step(round);
            using var deadline = new CancellationTokenSource(OperationTimeout);
            using var proxy = await admission.AcquireAsync(GpuWorkloadAdmission.Work.Proxy, deadline.Token);
            using var export = admission.BeginExport();
            Require(proxy.Preemption.IsCancellationRequested, "Export did not preempt proxy.");
            using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var pending = admission.AcquireAsync(GpuWorkloadAdmission.Work.Cache, cancelled.Token);
            var explicitWork = admission.AcquireAsync(GpuWorkloadAdmission.Work.ExplicitRender, deadline.Token);
            Require(!pending.IsCompleted && !explicitWork.IsCompleted, "Offline work bypassed export.");
            cancelled.Cancel();
            try { using var unexpected = await pending; throw new InvalidOperationException("Cancelled cache admitted."); }
            catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
            export.Dispose();
            Require(!explicitWork.IsCompleted, "Preempted proxy released admission before cleanup.");
            proxy.Dispose();
            using (var next = await explicitWork)
            {
                var cache = admission.AcquireAsync(GpuWorkloadAdmission.Work.Cache, deadline.Token);
                Require(!cache.IsCompleted, "Cache overlapped explicit render.");
                next.Dispose();
                using var resumed = await cache;
            }
            for (int i = 0; i < 3; i++) workload.ObserveMemory(.95);
            Require(workload.MemoryPressured, "Sustained GPU memory pressure not observed.");
            for (int i = 0; i < 8; i++) workload.ObserveMemory(.70);
            Require(!workload.MemoryPressured, "GPU memory pressure failed to recover.");
            workload.Reset();
        }
    }

    private static async Task Helpers(int rounds)
    {
        var manager = new GlobalResourceManager(3, 3);
        for (int round = 0; round < rounds; round++)
        {
            Step(round);
            using var deadline = new CancellationTokenSource(OperationTimeout);
            if (round % 2 == 0)
            {
                await using (var child = await ChildProcess.StartScheduledAsync(
                    Self("--reliability-stress-helper", "flood"), "stderr flood", deadline.Token,
                    GlobalResourceManager.Priority.Normal, manager: manager, errorLimit: 4096))
                {
                    Require(await child.WaitAsync(deadline.Token) == 17, "Nonzero exit code lost.");
                    var errors = await child.Errors.WaitAsync(deadline.Token);
                    Require(errors.Length <= 4096 && errors.Contains("END-OF-ERROR-TAIL"),
                        "Error drain blocked or lost bounded tail.");
                }
            }
            else
            {
                await using (var child = await ChildProcess.StartScheduledAsync(
                    Self("--reliability-stress-helper", "stall"), "stalled helper", deadline.Token,
                    GlobalResourceManager.Priority.Normal, manager: manager))
                {
                    using var observer = Process.GetProcessById(child.Process.Id);
                    Require(await child.Process.StandardOutput.ReadLineAsync(deadline.Token) == "READY",
                        "Helper never became ready.");
                    Require(manager.Cancel(manager.GetJobs().Single().Id), "Helper cancellation rejected.");
                    try { await child.WaitAsync(deadline.Token); throw new InvalidOperationException("Cancelled helper reported completion."); }
                    catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
                    await child.DisposeAsync();
                    await observer.WaitForExitAsync(deadline.Token);
                }
            }
            Empty(manager);
        }
    }
}
