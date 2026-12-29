using System.Windows;
using Kestrel.Core.Storage;

namespace Kestrel.App;

public partial class SettingsWindow : Window
{
    public AppSettings Result { get; private set; }

    public SettingsWindow(AppSettings current)
    {
        InitializeComponent();
        Theme.UseDarkTitleBar(this);
        RelayBox.Text = current.RelayUrl;
        Result = current;
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        Result = new AppSettings
        {
            RelayUrl = RelayBox.Text.Trim(),
        };
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
