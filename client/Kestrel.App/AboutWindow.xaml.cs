using System.Reflection;
using System.Windows;

namespace Kestrel.App;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        Theme.UseDarkTitleBar(this);
        VersionText.Text = AppVersion();
    }

    private static string AppVersion()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        if (version is null) return "Unknown";
        var build = version.Build < 0 ? 0 : version.Build;
        return $"{version.Major}.{version.Minor}.{build}";
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
