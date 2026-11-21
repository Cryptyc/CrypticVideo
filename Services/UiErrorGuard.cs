using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Avalonia.Threading;

namespace CrypticVideo.Services;

/// <summary>
/// Keeps the editor running when a UI action fails.
///
/// Async event handlers (async void methods and async lambdas) rethrow
/// their exceptions on the UI dispatcher. Without a handler there, one
/// failed click (a file picker error, a bad file, a dialog bug) closes the
/// editor. This guard logs the failure with its stack, tells the user what
/// failed, and keeps going. Fatal runtime failures are logged and left
/// unhandled, because continuing after them is not safe.
/// </summary>
internal static partial class UiErrorGuard
{
    /// <summary>Raised on the UI thread with a short action name and the error.</summary>
    public static event Action<string, Exception>? Reported;

    private static readonly object Gate = new();
    private static readonly Dictionary<string, DateTime> LastLogged = new();
    private static readonly TimeSpan RepeatWindow = TimeSpan.FromSeconds(30);
    private static bool _installed;

    public static void Install(Dispatcher dispatcher)
    {
        lock (Gate)
        {
            if (_installed) return;
            _installed = true;
        }
        dispatcher.UnhandledException += (_, e) =>
        {
            if (IsFatal(e.Exception))
            {
                DiagnosticsLog.Write("Fatal UI exception; the editor will close",
                    e.Exception, includeStack: true);
                return;
            }
            e.Handled = true;
            Report(ActionName(e.Exception), e.Exception);
        };
    }

    /// <summary>
    /// Run a UI action with an explicit name for the user-facing message.
    /// Cancellation is not a failure. Use for new async handlers:
    /// <c>button.Click += async (_, _) =&gt; await UiErrorGuard.RunAsync("Export", ExportAsync);</c>
    /// </summary>
    public static async Task RunAsync(string action, Func<Task> work)
    {
        try { await work(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (!IsFatal(ex)) { Report(action, ex); }
    }

    internal static void Report(string action, Exception error)
    {
        error = Unwrap(error);
        if (error is OperationCanceledException) return;
        if (ShouldLog(error))
            DiagnosticsLog.Write($"UI action failed: {action}", error, includeStack: true);
        void Notify()
        {
            try { Reported?.Invoke(action, error); }
            catch (Exception ex) when (!IsFatal(ex))
            {
                DiagnosticsLog.Write("Could not report a UI failure", ex, includeStack: true);
            }
        }
        if (Dispatcher.UIThread.CheckAccess()) Notify();
        else Dispatcher.UIThread.Post(Notify);
    }

    /// <summary>Failures after which the process state cannot be trusted.</summary>
    public static bool IsFatal(Exception error) => Unwrap(error) is
        OutOfMemoryException or InsufficientExecutionStackException or
        AccessViolationException or SEHException or InvalidProgramException;

    /// <summary>A short, readable message for the status bar.</summary>
    public static string Describe(string action, Exception error) =>
        $"{action} failed: {Unwrap(error).Message.Trim().TrimEnd('.')}. " +
        "CrypticVideo is still running; details are in the diagnostics log.";

    private static Exception Unwrap(Exception error)
    {
        while (true)
        {
            switch (error)
            {
                case AggregateException { InnerExceptions.Count: 1 } aggregate:
                    error = aggregate.InnerExceptions[0];
                    continue;
                case System.Reflection.TargetInvocationException { InnerException: { } inner }:
                    error = inner;
                    continue;
                default:
                    return error;
            }
        }
    }

    /// <summary>A failing timer or render loop logs once per 30 seconds, not every tick.</summary>
    private static bool ShouldLog(Exception error)
    {
        var signature = error.GetType().FullName + "|" + error.Message + "|" +
            error.StackTrace?.Split('\n').FirstOrDefault()?.Trim();
        var now = DateTime.UtcNow;
        lock (Gate)
        {
            if (LastLogged.TryGetValue(signature, out var last) && now - last < RepeatWindow)
                return false;
            if (LastLogged.Count > 200) LastLogged.Clear();
            LastLogged[signature] = now;
            return true;
        }
    }

    /// <summary>
    /// Name the failed action from the outermost async method on the stack,
    /// for example <c>OpenProject_Click</c> becomes "Open project".
    /// </summary>
    internal static string ActionName(Exception error)
    {
        // Framework frames (e.g. the runtime's own rethrow helper) are not actions.
        var frames = (Unwrap(error).StackTrace ?? "").Split('\n')
            .Select(line => line.Trim())
            .Where(line => !line.StartsWith("at System.", StringComparison.Ordinal) &&
                           !line.StartsWith("at Avalonia.", StringComparison.Ordinal) &&
                           !line.StartsWith("at Microsoft.", StringComparison.Ordinal))
            .ToArray();
        for (var f = frames.Length - 1; f >= 0; f--)
        {
            var matches = AsyncFrame().Matches(frames[f]);
            for (var i = matches.Count - 1; i >= 0; i--)
            {
                var name = Humanize(matches[i].Groups["name"].Value);
                if (name.Length > 0) return name;
            }
        }
        return "That action";
    }

    /// <summary>Handlers whose method names do not read as an action.</summary>
    private static readonly Dictionary<string, string> Names = new(StringComparer.Ordinal)
    {
        ["MainWindow_Closing"] = "Closing the editor",
        ["MediaPointerMoved"] = "Dragging media",
        ["GoToTimecodeKeyboard"] = "Go to timecode",
        ["TimelinePrecisionEdit_Click"] = "Precision edit",
        ["Add_Click"] = "Queueing the delivery",
        ["Start_Click"] = "Export",
        ["ImportCubeLut_Click"] = "Import LUT"
    };

    internal static string Humanize(string method)
    {
        if (Names.TryGetValue(method, out var known)) return known;
        foreach (var suffix in new[] { "_Click", "Click", "Async", "_Closing" })
            if (method.EndsWith(suffix, StringComparison.Ordinal))
                method = method[..^suffix.Length];
        // Builder methods own async lambdas; their names describe UI construction.
        // MoveNext/Invoke are compiler and delegate plumbing, not actions.
        if (method is "MoveNext" or "Invoke" or "InvokeCore" or "Main" ||
            method.StartsWith("Build", StringComparison.Ordinal) ||
            method.StartsWith("Initialize", StringComparison.Ordinal) || method.Length == 0)
            return "";
        var words = PascalWord().Matches(method.Replace("_", "")).Select(m => m.Value).ToArray();
        if (words.Length == 0) return "";
        return string.Join(" ", words.Select((w, i) =>
            i == 0 ? w : w.All(char.IsUpper) ? w : w.ToLowerInvariant()));
    }

    // .NET 8 and later (checked on .NET 10) print async methods by name: "at CrypticVideo.MainWindow.OpenProject_Click(...)".
    // Compiler-generated lambda frames ("<>c.<BuildPanel>b__12_0()") do not match
    // the first form; the second covers older raw state-machine frames
    // ("<OpenProject_Click>d__42.MoveNext()").
    [GeneratedRegex(@"\.(?<name>[A-Za-z_][A-Za-z0-9_]*)\(|<(?<name>[A-Za-z_][A-Za-z0-9_]*)>d__")]
    private static partial Regex AsyncFrame();

    [GeneratedRegex(@"[A-Z]+(?![a-z])|[A-Z]?[a-z0-9]+")]
    private static partial Regex PascalWord();
}
