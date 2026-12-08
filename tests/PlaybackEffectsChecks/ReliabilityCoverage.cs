using System.Diagnostics;
using System.Text.Json;
using CrypticVideo.Models;
using CrypticVideo.Services;

internal static class ReliabilityCoverage
{
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    // Sample at comparable completed-cycle boundaries, not only at process
    // exit. Forced GC is restricted to these test-only checkpoints.
    private static readonly List<Sample> Samples = new();
    private sealed record Sample(int Completed, long ManagedLive, long Heap, long PrivateBytes,
        long WorkingSet, int Handles, int Threads, long? CacheBytes, long? HistoryBytes);
    internal static void Measure(int completed, long? cacheBytes = null, long? historyBytes = null, bool final = false)
    {
        // Publish last confirmed completed cycle separately from the bounded log.
        if (Environment.GetEnvironmentVariable("CRYPTICVIDEO_STRESS_PROGRESS") is { } progress)
        {
            File.WriteAllText(progress + ".tmp", completed.ToString(System.Globalization.CultureInfo.InvariantCulture));
            File.Move(progress + ".tmp", progress, overwrite: true);
        }
        if (!final && completed != 0 && completed != 5 && completed % 25 != 0) return;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        var sample = new Sample(completed, GC.GetTotalMemory(false), GC.GetGCMemoryInfo().HeapSizeBytes,
            process.PrivateMemorySize64, process.WorkingSet64, process.HandleCount, process.Threads.Count,
            cacheBytes, historyBytes);
        Samples.Add(sample);
        Console.WriteLine("SAMPLE " + JsonSerializer.Serialize(sample));
        if (final && Samples.Count > 1)
        {
            var baseline = Samples.FirstOrDefault(s => s.Completed >= 5 && s.Completed < completed) ?? Samples[0];
            Console.WriteLine("TREND " + JsonSerializer.Serialize(new
            {
                BaselineRound = baseline.Completed, FinalRound = completed,
                ManagedLiveDelta = sample.ManagedLive - baseline.ManagedLive,
                PrivateBytesDelta = sample.PrivateBytes - baseline.PrivateBytes,
                HandleDelta = sample.Handles - baseline.Handles,
                ThreadDelta = sample.Threads - baseline.Threads
            }));
        }
    }

    internal static void DeepHistory(int rounds)
    {
        // Production history has a deliberate 100-entry cap. Exercise it
        // over many edit chains, never assume unlimited retained history.
        var project = new EditorProject();
        var clip = new TimelineClip { TrackIndex = 2, Duration = 4 };
        project.Clips.Add(clip);
        var history = new TimelineEditHistory();
        TimelineState Capture() => TimelineState.Capture(project, Array.Empty<string>());
        var count = Math.Max(120, rounds);
        for (int i = 0; i < count; i++)
        {
            var before = Capture();
            project.Clips[0].Start = i + 1;
            Require(history.Record(before, Capture()), "Deep history edit missing.");
            Require(history.EstimatedBytes <= BoundedEditStack<TimelineState>.DefaultBudget, "History exceeds budget.");
            Measure(i + 1, historyBytes: history.EstimatedBytes);
        }
        Require(history.TakeEviction(false) > 0, "History failed to expose eviction boundary.");
        int retained = 0;
        while (history.CanUndo)
        {
            history.Undo(Capture())!.Restore(project);
            retained++;
            Require(project.Clips[0].Start == count - retained, "Undo skipped or reordered an edit.");
        }
        Require(retained == 100, "Incorrect history retention boundary.");
        for (int i = 1; i <= retained; i++)
        {
            history.Redo(Capture())!.Restore(project);
            Require(project.Clips[0].Start == count - retained + i, "Redo skipped or reordered an edit.");
        }
        Require(!history.CanRedo, "Redo retained consumed edits.");
        for (int i = 0; i < 10; i++) history.Undo(Capture())!.Restore(project);
        var branch = Capture();
        project.Clips[0].Start = count + 10;
        Require(history.Record(branch, Capture()) && !history.CanRedo, "Branch retained obsolete redo.");
        history.Clear();
        // Force byte-budget eviction independently of the 100-entry cap.
        var charge = Capture().EstimatedBytes;
        var tiny = new TimelineEditHistory(charge * 6);
        for (int i = 0; i < 12; i++)
        {
            var before = Capture();
            project.Clips[0].Start += 1;
            Require(tiny.Record(before, Capture()), "Budgeted edit missing.");
        }
        Require(tiny.TakeEviction(false) > 0 && tiny.EstimatedBytes <= charge * 6, "Byte-budget eviction failed.");

        var media = new MediaAsset { FilePath = "source.mov", HasVideo = true, DurationSeconds = 30 };
        project.Media.Add(media);
        var source = new SourceEditHistory();
        var timeline = new TimelineEditHistory();
        var original = media.SourceSettings;
        for (int i = 0; i < 40; i++)
        {
            var before = Capture();
            project.Clips[0].Start = i + 1;
            Require(timeline.Record(before, Capture()), "Mixed timeline edit missing.");
            var after = new SourceMediaSettings(new SourceCorrection(i / 100d, .1, 0));
            source.Record(new SourceEdit(media, media, media.SourceSettings, after,
                "source edit", Array.Empty<SourceCleanupChange>()));
            media.SourceSettings = after;
        }
        for (int i = 39; i >= 0; i--)
        {
            Require(EditHistoryOrder.Prefer(source.Order(false), timeline.Order(false), false), "Mixed undo order lost.");
            var entry = source.Peek(false)!;
            Require(SourceEditHistory.SameSettings(media.SourceSettings, entry.AfterSettings), "Source undo diverged.");
            media.SourceSettings = entry.BeforeSettings;
            source.Complete(false, entry);
            timeline.Undo(Capture())!.Restore(project);
        }
        Require(SourceEditHistory.SameSettings(media.SourceSettings, original), "Mixed undo did not restore source.");
        for (int i = 0; i < 40; i++)
        {
            Require(EditHistoryOrder.Prefer(timeline.Order(true), source.Order(true), true), "Mixed redo order lost.");
            timeline.Redo(Capture())!.Restore(project);
            Require(project.Clips[0].Start == i + 1, "Mixed timeline redo diverged.");
            var entry = source.Peek(true)!;
            media.SourceSettings = entry.AfterSettings;
            source.Complete(true, entry);
        }
        Require(timeline.Peek(true) is null && source.Peek(true) is null, "Mixed redo was not exhausted.");
    }

