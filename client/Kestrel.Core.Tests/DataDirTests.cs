using Kestrel.Core.Net;
using Kestrel.Core.Storage;
using Microsoft.Win32;
using Xunit;

namespace Kestrel.Core.Tests;

public class DataDirTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kestrel-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void Installer_base_folder_is_used_as_it_is()
    {
        var installerDir = TempDir();
        try
        {
            Assert.Equal(installerDir, AppSettings.BaseDataDir(installerDir + "\\"));
        }
        finally { Directory.Delete(installerDir, true); }
    }

    [Fact]
    public void Missing_or_relative_installer_folder_falls_back_to_default()
    {
        Assert.Equal(AppSettings.DefaultBaseDataDir(), AppSettings.BaseDataDir(null));
        Assert.Equal(AppSettings.DefaultBaseDataDir(), AppSettings.BaseDataDir(""));
        Assert.Equal(AppSettings.DefaultBaseDataDir(), AppSettings.BaseDataDir("relative\\folder"));
    }

    [Fact]
    public void Relay_url_presence_ignores_empty_or_spaces()
    {
        Assert.False(new AppSettings().HasRelayUrl);
        Assert.False(new AppSettings { RelayUrl = "   " }.HasRelayUrl);
        Assert.True(new AppSettings { RelayUrl = "http://abcd.onion:8422" }.HasRelayUrl);
    }

    [Fact]
    public void Message_sound_is_on_by_default_and_can_be_saved_off()
    {
        var dir = TempDir();
        try
        {
            Assert.True(AppSettings.Load(dir).PlaySoundOnNewMessage);
            new AppSettings { RelayUrl = "https://example.com:8422", PlaySoundOnNewMessage = false }.Save(dir);
            var saved = AppSettings.Load(dir);
            Assert.False(saved.PlaySoundOnNewMessage);
            Assert.Equal("https://example.com:8422", saved.RelayUrl);

            // An older settings file has no sound field. The sound stays on.
            File.WriteAllText(Path.Combine(dir, "settings.json"), "{\"RelayUrl\":\"https://example.com:8422\"}");
            var upgraded = AppSettings.Load(dir);
            Assert.True(upgraded.PlaySoundOnNewMessage);
            Assert.Equal("https://example.com:8422", upgraded.RelayUrl);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Relay_address_refuses_plain_http_to_a_clearnet_host()
    {
        var e = Assert.Throws<ArgumentException>(() => RelayClient.NormalizeBaseUrl("http://example.com:8422"));
        Assert.Contains("https://", e.Message);
        Assert.Throws<ArgumentException>(() => new RelayClient("http://example.com:8422"));
    }

    [Fact]
    public void Relay_address_allows_https_and_valid_onion()
    {
        var onion = new string('a', 56) + ".onion";
        Assert.Equal("https://example.com:8422", RelayClient.NormalizeBaseUrl("https://example.com:8422/"));
        Assert.Equal($"http://{onion}:8422", RelayClient.NormalizeBaseUrl($"http://{onion}:8422"));
        Assert.Equal($"http://{onion}:8422", RelayClient.NormalizeBaseUrl($"{onion}:8422"));
        Assert.Equal("https://example.com:8422", RelayClient.NormalizeBaseUrl("example.com:8422"));
        Assert.Equal("http://127.0.0.1:1234", RelayClient.NormalizeBaseUrl("http://127.0.0.1:1234"));
        Assert.Equal("http://localhost:1234", RelayClient.NormalizeBaseUrl("http://localhost:1234"));
        Assert.Equal("http://[::1]:1234", RelayClient.NormalizeBaseUrl("http://[::1]:1234"));
        Assert.Equal("https://example.com:8422", RelayClient.NormalizeBaseUrl("HTTPS://example.com:8422"));
    }

    [Fact]
    public void Relay_address_rejects_a_bad_onion_name()
    {
        Assert.Throws<ArgumentException>(() => RelayClient.NormalizeBaseUrl("http://abcd.onion:8422"));
        Assert.Throws<ArgumentException>(() => RelayClient.NormalizeBaseUrl("http://" + new string('1', 56) + ".onion:8422"));
        Assert.Throws<ArgumentException>(() => RelayClient.NormalizeBaseUrl("https://" + new string('a', 40) + ".onion:8422"));
        Assert.Throws<ArgumentException>(() => RelayClient.NormalizeBaseUrl("http://user:pass@example.com:8422"));
        Assert.Throws<ArgumentException>(() => RelayClient.NormalizeBaseUrl("http://example.com:8422/?x=1"));
    }

    private sealed class TestRegistryRoot : IDisposable
    {
        public string Root { get; } = @"Software\KestrelTests-" + Guid.NewGuid().ToString("N");
        public string Run => Root + @"\Run";
        public string Approved => Root + @"\Approved";

        public void Dispose()
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(Root, throwOnMissingSubKey: false); }
            catch { /* best effort */ }
        }
    }

    [Fact]
    public void Startup_command_quotes_the_program_path()
    {
        Assert.Equal("\"C:\\Program Files\\Kestrel\\Kestrel.exe\"",
            StartupRegistration.RunCommand(@"C:\Program Files\Kestrel\Kestrel.exe"));
        Assert.Throws<ArgumentException>(() => StartupRegistration.RunCommand(""));
        Assert.Throws<ArgumentException>(() => StartupRegistration.RunCommand(null));
        Assert.Throws<ArgumentException>(() => StartupRegistration.RunCommand(@"Kestrel.exe"));
        Assert.Throws<ArgumentException>(() => StartupRegistration.RunCommand(@"relative\Kestrel.exe"));
    }

    [Fact]
    public void Startup_option_adds_and_removes_the_current_user_run_value()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var test = new TestRegistryRoot();
        var exe = @"C:\Program Files\Kestrel\Kestrel.exe";
        Assert.False(StartupRegistration.IsEnabled(test.Run, test.Approved, exe));

        StartupRegistration.SetEnabled(true, exe, test.Run, test.Approved);
        Assert.True(StartupRegistration.IsEnabled(test.Run, test.Approved, exe));
        using (var key = Registry.CurrentUser.OpenSubKey(test.Run))
            Assert.Equal("\"" + exe + "\"", key?.GetValue(StartupRegistration.ValueName));

        // A value for another program path is not this Kestrel.
        Assert.False(StartupRegistration.IsEnabled(test.Run, test.Approved, @"C:\Other\Kestrel.exe"));

        StartupRegistration.SetEnabled(false, exe, test.Run, test.Approved);
        Assert.False(StartupRegistration.IsEnabled(test.Run, test.Approved, exe));
        StartupRegistration.SetEnabled(false, exe, test.Run, test.Approved);
        Assert.False(StartupRegistration.IsEnabled(test.Run, test.Approved, exe));
    }

    [Fact]
    public void Startup_option_clears_a_task_manager_disable_flag()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var test = new TestRegistryRoot();
        var exe = @"C:\Program Files\Kestrel\Kestrel.exe";
        using (var run = Registry.CurrentUser.CreateSubKey(test.Run))
            run.SetValue(StartupRegistration.ValueName, "\"C:\\Old\\Kestrel.exe\"");
        using (var approved = Registry.CurrentUser.CreateSubKey(test.Approved))
            approved.SetValue(StartupRegistration.ValueName, new byte[] { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });

        // Windows disabled the entry in the startup app list.
        Assert.False(StartupRegistration.IsEnabled(test.Run, test.Approved, @"C:\Old\Kestrel.exe"));
        Assert.False(StartupRegistration.IsEnabled(test.Run, test.Approved, exe));

        StartupRegistration.SetEnabled(true, exe, test.Run, test.Approved);
        Assert.True(StartupRegistration.IsEnabled(test.Run, test.Approved, exe));
        using (var run = Registry.CurrentUser.OpenSubKey(test.Run))
            Assert.Equal("\"" + exe + "\"", run?.GetValue(StartupRegistration.ValueName));
        using (var approved = Registry.CurrentUser.OpenSubKey(test.Approved))
            Assert.Null(approved?.GetValue(StartupRegistration.ValueName));
    }

    [Fact]
    public void Startup_option_rejects_a_missing_program_path()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var test = new TestRegistryRoot();
        var exe = @"C:\Program Files\Kestrel\Kestrel.exe";
        Assert.Throws<ArgumentException>(() => StartupRegistration.SetEnabled(true, "", test.Run, null));
        Assert.False(StartupRegistration.IsEnabled(test.Run, null, exe));
        using (var key = Registry.CurrentUser.OpenSubKey(test.Root))
            Assert.Null(key);
    }
}
