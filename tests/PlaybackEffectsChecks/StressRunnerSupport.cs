using System.Text;
using System.Text.Json;

// Retain a bounded prefix and tail while draining the full stream. The
// prefix survives abrupt runner termination; the final tail preserves errors.
internal static class StressRunnerSupport
{
    internal const int LogLimit = 1024 * 1024;
    internal sealed record LogSummary(long TotalBytes, bool Truncated);
    internal static async Task<LogSummary> DrainAsync(Stream source, Stream destination, int limit = LogLimit)
    {
        if (limit < 256) throw new ArgumentOutOfRangeException(nameof(limit));
        var marker = Encoding.UTF8.GetBytes("\n--- middle of log omitted ---\n");
        int prefixLimit = limit / 2, tailLimit = limit - prefixLimit - marker.Length;
        var tail = new byte[tailLimit];
        var buffer = new byte[8192];
        int prefix = 0, tailCount = 0, next = 0;
        long total = 0;
        while (true)
        {
            int read = await source.ReadAsync(buffer.AsMemory());
            if (read == 0) break;
            total += read;
            int keep = Math.Min(read, prefixLimit - prefix);
            if (keep > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, keep));
                prefix += keep;
            }
            for (int i = keep; i < read; i++)
            {
                tail[next] = buffer[i];
                next = (next + 1) % tailLimit;
                tailCount = Math.Min(tailLimit, tailCount + 1);
            }
        }
        bool truncated = total > prefix + tailCount;
        if (truncated) await destination.WriteAsync(marker.AsMemory());
        int start = (next - tailCount + tailLimit) % tailLimit;
        int first = Math.Min(tailCount, tailLimit - start);
        await destination.WriteAsync(tail.AsMemory(start, first));
        await destination.WriteAsync(tail.AsMemory(0, tailCount - first));
        await destination.FlushAsync();
        return new(total, truncated);
    }

    internal sealed record Options(int Seed, int Rounds, string Root, string[] Scenarios,
        int TimeoutSeconds, int IntegrationTimeoutSeconds, Dictionary<string, int> Overrides)
    {
        internal int RoundsFor(string scenario) => Overrides.GetValueOrDefault(scenario, Rounds);
        internal int TimeoutFor(string scenario) => scenario == "integration" ? IntegrationTimeoutSeconds : TimeoutSeconds;
    }

    internal static Options Parse(string[] args, string[] available)
    {
        bool integration = args[0] == "--reliability-integration";
        int seed = 142026, rounds = integration ? 20 : 100, seconds = 300, integrationSeconds = 1800;
        string root = Path.Combine(Path.GetTempPath(), "CrypticVideo-reliability");
        var selected = integration ? new[] { "integration" } : available;
        var overrides = new Dictionary<string, int>(StringComparer.Ordinal);
        int i = 1;
        int ReadInt(string value, int min, int max) =>
            int.TryParse(value, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int n) && n >= min && n <= max
                ? n : throw new ArgumentException("Invalid number: " + value);
        // Preserve the previous positional interface; named flags follow it.
        if (i < args.Length && !args[i].StartsWith("--")) seed = ReadInt(args[i++], int.MinValue, int.MaxValue);
        bool explicitRounds = i < args.Length && !args[i].StartsWith("--");
        if (explicitRounds) rounds = ReadInt(args[i++], 1, 10000);
        if (i < args.Length && !args[i].StartsWith("--")) root = args[i++];
        while (i < args.Length)
        {
            string flag = args[i++];
            if (i == args.Length) throw new ArgumentException("Missing value for " + flag);
            string value = args[i++];
            switch (flag)
            {
                case "--profile":
                    (int profileRounds, seconds, integrationSeconds) = value switch
                    {
                        "short" => (10, 300, 900),
                        "extended" => (500, 3600, 7200),
                        "overnight" => (2000, 14400, 28800),
                        _ => throw new ArgumentException("Unknown profile: " + value)
                    };
                    if (!explicitRounds) rounds = profileRounds;
                    break;
                case "--scenarios":
                    selected = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (selected.Length == 0 || selected.Distinct().Count() != selected.Length ||
                        selected.Any(s => !available.Contains(s) && s != "integration"))
                        throw new ArgumentException("Unknown or duplicate scenario: " + value);
                    break;
                case "--timeout": seconds = ReadInt(value, 1, 86400); break;
                case "--integration-timeout": integrationSeconds = ReadInt(value, 1, 86400); break;
                case "--rounds-for":
                    var pair = value.Split('=', 2);
                    if (pair.Length != 2 || (!available.Contains(pair[0]) && pair[0] != "integration"))
                        throw new ArgumentException("Invalid scenario round override: " + value);
                    overrides[pair[0]] = ReadInt(pair[1], 1, 10000);
                    break;
                default: throw new ArgumentException("Unknown option: " + flag);
            }
        }
        if (overrides.Keys.Any(s => !selected.Contains(s))) throw new ArgumentException("Override for unselected scenario.");
        return new(seed, rounds, Path.GetFullPath(root), selected, seconds, integrationSeconds, overrides);
    }

    internal sealed record Completion(string Scenario, int Rounds, int Completed);
    internal static int ExpectedCompleted(string scenario, int rounds) => scenario switch
    {
        "runner-lifetime" or "runner-regression" => 1,
        "deep-history" => Math.Max(120, rounds),
        _ => rounds
    };

    internal static int ValidateCompletion(string path, string scenario, int rounds)
    {
        var data = JsonSerializer.Deserialize<Completion>(File.ReadAllText(path));
        if (data is null || data.Scenario != scenario || data.Rounds != rounds ||
            data.Completed != ExpectedCompleted(scenario, rounds))
            throw new InvalidDataException("Missing or invalid scenario completion record.");
        return data.Completed;
    }

    internal static async Task PublishAsync(string path, object report)
    {
        string temporary = path + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary,
                JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
