using Kestrel.Core.Net;
using Kestrel.Core.Storage;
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
}
