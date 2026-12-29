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
    public void Missing_pointer_falls_back_to_default_data_dir()
    {
        var baseDir = TempDir();
        try
        {
            Assert.Equal(baseDir, AppSettings.LoadDataDir(baseDir));
        }
        finally { Directory.Delete(baseDir, true); }
    }

    [Fact]
    public void Saved_data_dir_round_trips()
    {
        var baseDir = TempDir();
        var chosen = TempDir();
        try
        {
            AppSettings.SaveDataDir(baseDir, chosen);
            Assert.Equal(chosen, AppSettings.LoadDataDir(baseDir));
        }
        finally
        {
            Directory.Delete(baseDir, true);
            Directory.Delete(chosen, true);
        }
    }

    [Fact]
    public void Installer_data_dir_is_used_when_no_pointer_exists()
    {
        var baseDir = TempDir();
        var installerDir = TempDir();
        try
        {
            Assert.Equal(installerDir, AppSettings.LoadDataDir(baseDir, installerDir + "\\"));
        }
        finally
        {
            Directory.Delete(baseDir, true);
            Directory.Delete(installerDir, true);
        }
    }

    [Fact]
    public void Pointer_chosen_in_app_wins_over_installer_data_dir()
    {
        var baseDir = TempDir();
        var chosen = TempDir();
        try
        {
            AppSettings.SaveDataDir(baseDir, chosen);
            Assert.Equal(chosen, AppSettings.LoadDataDir(baseDir, TempDir()));
        }
        finally
        {
            Directory.Delete(baseDir, true);
            Directory.Delete(chosen, true);
        }
    }

    [Fact]
    public void Empty_or_relative_installer_data_dir_is_ignored()
    {
        var baseDir = TempDir();
        try
        {
            Assert.Equal(baseDir, AppSettings.LoadDataDir(baseDir, null));
            Assert.Equal(baseDir, AppSettings.LoadDataDir(baseDir, ""));
            Assert.Equal(baseDir, AppSettings.LoadDataDir(baseDir, "relative\\folder"));
        }
        finally { Directory.Delete(baseDir, true); }
    }

    [Fact]
    public void Relative_or_bad_pointer_falls_back_to_default_data_dir()
    {
        var baseDir = TempDir();
        try
        {
            AppSettings.SaveDataDir(baseDir, "relative\\folder");
            Assert.Equal(baseDir, AppSettings.LoadDataDir(baseDir));
            File.WriteAllText(Path.Combine(baseDir, "datadir.txt"), "   ");
            Assert.Equal(baseDir, AppSettings.LoadDataDir(baseDir));
        }
        finally { Directory.Delete(baseDir, true); }
    }
}
