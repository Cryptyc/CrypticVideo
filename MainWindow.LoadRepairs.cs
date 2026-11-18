using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Tells the user what was fixed or left out while a damaged project was
/// opened. The project in the editor is the repaired one, so it is marked
/// as changed; the file on disk keeps its damage until it is saved.
/// </summary>
public partial class MainWindow
{
    private const int ShownLoadRepairs = 12;

    /// <summary>Show the repairs made while loading, if any. Returns whether there were some.</summary>
    private async Task<bool> ReportLoadRepairsAsync(ProjectFile data, string source)
    {
        var repairs = data.LoadRepairs;
        if (repairs.Count == 0) return false;
        DiagnosticsLog.Write($"Project loaded with {repairs.Count} repair(s): {source}" +
            Environment.NewLine + string.Join(Environment.NewLine, repairs.Select(line => "  " + line)));
        MarkDirty();
        var shown = string.Join(Environment.NewLine, repairs.Take(ShownLoadRepairs).Select(line => "• " + line));
        var more = repairs.Count > ShownLoadRepairs
            ? $"{Environment.NewLine}…and {repairs.Count - ShownLoadRepairs} more, listed in the diagnostics log."
            : "";
        await ShowMessageAsync("Project repaired while opening",
            $"Some of this project could not be read as saved, so CrypticVideo fixed or left out these items:" +
            $"{Environment.NewLine}{Environment.NewLine}{shown}{more}{Environment.NewLine}{Environment.NewLine}" +
            "The file itself has not been changed. Saving writes the repaired project; use Save As to keep the original.");
        return true;
    }

    private static string RepairSummary(ProjectFile data) =>
        data.LoadRepairs.Count == 1 ? "1 item was repaired" : $"{data.LoadRepairs.Count} items were repaired";
}