    internal static void EnrichProject(EditorProject project)
    {
        var clip = project.Clips[0];
        clip.Grade = new ColorGrade(Exposure: -.5);
        clip.VideoTransition = VideoTransitionKind.Dissolve;
        clip.VideoFadeIn = .25;
        clip.EffectStack.Add(new StackEffect("stress-blur", StackEffectKind.Blur, 2));
        clip.Keyframes.Add(new ClipKeyframe(ClipKeyframeProperty.Zoom, 0, 1.1));
        clip.Masks.Add(new ClipMask("stress-mask"));
        project.Markers.Add(new TimelineMarker("stress-marker", 1, "checkpoint"));
        var effect = new Vst3EffectInstance("stress-track", "C:/VST3/Filter.vst3",
            "0123456789abcdef0123456789abcdef", "Filter");
        project.AudioTracks[3] = project.AudioTracks[3] with { Vst3Effects = new[] { effect } };
        project.MasterAudio = project.MasterAudio with { Vst3Effects = new[] { effect with { Id = "stress-master" } } };
        var nested = project.CreateSequence("Nested stress");
        nested.Clips.Add(new TimelineClip { Name = "nested source", MediaId = clip.MediaId, TrackIndex = 2, Duration = 2 });
        project.Clips.Add(new TimelineClip { Name = "nested", SourceSequenceId = nested.Id,
            TrackIndex = 2, Start = 520, Duration = 2 });
        // Keep this fixture compatible with random duration changes below:
        // the keyframe is at zero, the nested source must span both durations.
        nested.Clips[0].Duration = 4;
    }

    internal static void CheckFingerprint(EditorProject project, ProjectFile original, string path, ProjectFile loaded)
    {
        var expected = ProjectSaveFingerprint.Of(original);
        Require(expected == ProjectSaveFingerprint.Of(loaded), "Persisted editing fingerprint differs after read.");
        var restored = ProjectFileService.ToModel(loaded, path);
        var captured = ProjectFileService.Capture(restored, path, false, 300, 300);
        Require(expected == ProjectSaveFingerprint.Of(captured), "Complete model round-trip fingerprint differs.");
        Require(restored.ActiveSequenceId == project.ActiveSequenceId, "Active sequence changed.");
    }

