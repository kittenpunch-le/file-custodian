using System.Windows;

namespace FileCustodian;

/// <summary>The scheduled scan's low-space notice, shown in the corner like a notification.</summary>
public partial class AlertWindow
{
    public AlertWindow(IEnumerable<string> warnings)
    {
        InitializeComponent();
        MessageText.Text = string.Join("\n\n", warnings);
        // Placed once the real size is known, and again whenever it changes.
        SizeChanged += (_, _) =>
        {
            Left = SystemParameters.WorkArea.Right - ActualWidth - 16;
            Top = SystemParameters.WorkArea.Bottom - ActualHeight - 16;
        };
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        var main = new MainWindow();
        Application.Current.MainWindow = main;
        Application.Current.ShutdownMode = ShutdownMode.OnMainWindowClose;
        main.Show();
        Close();
    }
}
