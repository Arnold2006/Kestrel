using System.Windows;

namespace Kestrel.App;

public partial class ServerReminderWindow : Window
{
    public ServerReminderWindow()
    {
        InitializeComponent();
        Theme.UseDarkTitleBar(this);
    }

    private void OpenSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void LaterButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
