using System.Windows;
using Kestrel.Core.Crypto;

namespace Kestrel.App;

public partial class AddContactWindow : Window
{
    public Invite? ResultInvite { get; private set; }
    public string ResultName { get; private set; } = "";

    public AddContactWindow()
    {
        InitializeComponent();
        Theme.UseDarkTitleBar(this);
        Loaded += (_, _) => CodeBox.Focus();
    }

    private void AddButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var invite = Invite.Parse(CodeBox.Text);
            ResultInvite = invite;
            ResultName = NameBox.Text.Trim();
            DialogResult = true;
        }
        catch (FormatException ex)
        {
            ErrorText.Text = ex.Message;
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
