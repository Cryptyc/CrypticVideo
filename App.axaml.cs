using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // Before any window exists, so no UI action can fail unguarded.
        UiErrorGuard.Install(Dispatcher.UIThread);
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (desktop.Args is { Length: 2 } args && args[0] == "--rolling-viewer-smoke")
                desktop.MainWindow = RollingViewerSmoke.Create(desktop, args[1]);
            else
            {
                PersistentCacheBudget.StartMaintenance();
                desktop.MainWindow = new MainWindow();
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}
