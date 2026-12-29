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
}
