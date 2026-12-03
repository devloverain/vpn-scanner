using System.Windows;
using System.Windows.Media.Animation;
using VpnScanner.Core;

namespace VpnScanner;

public partial class SplashWindow : Window
{
    public SplashWindow()
    {
        DebugLog.Write("Constructing splash window.");
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            DebugLog.Write("Splash loaded; starting splash animation.");
            var barAnim = new DoubleAnimation(0, 396, TimeSpan.FromMilliseconds(1350))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
            };
            SplashBar.BeginAnimation(WidthProperty, barAnim);

            await Task.Delay(500);
            SplashStatusText.Text = "Loading NetCore Bridge & Dashboard...";
            await Task.Delay(550);
            SplashStatusText.Text = "Ready!";
            await Task.Delay(350);

            DebugLog.Write("Creating main window.");
            var main = new MainWindow();
            main.Opacity = 0;
            main.Show();
            main.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)));
            DebugLog.Write("Main window shown successfully.");

            var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220));
            fadeOut.Completed += (_, _) => Close();
            BeginAnimation(OpacityProperty, fadeOut);
        }
        catch (Exception ex)
        {
            DebugLog.WriteException("Splash-to-main-window startup failed", ex);
            MessageBox.Show($"VPN Scanner could not finish starting. The diagnostic log is here:\n{DebugLog.LogPath}\n\n{ex.Message}",
                "VPN Scanner startup failed", MessageBoxButton.OK, MessageBoxImage.Error);
            Close();
            Application.Current.Shutdown(-1);
        }
    }
}
