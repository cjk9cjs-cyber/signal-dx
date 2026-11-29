using System.Windows.Threading;

namespace SignalDx;

/// <summary>
/// Runs the splash on its own UI thread so its progress bar keeps animating
/// while the main window builds on the application thread.
/// </summary>
internal sealed class SplashHost
{
    private Dispatcher? _dispatcher;
    private SplashWindow? _window;

    public static SplashHost Show()
    {
        var host = new SplashHost();
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            host._window = new SplashWindow();
            host._window.Show();
            host._dispatcher = Dispatcher.CurrentDispatcher;
            ready.Set();
            Dispatcher.Run();
        })
        {
            IsBackground = true,
            Name = "SplashWindow",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        return host;
    }

    public void Close()
    {
        var dispatcher = _dispatcher;
        var window = _window;
        if (dispatcher is null || window is null) return;

        dispatcher.BeginInvoke(() =>
        {
            window.Close();
            dispatcher.InvokeShutdown();
        });
    }
}
