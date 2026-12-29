using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Konscious.Security.Cryptography;
using Kestrel.Core.Crypto;
using Kestrel.Core.Storage;
using Xunit;

namespace Kestrel.Core.Tests;

public class AccountStoreTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kestrel-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void User_folder_is_the_username_under_the_base_folder()
    {
        var baseDir = TempDir();
        try
        {
            var created = AccountStore.CreateAccount(baseDir, "Alice", "alice passphrase", memoryKb: 4096, iterations: 1);
            Assert.Equal(Path.Combine(baseDir, "Alice"), created.Account.FolderPath);
            Assert.True(File.Exists(Path.Combine(baseDir, "Alice", "kestrel.vault")));
            Assert.True(AccountStore.AccountExists(baseDir, "Alice"));
            Assert.True(AccountStore.AccountExists(baseDir, "alice"));
            Assert.False(AccountStore.AccountExists(baseDir, "Bob"));

            // No list or index files are made in the base folder.
            Assert.Empty(Directory.GetFiles(baseDir));
        }
        finally { Directory.Delete(baseDir, true); }
    }

    [Fact]
    public void Two_users_login_with_their_own_username_and_passphrase()
    {
        var baseDir = TempDir();
        try
        {
            AccountStore.CreateAccount(baseDir, "Alice", "alice passphrase", memoryKb: 4096, iterations: 1);
            AccountStore.CreateAccount(baseDir, "Bob", "bob passphrase", memoryKb: 4096, iterations: 1);

            var alice = AccountStore.Login(baseDir, "Alice", "alice passphrase");
            Assert.Equal("Alice", alice.Store.Account!.Name);
            Assert.Equal(Path.Combine(baseDir, "Alice"), alice.Account.FolderPath);

            var bob = AccountStore.Login(baseDir, "bob", "bob passphrase");
            Assert.Equal("Bob", bob.Store.Account!.Name);
            Assert.Equal(Path.Combine(baseDir, "bob"), bob.Account.FolderPath);

            Assert.NotEqual(alice.Store.Account.UserId, bob.Store.Account.UserId);

            var wrong = Assert.Throws<VaultException>(() => AccountStore.Login(baseDir, "Alice", "bob passphrase"));
            Assert.Contains("Wrong passphrase", wrong.Message);
        }
        finally { Directory.Delete(baseDir, true); }
    }

    [Fact]
    public void Unknown_username_says_to_create_a_new_user()
    {
        var baseDir = TempDir();
        try
        {
            var ex = Assert.Throws<VaultException>(() => AccountStore.Login(baseDir, "Nobody", "some passphrase"));
            Assert.Contains("No user with this name", ex.Message);
            Assert.Contains("Create new user", ex.Message);
        }
        finally { Directory.Delete(baseDir, true); }
    }

    [Fact]
    public void New_vault_is_not_tied_to_a_windows_user()
    {
        var baseDir = TempDir();
        try
        {
            var created = AccountStore.CreateAccount(baseDir, "Alice", "alice passphrase", memoryKb: 4096, iterations: 1);
            var json = File.ReadAllText(Path.Combine(baseDir, "Alice", "kestrel.vault"));
            var header = JsonSerializer.Deserialize<VaultFile>(json)!;
            Assert.Equal(2, header.Version);
            Assert.Equal("", header.DpapiKey);
        }
        finally { Directory.Delete(baseDir, true); }
    }

    [Fact]
    public void Duplicate_user_name_is_rejected_ignoring_case()
    {
        var baseDir = TempDir();
        try
        {
            AccountStore.CreateAccount(baseDir, "Alice", "alice passphrase", memoryKb: 4096, iterations: 1);
            var ex = Assert.Throws<InvalidOperationException>(() =>
                AccountStore.CreateAccount(baseDir, "alice", "another passphrase", memoryKb: 4096, iterations: 1));
            Assert.Contains("already exists", ex.Message);
        }
        finally { Directory.Delete(baseDir, true); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("a:b")]
    [InlineData("..")]
    [InlineData(".hidden")]
    [InlineData("name.")]
    [InlineData("CON")]
    [InlineData("com1")]
    [InlineData("this username is much too long for one folder name xxxx")]
    public void Bad_username_is_rejected(string name)
    {
        var baseDir = TempDir();
        try
        {
            Assert.Throws<ArgumentException>(() =>
                AccountStore.CreateAccount(baseDir, name, "long enough passphrase", memoryKb: 4096, iterations: 1));
            Assert.Empty(Directory.GetFileSystemEntries(baseDir));
        }
        finally { Directory.Delete(baseDir, true); }
    }

    [Fact]
    public void Short_passphrase_is_rejected()
    {
        var baseDir = TempDir();
        try
        {
            Assert.Throws<ArgumentException>(() =>
                AccountStore.CreateAccount(baseDir, "Alice", "short", memoryKb: 4096, iterations: 1));
            Assert.Empty(Directory.GetFileSystemEntries(baseDir));
        }
        finally { Directory.Delete(baseDir, true); }
    }

    [Fact]
    public void Old_root_vault_moves_into_the_typed_username_folder_after_login()
    {
        var baseDir = TempDir();
        try
        {
            var legacyPath = Path.Combine(baseDir, "kestrel.vault");
            CreateLegacyV1Vault(legacyPath, "old passphrase", "Old User");
            File.WriteAllText(Path.Combine(baseDir, "settings.json"), "{\"RelayUrl\":\"example.onion:8422\"}");

            // Wrong typed username with the right passphrase does not move anything.
            var wrongName = Assert.Throws<VaultException>(() => AccountStore.Login(baseDir, "Alice", "old passphrase"));
            Assert.Contains("No user with this name", wrongName.Message);
            Assert.True(File.Exists(legacyPath));

            // Wrong passphrase does not move anything either.
            Assert.Throws<VaultException>(() => AccountStore.Login(baseDir, "Old User", "wrong passphrase"));
            Assert.True(File.Exists(legacyPath));

            var opened = AccountStore.Login(baseDir, "Old User", "old passphrase");
            Assert.Equal("Old User", opened.Store.Account!.Name);
            var newDir = Path.Combine(baseDir, "Old User");
            Assert.Equal(newDir, opened.Account.FolderPath);
            Assert.False(File.Exists(legacyPath));
            Assert.True(File.Exists(Path.Combine(newDir, "kestrel.vault")));
            Assert.True(File.Exists(Path.Combine(newDir, "settings.json")));
            Assert.Equal(2, opened.Vault.Header.Version);
            Assert.Equal("", opened.Vault.Header.DpapiKey);

            // It works again from the username folder.
            var again = AccountStore.Login(baseDir, "Old User", "old passphrase");
            Assert.Equal("Old User", again.Store.Account!.Name);
        }
        finally { Directory.Delete(baseDir, true); }
    }

    [Fact]
    public void Creating_a_user_that_only_exists_as_old_root_vault_is_rejected()
    {
        var baseDir = TempDir();
        try
        {
            CreateLegacyV1Vault(Path.Combine(baseDir, "kestrel.vault"), "old passphrase", "Old User");
            var ex = Assert.Throws<InvalidOperationException>(() =>
                AccountStore.CreateAccount(baseDir, "Old User", "old passphrase", memoryKb: 4096, iterations: 1));
            Assert.Contains("already exists", ex.Message);
            Assert.True(File.Exists(Path.Combine(baseDir, "kestrel.vault")));
            Assert.False(Directory.Exists(Path.Combine(baseDir, "Old User")));
        }
        finally { Directory.Delete(baseDir, true); }
    }

    /// <summary>Make a version 1 vault like versions 0.3.0 to 0.5.0 did.</summary>
    private static void CreateLegacyV1Vault(string path, string passphrase, string accountName)
    {
        const int memoryKb = 4096, iterations = 1, parallelism = 1;
        var salt = Bytes.Random(32);
        var dpapiKey = Bytes.Random(32);
        var protectedKey = ProtectedData.Protect(dpapiKey, salt, DataProtectionScope.CurrentUser);
        var saltB64 = Convert.ToBase64String(salt);
        var dpapiB64 = Convert.ToBase64String(protectedKey);

        var argon = new Argon2id(Encoding.UTF8.GetBytes(passphrase))
        {
            Salt = salt,
            MemorySize = memoryKb,
            Iterations = iterations,
            DegreeOfParallelism = parallelism,
        };
        var passKey = argon.GetBytes(32);
        var combined = new byte[64];
        Buffer.BlockCopy(passKey, 0, combined, 0, 32);
        Buffer.BlockCopy(dpapiKey, 0, combined, 32, 32);
        var dataKey = Bytes.Hkdf(combined, salt, "KestrelVaultV1", 32);

        var store = new StoreData { Account = AccountFactory.NewAccount(accountName) };
        var plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(store));
        var aad = Encoding.UTF8.GetBytes("KestrelVaultV1:" + saltB64 + ":" + dpapiB64);
        var cipher = SodiumBox.Seal(dataKey, plain, aad);

        var header = new VaultFile
        {
            Version = 1,
            MemoryKb = memoryKb,
            Iterations = iterations,
            Parallelism = parallelism,
            Salt = saltB64,
            DpapiKey = dpapiB64,
            Cipher = Convert.ToBase64String(cipher),
        };
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(header));
    }
}
