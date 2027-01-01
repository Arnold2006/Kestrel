using System.Windows;
using System.Windows.Input;

namespace Kestrel.App;

public partial class DeleteAccountWindow : Window
{
    private readonly Func<string, Task<string?>> _checkPassphrase;

    public DeleteAccountWindow(string accountName, Func<string, Task<string?>> checkPassphrase)
    {
        InitializeComponent();
        Theme.UseDarkTitleBar(this);
        _checkPassphrase = checkPassphrase;
        AccountText.Text = $"This deletes the account \"{accountName}\" from this computer: " +
            "contacts, messages, pictures, files and settings.";
        Loaded += (_, _) => PassphraseBox.Focus();
    }

    private void PassphraseBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DeleteButton.IsEnabled) DeleteButton_Click(sender, e);
    }

    private async void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        var pass = PassphraseBox.Password;
        if (pass.Length == 0)
        {
            ErrorText.Text = "Write your passphrase.";
            PassphraseBox.Focus();
            return;
        }
        DeleteButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        ErrorText.Text = "";
        var done = false;
        try
        {
            var error = await _checkPassphrase(pass);
            if (!IsLoaded) return;
            if (error is not null)
            {
                ErrorText.Text = error;
                PassphraseBox.SelectAll();
                PassphraseBox.Focus();
                return;
            }
            done = true;
            DialogResult = true;
        }
        catch (Exception ex)
        {
            if (IsLoaded) ErrorText.Text = ex.Message;
        }
        finally
        {
            if (!done)
            {
                DeleteButton.IsEnabled = true;
                CancelButton.IsEnabled = true;
            }
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
