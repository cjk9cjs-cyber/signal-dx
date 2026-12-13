using System.Windows;
using SignalDx.Services;

namespace SignalDx;

public partial class App : Application
{
    static readonly TimeSpan SplashMinimumDuration = TimeSpan.FromSeconds(5);

    protected override void OnStartup(StartupEventArgs e)
    {
        EventManager.RegisterClassHandler(
            typeof(Window),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnWindowLoaded));

        SettingsBackupService.ApplyPendingRestore();
        ThemeService.ApplySaved();
        base.OnStartup(e);

        var splash = SplashHost.Show();
        var shownAt = DateTime.UtcNow;
        var main = new MainWindow();
        MainWindow = main;
        main.Loaded += async (_, _) =>
        {
            var remaining = SplashMinimumDuration - (DateTime.UtcNow - shownAt);
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining);
            splash.Close();
            main.Activate();
        };
        main.Show();
    }

    static void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender) || sender is not Window window) return;
        DarkWindowFrame.Attach(window);
    }
}
