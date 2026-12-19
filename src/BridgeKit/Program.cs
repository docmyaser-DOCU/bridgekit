using System;
using System.Threading.Tasks;
using Avalonia;
using BridgeKit.Services;

namespace BridgeKit;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // A crash used to leave nothing behind: the window vanished and the only clue was a frozen
        // heartbeat on the server. Every unhandled exception now lands in bridge.log first.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            BridgeLog.Problem("unhandled: " + (e.ExceptionObject as Exception)?.ToString());

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            BridgeLog.Problem("unobserved task: " + e.Exception);
            e.SetObserved();
        };

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            BridgeLog.Problem("the app stopped: " + ex);
            throw;
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
