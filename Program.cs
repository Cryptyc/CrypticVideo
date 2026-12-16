using Avalonia;
using CrypticVideo.Services;

namespace CrypticVideo;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (SubjectInferenceWorker.IsMode(args))
        {
            Environment.ExitCode=SubjectInferenceWorker.Run();
            return;
        }
        if (NativeOpticalFlowTracker.IsMode(args))
        {
            Environment.ExitCode=NativeOpticalFlowTracker.Run();
            return;
        }
        if (NativeExportWorker.IsMode(args))
        {
            Environment.ExitCode = NativeExportWorker.Run();
            return;
        }
        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
        {
            DiagnosticsLog.Write("Unhandled application exception",
                eventArgs.ExceptionObject as Exception, includeStack: true);
        };
        TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
        {
            DiagnosticsLog.Write("Unobserved background task failure",
                eventArgs.Exception, includeStack: true);
            // Do not silently suppress this error; the handler is for
            // diagnostics and does not change task-failure semantics.
        };
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Write("Fatal editor startup/shutdown error", ex, includeStack: true);
            throw;
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();
}
