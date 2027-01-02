using System.Windows;
using Kestrel.Core.Net;
using Kestrel.Core.Storage;

namespace Kestrel.App;

public partial class SettingsWindow : Window
{
    public AppSettings Result { get; private set; }
    public bool DeleteAccountRequested { get; private set; }
    public bool StartWithWindows { get; private set; }
    public bool StartupChanged { get; private set; }
    private readonly bool _startupWasEnabled;

    public SettingsWindow(AppSettings current)
    {
        InitializeComponent();
        Theme.UseDarkTitleBar(this);
        RelayBox.Text = current.RelayUrl;
        MessageSoundBox.IsChecked = current.PlaySoundOnNewMessage;
        _startupWasEnabled = StartupRegistration.IsEnabled();
        StartWithWindows = _startupWasEnabled;
        StartWithWindowsBox.IsChecked = _startupWasEnabled;
        Result = current;
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var url = RelayBox.Text.Trim();
        if (url.Length > 0)
        {
            try
            {
                url = RelayClient.NormalizeBaseUrl(url);
            }
            catch (ArgumentException ex)
            {
                SettingsError.Text = ex.Message;
                return;
            }
        }
        StartWithWindows = StartWithWindowsBox.IsChecked == true;
        StartupChanged = StartWithWindows != _startupWasEnabled;
        SettingsError.Text = "";
        RelayBox.Text = url;
        Result = new AppSettings
        {
            RelayUrl = url,
            PlaySoundOnNewMessage = MessageSoundBox.IsChecked == true,
        };
        DialogResult = true;
    }

    private void DeleteAccountButton_Click(object sender, RoutedEventArgs e)
    {
        DeleteAccountRequested = true;
        DialogResult = false;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
