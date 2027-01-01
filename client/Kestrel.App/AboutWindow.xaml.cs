using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;

namespace Kestrel.App;

public partial class AboutWindow : Window
{
    private sealed record LibraryInfo(string Name, string Version);

    public AboutWindow()
    {
        InitializeComponent();
        Theme.UseDarkTitleBar(this);
        VersionText.Text = AppVersion();
        LibrariesList.ItemsSource = LibraryVersions();
    }

    private static string AppVersion()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        if (version is null) return "Unknown";
        var build = version.Build < 0 ? 0 : version.Build;
        return $"{version.Major}.{version.Minor}.{build}";
    }

    private static IReadOnlyList<LibraryInfo> LibraryVersions()
    {
        return new[]
        {
            new LibraryInfo(".NET runtime", Environment.Version.ToString()),
            new LibraryInfo("LibVLCSharp", ManagedVersion("LibVLCSharp.WPF.dll")),
            new LibraryInfo("libVLC", NativeVersion("libvlc", "win-x64", "libvlc.dll")),
            new LibraryInfo("QRCoder", ManagedVersion("QRCoder.dll")),
            new LibraryInfo("SkiaSharp", ManagedVersion("SkiaSharp.dll")),
            new LibraryInfo("Sodium.Core", ManagedVersion("Sodium.Core.dll")),
            new LibraryInfo("libsodium", NativeVersion("libsodium.dll")),
            new LibraryInfo("Argon2", ManagedVersion("Konscious.Security.Cryptography.Argon2.dll")),
            new LibraryInfo("Blake2", ManagedVersion("Konscious.Security.Cryptography.Blake2.dll")),
            new LibraryInfo("ProtectedData", ManagedVersion("System.Security.Cryptography.ProtectedData.dll")),
        };
    }

    private static string ManagedVersion(string fileName) => LibraryVersion(fileName, managed: true);

    private static string NativeVersion(params string[] parts) => LibraryVersion(Path.Combine(parts), managed: false);

    private static string LibraryVersion(string relativePath, bool managed)
    {
        var path = Path.Combine(AppContext.BaseDirectory, relativePath);
        if (!File.Exists(path)) return "Unknown";
        var info = FileVersionInfo.GetVersionInfo(path);
        var version = managed ? info.ProductVersion : info.FileVersion;
        if (string.IsNullOrWhiteSpace(version)) version = info.FileVersion;
        if (string.IsNullOrWhiteSpace(version)) return "Unknown";
        var plus = version.IndexOf('+');
        if (plus >= 0) version = version[..plus];
        version = version.Trim();
        var numbers = version.Split('.');
        return numbers.Length == 4 && numbers[3] == "0" ? string.Join(".", numbers, 0, 3) : version;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
