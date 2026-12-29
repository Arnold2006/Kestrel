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
    public void Installer_folder_gives_each_user_a_private_subfolder()
    {
        var baseDir = TempDir();
        var installerDir = TempDir();
        try
        {
            var alice = AppSettings.LoadDataDir(baseDir, installerDir + "\\", "alice-11111111");
            var bob = AppSettings.LoadDataDir(baseDir, installerDir + "\\", "bob-22222222");
            Assert.Equal(Path.Combine(installerDir, "alice-11111111"), alice);
            Assert.Equal(Path.Combine(installerDir, "bob-22222222"), bob);
            Assert.NotEqual(alice, bob);
        }
        finally
        {
            Directory.Delete(baseDir, true);
            Directory.Delete(installerDir, true);
        }
    }

    [Fact]
    public void Two_users_can_make_and_unlock_their_own_vaults_at_the_same_time()
    {
        var baseDir = TempDir();
        var installerDir = TempDir();
        try
        {
            var aliceDir = AppSettings.LoadDataDir(baseDir, installerDir, "alice-11111111");
            var bobDir = AppSettings.LoadDataDir(baseDir, installerDir, "bob-22222222");
            var aliceVault = new Vault(Path.Combine(aliceDir, "kestrel.vault"));
            var bobVault = new Vault(Path.Combine(bobDir, "kestrel.vault"));
            Directory.CreateDirectory(aliceDir);
            Directory.CreateDirectory(bobDir);
            aliceVault.Create("alice passphrase", Kestrel.Core.Crypto.Bytes.Random(32));
            aliceVault.SaveStoreJson("{\"account\":\"alice\"}");
            bobVault.Create("bob passphrase", Kestrel.Core.Crypto.Bytes.Random(32));
            bobVault.SaveStoreJson("{\"account\":\"bob\"}");

            var aliceAgain = new Vault(Path.Combine(aliceDir, "kestrel.vault"));
            var bobAgain = new Vault(Path.Combine(bobDir, "kestrel.vault"));
            aliceAgain.Unlock("alice passphrase");
            bobAgain.Unlock("bob passphrase");
            Assert.Equal("{\"account\":\"alice\"}", aliceAgain.ReadStoreJson());
            Assert.Equal("{\"account\":\"bob\"}", bobAgain.ReadStoreJson());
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
            Assert.Equal(chosen, AppSettings.LoadDataDir(baseDir, TempDir(), "alice-11111111"));
        }
        finally
        {
            Directory.Delete(baseDir, true);
            Directory.Delete(chosen, true);
        }
    }

    [Fact]
    public void Old_pointer_to_installer_base_folder_now_uses_private_subfolder()
    {
        var baseDir = TempDir();
        var installerDir = TempDir();
        try
        {
            AppSettings.SaveDataDir(baseDir, installerDir);
            var dir = AppSettings.LoadDataDir(baseDir, installerDir, "alice-11111111");
            Assert.Equal(Path.Combine(installerDir, "alice-11111111"), dir);
        }
        finally
        {
            Directory.Delete(baseDir, true);
            Directory.Delete(installerDir, true);
        }
    }

    [Fact]
    public void Legacy_vault_in_installer_folder_moves_to_owner_subfolder()
    {
        var baseDir = TempDir();
        var installerDir = TempDir();
        try
        {
            var legacyVault = new Vault(Path.Combine(installerDir, "kestrel.vault"));
            legacyVault.Create("old passphrase", Kestrel.Core.Crypto.Bytes.Random(32));
            legacyVault.SaveStoreJson("{\"account\":\"old\"}");
            File.WriteAllText(Path.Combine(installerDir, "settings.json"), "{\"RelayUrl\":\"example.onion\"}");

            var userDir = AppSettings.LoadDataDir(baseDir, installerDir, "alice-11111111");
            Assert.False(File.Exists(Path.Combine(installerDir, "kestrel.vault")));
            var moved = new Vault(Path.Combine(userDir, "kestrel.vault"));
            moved.Unlock("old passphrase");
            Assert.Equal("{\"account\":\"old\"}", moved.ReadStoreJson());
            Assert.True(File.Exists(Path.Combine(userDir, "settings.json")));

            // A second user gets a clean folder and the old vault is not there.
            var bobDir = AppSettings.LoadDataDir(baseDir, installerDir, "bob-22222222");
            Assert.False(File.Exists(Path.Combine(bobDir, "kestrel.vault")));
        }
        finally
        {
            Directory.Delete(baseDir, true);
            Directory.Delete(installerDir, true);
        }
    }

    [Fact]
    public void Legacy_vault_of_another_windows_user_stays_where_it_is()
    {
        var baseDir = TempDir();
        var installerDir = TempDir();
        try
        {
            var legacyVault = Path.Combine(installerDir, "kestrel.vault");
            File.WriteAllText(legacyVault, "{\"Version\":1,\"Salt\":\"AAAA\",\"DpapiKey\":\"AAAA\",\"Cipher\":\"\"}");
            var userDir = AppSettings.LoadDataDir(baseDir, installerDir, "bob-22222222");
            Assert.Equal(Path.Combine(installerDir, "bob-22222222"), userDir);
            Assert.True(File.Exists(legacyVault));
            Assert.False(File.Exists(Path.Combine(userDir, "kestrel.vault")));
        }
        finally
        {
            Directory.Delete(baseDir, true);
            Directory.Delete(installerDir, true);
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

    [Fact]
    public void User_folder_name_is_stable_and_unique_per_sid()
    {
        var a = AppSettings.UserFolderName("Ole", "S-1-5-21-1-1001");
        var b = AppSettings.UserFolderName("Ole", "S-1-5-21-2-1001");
        var c = AppSettings.UserFolderName("Ole", "S-1-5-21-1-1001");
        Assert.Equal(a, c);
        Assert.NotEqual(a, b);
        Assert.StartsWith("Ole-", a);
        Assert.Equal(12, a.Length);

        var bad = AppSettings.UserFolderName("a/b:c*?", "S-1-5-21-1-1001");
        Assert.StartsWith("a_b_c__-", bad);
        Assert.DoesNotContain('/', bad);
        Assert.DoesNotContain(':', bad);
    }
}
