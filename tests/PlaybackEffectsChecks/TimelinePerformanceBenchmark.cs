using System.Diagnostics;
using System.Text.Json;
using CrypticVideo.Models;
using CrypticVideo.Services;

/// <summary>Deterministic model-only benchmark. It deliberately does not
/// equate model query throughput with Avalonia or monitor refresh FPS.</summary>
internal static class TimelinePerformanceBenchmark
{
    internal static void Run(string reportPath)
    {
        var project = new EditorProject();
        var random = new Random(143);
        for (var i = 0; i < 10000; i++)
            project.Clips.Add(new TimelineClip { TrackIndex = i % 5,
                Start = random.NextDouble() * 3600, Duration = .1 + random.NextDouble() * 18 });
        var index = TimelineClipIndex.For(project);
        index.EndTime();
        var queries = Enumerable.Range(0, 1000).Select(i =>
            (First: random.NextDouble() * 3600, Lane: i % 5)).ToArray();
        var indexed = new List<double>();
        var linear = new List<double>();
        foreach (var q in queries)
        {
            var start = Stopwatch.GetTimestamp();
            var expected = project.Clips.Where(c => c.TrackIndex == q.Lane &&
                c.Start <= q.First + 8 && c.Start + c.Duration >= q.First).ToArray();
            linear.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            start = Stopwatch.GetTimestamp();
            var actual = index.Visible(q.First, q.First + 8, q.Lane);
            indexed.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            if (!actual.SequenceEqual(expected)) throw new InvalidOperationException("Index differs from linear oracle.");
        }
        var edits = new List<double>();
        for (var i = 0; i < 100; i++)
        {
            var start = Stopwatch.GetTimestamp();
            index.BeginLiveEdits();
            project.Clips[i].Start += 1;
            index.EndTime();
            index.CommitEdits();
            index.EndTime();
            edits.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        static object Summary(List<double> values)
        {
            values.Sort();
            return new { Count = values.Count, P50Ms = values[(int)Math.Ceiling(values.Count * .5) - 1],
                P95Ms = values[(int)Math.Ceiling(values.Count * .95) - 1],
                P99Ms = values[(int)Math.Ceiling(values.Count * .99) - 1] };
        }
        var report = new { ClipCount = 10000, Linear = Summary(linear), Indexed = Summary(indexed),
            LaneEdit = Summary(edits), index.TrackBuildCount,
            Scope = "Model queries only; not actual compositor FPS or end-to-end presentation." };
        var fullPath = Path.GetFullPath(reportPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(fullPath);
    }
}