    // Model LRU independently, keep the cache alive across edits. Check all
    // retained frames, not just the most recently inserted frame.
    internal static void CacheCycles(int seed, int rounds)
    {
        var random = new Random(seed ^ 0x34ac);
        var project = new EditorProject();
        var clip = new TimelineClip { TrackIndex = 2, Start = 1, Duration = 2 };
        project.Clips.Add(clip);
        var rate = project.SequenceSettings.FrameRate;
        // Verify reuse directly with the actual buffer identities, not only
        // the cache's count. Touch frame zero so frame one is the LRU victim.
        var reuse = new CompositeStillCache();
        reuse.SetCapacity(6);
        var buffers = Enumerable.Range(0, 6).Select(_ => reuse.RentBuffer()).ToArray();
        for (int i = 0; i < buffers.Length; i++) reuse.Store(0, i, 0, buffers[i]);
        Require(reuse.TryGet(0, 0, 0, out _), "Cache touch failed.");
        reuse.Store(0, 6, 0, reuse.RentBuffer());
        Require(!reuse.TryGet(0, 1, 0, out _) && reuse.TryGet(0, 0, 0, out _),
            "LRU touch did not preserve the accessed frame.");
        Require(ReferenceEquals(reuse.RentBuffer(), buffers[1]), "Evicted buffer was not recycled.");
        reuse.Clear();

        var cache = new CompositeStillCache();
        var expected = new Dictionary<int, byte>();
        var lru = new List<int>();
        int revision = 0, proxy = 0, capacity = 8;
        cache.SetCapacity(capacity);
        void Trim()
        {
            while (lru.Count > capacity) { expected.Remove(lru[0]); lru.RemoveAt(0); }
        }
        void Touch(int frame) { lru.Remove(frame); lru.Add(frame); }
        void Check()
        {
            Require(cache.Count == expected.Count, "LRU count diverged.");
            // Probe in LRU order so verification leaves relative order unchanged.
            foreach (var key in lru.ToArray())
                Require(cache.TryGet(revision, key, proxy, out var pixels) &&
                    pixels[0] == expected[key] && pixels[^1] == expected[key], "Retained buffer identity diverged.");
        }
        Measure(0, cache.EstimatedBytes);
        for (int round = 0; round < rounds; round++)
        {
            capacity = random.Next(6, 13);
            cache.SetCapacity(capacity);
            Trim();
            for (int i = 0; i < 24; i++)
            {
                int frame = random.Next(0, 300);
                bool hit = cache.TryGet(revision, frame, proxy, out var old);
                Require(hit == expected.ContainsKey(frame), "LRU returned an unexpected hit.");
                if (hit)
                {
                    Require(old[0] == expected[frame] && old[^1] == expected[frame], "LRU hit buffer overwritten.");
                    Touch(frame);
                }
                else
                {
                    var buffer = cache.RentBuffer();
                    byte value = (byte)random.Next(1, 255);
                    buffer[0] = buffer[^1] = value;
                    cache.Store(revision, frame, proxy, buffer);
                    expected[frame] = value;
                    Touch(frame);
                    Trim();
                }
            }
            var before = TimelineState.Capture(project, Array.Empty<string>());
            clip.Start = clip.Start == 1 ? 5 : 1;
            var impact = TimelineEditImpact.Between(before, TimelineState.Capture(project, Array.Empty<string>()));
            Require(impact.CanReuseStills, "Local edit unexpectedly invalidated entire graph.");
            var prior = revision++;
            var priorProxy = proxy;
            if (round % 7 == 0) proxy++;
            cache.AdvanceRevision(prior, revision, proxy, rate, impact);
            foreach (var key in lru.ToArray())
            {
                double seconds = SequenceTimecode.SecondsAt(key, rate);
                bool drop = round % 7 == 0 || new[] { 1d, 5d }.Any(start =>
                    seconds + 1 / rate.Value >= start && seconds - 1 / rate.Value <= start + 2);
                if (drop) { lru.Remove(key); expected.Remove(key); }
                Require(!cache.TryGet(prior, key, priorProxy, out _), "Old revision survived.");
                if (priorProxy != proxy)
                    Require(!cache.TryGet(revision, key, priorProxy, out _), "Old proxy was promoted.");
                if (drop) Require(!cache.TryGet(revision, key, proxy, out _), "Affected/proxy frame survived.");
            }
            Check();
            Measure(round + 1, cache.EstimatedBytes);
        }
        cache.Clear();
        Require(cache.Count == 0, "Cache cleanup failed.");
    }
}
