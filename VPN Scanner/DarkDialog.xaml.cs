using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace VpnScanner;

public partial class DarkDialog : Window
{
    private DarkDialog(Window? owner, string title, string message, DarkDialogKind kind)
    {
        InitializeComponent();
        if (owner != null && owner.IsLoaded && owner.IsVisible)
        {
            Owner = owner;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = true;
        }
        TitleText.Text = title;
        MessageText.Text = message;

        switch (kind)
        {
            case DarkDialogKind.Success:
                IconText.Text = "✓";
                IconText.Foreground = (Brush)FindResource("AccentBrush");
                IconBackground.Background = new SolidColorBrush(Color.FromRgb(23, 47, 30));
                break;
            case DarkDialogKind.Warning:
                IconText.Text = "!";
                IconText.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
                IconBackground.Background = new SolidColorBrush(Color.FromRgb(56, 42, 16));
                break;
            case DarkDialogKind.Error:
                IconText.Text = "×";
                IconText.Foreground = (Brush)FindResource("RoseBrush");
                IconBackground.Background = new SolidColorBrush(Color.FromRgb(56, 21, 29));
                CopyButton.Content = "Copy error";
                break;
            default:
                IconText.Text = "i";
                IconText.Foreground = (Brush)FindResource("SkyBrush");
                IconBackground.Background = new SolidColorBrush(Color.FromRgb(20, 40, 54));
                break;
        }
    }

    public static void Show(Window? owner, string title, string message, DarkDialogKind kind = DarkDialogKind.Information)
        => new DarkDialog(owner, title, message, kind).ShowDialog();

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(MessageText.Text);
            CopyButton.Content = "Copied";
        }
        catch { }
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => Close();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        try { DragMove(); }
        catch (InvalidOperationException) { }
    }
}

public enum DarkDialogKind
{
    Information,
    Success,
    Warning,
    Error
}
