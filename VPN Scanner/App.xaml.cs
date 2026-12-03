using System.Windows;
using VpnScanner.Core;

namespace VpnScanner;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DebugLog.Write("========== VPN Scanner startup ==========");
        DebugLog.Write($"Version: {System.Reflection.Assembly.GetExecutingAssembly().GetName().Version}");
        DebugLog.Write($"Base directory: {AppContext.BaseDirectory}");
        DebugLog.Write($"OS: {Environment.OSVersion}; Runtime: {Environment.Version}");

        DispatcherUnhandledException += (_, args) =>
        {
            DebugLog.WriteException("Unhandled WPF dispatcher exception", args.Exception);
            MessageBox.Show($"An unexpected error occurred. Details were saved to:\n{DebugLog.LogPath}\n\n{args.Exception.Message}",
                "VPN Scanner error", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                DebugLog.WriteException("Unhandled application-domain exception", ex);
            else
                DebugLog.Write($"Unhandled application-domain exception: {args.ExceptionObject}");
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            DebugLog.WriteException("Unobserved task exception", args.Exception);
            args.SetObserved();
        };

        base.OnStartup(e);
        try
        {
            DebugLog.Write("Creating splash window.");
            var splash = new SplashWindow();
            splash.Show();
            DebugLog.Write("Splash window shown.");
        }
        catch (Exception ex)
        {
            DebugLog.WriteException("Failed while creating splash window", ex);
            MessageBox.Show($"VPN Scanner could not start. Log file:\n{DebugLog.LogPath}\n\n{ex.Message}",
                "VPN Scanner startup failed", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
        }
    }
}
