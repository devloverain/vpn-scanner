using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace VpnScanner;

public partial class DarkDialog : Window
{
    private DarkDialog(Window owner, string title, string message, DarkDialogKind kind)
    {
        InitializeComponent();
        Owner = owner;
        TitleText.Text = title;
        MessageText.Text = message;

        switch (kind)
        {
            case DarkDialogKind.Success:
                IconText.Text = "✓";
                IconText.Foreground = (Brush)FindResource("GreenBrush");
                IconBackground.Background = new SolidColorBrush(Color.FromRgb(20, 53, 36));
                break;
            case DarkDialogKind.Warning:
                IconText.Text = "!";
                IconText.Foreground = (Brush)FindResource("AmberBrush");
                IconBackground.Background = new SolidColorBrush(Color.FromRgb(61, 46, 20));
                break;
            case DarkDialogKind.Error:
                IconText.Text = "×";
                IconText.Foreground = (Brush)FindResource("RedBrush");
                IconBackground.Background = new SolidColorBrush(Color.FromRgb(59, 24, 34));
                break;
            default:
                IconText.Text = "i";
                IconText.Foreground = (Brush)FindResource("BlueBrush");
                IconBackground.Background = new SolidColorBrush(Color.FromRgb(19, 45, 67));
                break;
        }
    }

    public static void Show(Window owner, string title, string message, DarkDialogKind kind = DarkDialogKind.Information)
        => new DarkDialog(owner, title, message, kind).ShowDialog();

    private void Ok_Click(object sender, RoutedEventArgs e) => Close();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
        }
    }
}

public enum DarkDialogKind
{
    Information,
    Success,
    Warning,
    Error
}
