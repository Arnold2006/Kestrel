using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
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

    private static string ReadVaultFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [Fact]
    public void User_folder_is_the_username_under_the_base_folder()
    {
        var baseDir = TempDir();
        try
        {
            using var created = AccountStore.CreateAccount(baseDir, "Alice", "alice passphrase", memoryKb: 4096, iterations: 1);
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
    public void New_user_folder_is_private_to_the_windows_user_who_made_it()
    {
        if (!OperatingSystem.IsWindows()) return;
        var baseDir = TempDir();
        try
        {
            using var created = AccountStore.CreateAccount(baseDir, "Alice", "alice passphrase", memoryKb: 4096, iterations: 1);
            var security = new DirectoryInfo(created.Account.FolderPath).GetAccessControl();
            Assert.True(security.AreAccessRulesProtected);
            var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>().ToList();
            var authUsers = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
            Assert.DoesNotContain(rules, r => r.IdentityReference.Value == authUsers.Value);
            var me = WindowsIdentity.GetCurrent().User!;
            Assert.Contains(rules, r => r.IdentityReference.Value == me.Value &&
                r.AccessControlType == AccessControlType.Allow &&
                (r.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl);
            Assert.Contains(rules, r => r.IdentityReference.Value ==
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value);

            // Files written later inherit only the private rules.
            var probe = Path.Combine(created.Account.FolderPath, "probe.txt");
            File.WriteAllText(probe, "x");
            var fileRules = new FileInfo(probe).GetAccessControl()
                .GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>().ToList();
            Assert.DoesNotContain(fileRules, r => r.IdentityReference.Value == authUsers.Value);
            var lockFile = Path.Combine(created.Account.FolderPath, AccountStore.LockFileName);
            Assert.True(File.Exists(lockFile));
            var lockRules = new FileInfo(lockFile).GetAccessControl()
                .GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>().ToList();
            Assert.DoesNotContain(lockRules, r => r.IdentityReference.Value == authUsers.Value);
        }
        finally { Directory.Delete(baseDir, true); }
    }

    [Fact]
    public void Startup_repair_removes_old_wide_acl_from_user_folders()
    {
        if (!OperatingSystem.IsWindows()) return;
        var baseDir = TempDir();
        try
        {
            using var created = AccountStore.CreateAccount(baseDir, "Alice", "alice passphrase", memoryKb: 4096, iterations: 1);
            var dir = created.Account.FolderPath;
            var info = new DirectoryInfo(dir);
            var wide = new DirectorySecurity();
            wide.SetAccessRuleProtection(false, false);
            wide.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            info.SetAccessControl(wide);
            var authUsers = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
            var before = info.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>();
            Assert.Contains(before, r => r.IdentityReference.Value == authUsers.Value);

            // The app runs this at startup, before any login or vault handle.
            created.Vault.Lock();
            AccountStore.ProtectUserFolders(baseDir);

            var security = info.GetAccessControl();
            Assert.True(security.AreAccessRulesProtected);
            var after = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>();
            Assert.DoesNotContain(after, r => r.IdentityReference.Value == authUsers.Value);
            var vaultAcl = new FileInfo(Path.Combine(dir, "kestrel.vault")).GetAccessControl()
                .GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>();
            Assert.DoesNotContain(vaultAcl, r => r.IdentityReference.Value == authUsers.Value);
        }
        finally { Directory.Delete(baseDir, true); }
    }

    private static SecurityIdentifier AuthUsersSid() =>
        new(WellKnownSidType.AuthenticatedUserSid, null);

    private static void SetWideDirectoryAcl(string dir)
    {
        var wide = new DirectorySecurity();
        wide.SetAccessRuleProtection(true, false);
        wide.AddAccessRule(new FileSystemAccessRule(
            AuthUsersSid(), FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(dir).SetAccessControl(wide);
    }

    private static bool HasAuthUsersRule(string path)
    {
        var info = new DirectoryInfo(path);
        return info.GetAccessControl()
            .GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Any(r => r.IdentityReference.Value == AuthUsersSid().Value);
    }

    [Fact]
    public void Wrong_passphrase_does_not_change_the_folder_acl()
    {
        if (!OperatingSystem.IsWindows()) return;
        var baseDir = TempDir();
        CreatedAccount? created = null;
        try
        {
            created = AccountStore.CreateAccount(baseDir, "Alice", "alice passphrase", memoryKb: 4096, iterations: 1);
            SetWideDirectoryAcl(created.Account.FolderPath);
            Assert.True(HasAuthUsersRule(created.Account.FolderPath));
            created.Vault.Lock();

            var wrong = Assert.Throws<VaultException>(() => AccountStore.Login(baseDir, "Alice", "wrong passphrase"));
            Assert.Contains("Wrong passphrase", wrong.Message);
            Assert.True(HasAuthUsersRule(created.Account.FolderPath));

            using (var opened = AccountStore.Login(baseDir, "Alice", "alice passphrase"))
            {
                Assert.False(HasAuthUsersRule(created.Account.FolderPath));
                Assert.False(HasAuthUsersRule(Path.Combine(created.Account.FolderPath, "kestrel.vault")));
            }
            // The handle-based repair also tightened the vault and lock files.
            Assert.DoesNotContain(
                new FileInfo(Path.Combine(created.Account.FolderPath, "kestrel.vault")).GetAccessControl()
                    .GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(),
                r => r.IdentityReference.Value == AuthUsersSid().Value);
        }
        finally
        {
            created?.Vault.Lock();
            Directory.Delete(baseDir, true);
        }
    }

    [Fact]
    public void Startup_repair_leaves_other_folders_alone()
    {
        if (!OperatingSystem.IsWindows()) return;
        var baseDir = TempDir();
        try
        {
            using var created = AccountStore.CreateAccount(baseDir, "Alice", "alice passphrase", memoryKb: 4096, iterations: 1);
            var unrelated = Path.Combine(baseDir, "Not A Kestrel User");
            Directory.CreateDirectory(unrelated);
            SetWideDirectoryAcl(unrelated);
            Assert.True(HasAuthUsersRule(unrelated));

            AccountStore.ProtectUserFolders(baseDir);

            Assert.True(HasAuthUsersRule(unrelated));
        }
        finally { Directory.Delete(baseDir, true); }
    }

    [Fact]
    public void Startup_repair_does_not_follow_junctions()
    {
        if (!OperatingSystem.IsWindows()) return;
        var baseDir = TempDir();
        var outside = TempDir();
        try
        {
            using var created = AccountStore.CreateAccount(baseDir, "Alice", "alice passphrase", memoryKb: 4096, iterations: 1);
            SetWideDirectoryAcl(created.Account.FolderPath);
            SetWideDirectoryAcl(outside);
            var link = Path.Combine(created.Account.FolderPath, "media-link");
            var psi = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("mklink");
            psi.ArgumentList.Add("/J");
            psi.ArgumentList.Add(link);
            psi.ArgumentList.Add(outside);
            using (var process = Process.Start(psi))
            {
                Assert.NotNull(process);
                Assert.True(process!.WaitForExit(10000));
                Assert.Equal(0, process.ExitCode);
            }
            Assert.True(HasAuthUsersRule(outside));

            created.Vault.Lock();
            AccountStore.ProtectUserFolders(baseDir);

            Assert.False(HasAuthUsersRule(created.Account.FolderPath));
            Assert.True(HasAuthUsersRule(outside));
            Directory.Delete(link);
        }
        finally
        {
            try { Directory.Delete(baseDir, true); } catch { /* best effort */ }
            try { Directory.Delete(outside, true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void Two_users_login_with_their_own_username_and_passphrase()
    {
        var baseDir = TempDir();
        try
        {
            using var createdAlice = AccountStore.CreateAccount(baseDir, "Alice", "alice passphrase", memoryKb: 4096, iterations: 1);
            using var createdBob = AccountStore.CreateAccount(baseDir, "Bob", "bob passphrase", memoryKb: 4096, iterations: 1);
            createdAlice.Vault.Lock();
            createdBob.Vault.Lock();

            using (var alice = AccountStore.Login(baseDir, "Alice", "alice passphrase"))
            using (var bob = AccountStore.Login(baseDir, "bob", "bob passphrase"))
            {
                // Two different users can be open in two windows at the same time.
                Assert.Equal("Alice", alice.Store.Account!.Name);
                Assert.Equal(Path.Combine(baseDir, "Alice"), alice.Account.FolderPath);
                Assert.Equal("Bob", bob.Store.Account!.Name);
                Assert.Equal(Path.Combine(baseDir, "bob"), bob.Account.FolderPath);
                Assert.NotEqual(alice.Store.Account.UserId, bob.Store.Account.UserId);
            }

            var wrong = Assert.Throws<VaultException>(() => AccountStore.Login(baseDir, "Alice", "bob passphrase"));
            Assert.Contains("Wrong passphrase", wrong.Message);
        }
        finally { Directory.Delete(baseDir, true); }
    }

    [Fact]
    public void Open_user_cannot_be_opened_or_recreated_by_another_window()
    {
        var baseDir = TempDir();
        CreatedAccount? created = null;
        try
        {
            created = AccountStore.CreateAccount(baseDir, "Alice", "alice passphrase", memoryKb: 4096, iterations: 1);
            var path = Path.Combine(created.Account.FolderPath, "kestrel.vault");
            var before = ReadVaultFile(path);

            // Another program with the same Windows user rights cannot write,
            // delete or replace the vault while this session holds it open.
            var other = path + ".other";
            File.WriteAllText(other, "other");
            try
            {
                Assert.Throws<IOException>(() => File.WriteAllText(path, "tampered"));
                Assert.Throws<IOException>(() => File.Delete(path));
                var move = Record.Exception(() => File.Move(other, path, overwrite: true));
                Assert.True(move is IOException or UnauthorizedAccessException, move?.GetType().Name ?? "no error");
            }
            finally { if (File.Exists(other)) File.Delete(other); }

            var login = Assert.Throws<VaultException>(() => AccountStore.Login(baseDir, "Alice", "alice passphrase"));
            Assert.Contains("another Kestrel window", login.Message);
            var upper = Assert.Throws<VaultException>(() => AccountStore.Login(baseDir, "ALICE", "alice passphrase"));
            Assert.Contains("another Kestrel window", upper.Message);
            var again = Assert.Throws<InvalidOperationException>(() =>
                AccountStore.CreateAccount(baseDir, "alice", "new passphrase", memoryKb: 4096, iterations: 1));
            Assert.Contains("already exists", again.Message);

            // The vault file is unchanged and the open session still has its data.
            Assert.Equal(before, ReadVaultFile(path));
            Assert.Equal("Alice", created.Store.Account!.Name);

            // Lock releases the user for a new login.
            created.Vault.Lock();
            using var opened = AccountStore.Login(baseDir, "alice", "alice passphrase");
            Assert.Equal("Alice", opened.Store.Account!.Name);
            Assert.Equal(before, ReadVaultFile(path));
        }
        finally
        {
            created?.Vault.Lock();
            Directory.Delete(baseDir, true);
        }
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
            using var created = AccountStore.CreateAccount(baseDir, "Alice", "alice passphrase", memoryKb: 4096, iterations: 1);
            var json = ReadVaultFile(Path.Combine(baseDir, "Alice", "kestrel.vault"));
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
            using var created = AccountStore.CreateAccount(baseDir, "Alice", "alice passphrase", memoryKb: 4096, iterations: 1);
            var ex = Assert.Throws<InvalidOperationException>(() =>
                AccountStore.CreateAccount(baseDir, "alice", "another passphrase", memoryKb: 4096, iterations: 1));
            Assert.Contains("already exists", ex.Message);
        }
        finally { Directory.Delete(baseDir, true); }
    }

    [Fact]
    public void DeleteAccountRemovesTheWholeUserFolder()
    {
        var baseDir = TempDir();
        try
        {
            using var created = AccountStore.CreateAccount(baseDir, "Alice", "alice passphrase", memoryKb: 4096, iterations: 1);
            var dir = created.Account.FolderPath;
            File.WriteAllText(Path.Combine(dir, "extra.txt"), "x");
            created.Vault.Lock();

            var result = AccountStore.DeleteAccount(baseDir, "alice");

            Assert.True(result.CleanupComplete);
            Assert.False(Directory.Exists(dir));
            Assert.False(AccountStore.AccountExists(baseDir, "Alice"));
            Assert.Empty(Directory.GetDirectories(baseDir));
            using var again = AccountStore.CreateAccount(baseDir, "Alice", "new passphrase", memoryKb: 4096, iterations: 1);
            Assert.True(AccountStore.AccountExists(baseDir, "Alice"));
        }
        finally { Directory.Delete(baseDir, true); }
    }

    [Fact]
    public void DeleteAccountRefusesAnOpenUser()
    {
        var baseDir = TempDir();
        CreatedAccount? created = null;
        try
        {
            created = AccountStore.CreateAccount(baseDir, "Alice", "alice passphrase", memoryKb: 4096, iterations: 1);
            var folder = created.Account.FolderPath;
            var path = Path.Combine(folder, "kestrel.vault");
            var before = ReadVaultFile(path);

            var ex = Assert.Throws<VaultException>(() => AccountStore.DeleteAccount(baseDir, "Alice"));
            Assert.Contains("another Kestrel window", ex.Message);
            Assert.True(File.Exists(path));
            Assert.Equal(before, ReadVaultFile(path));

            // The open session can check the passphrase without changing the vault.
            Assert.True(created.Vault.CheckPassphrase("alice passphrase"));
            Assert.False(created.Vault.CheckPassphrase("wrong passphrase"));
            Assert.Equal(before, ReadVaultFile(path));

            created.Vault.Lock();
            var result = AccountStore.DeleteAccount(baseDir, "Alice");
            Assert.True(result.CleanupComplete);
            Assert.False(Directory.Exists(folder));
        }
        finally
        {
            created?.Vault.Lock();
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        }
    }

    [Fact]
    public void DeleteAccountDoesNotFollowLinksInTheUserFolder()
    {
        if (!OperatingSystem.IsWindows()) return;
        var baseDir = TempDir();
        var outside = TempDir();
        try
        {
            using var created = AccountStore.CreateAccount(baseDir, "Alice", "alice passphrase", memoryKb: 4096, iterations: 1);
            var outsideFile = Path.Combine(outside, "keep.txt");
            File.WriteAllText(outsideFile, "keep");
            var link = Path.Combine(created.Account.FolderPath, "media-link");
            var psi = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("mklink");
            psi.ArgumentList.Add("/J");
            psi.ArgumentList.Add(link);
            psi.ArgumentList.Add(outside);
            using (var process = Process.Start(psi))
            {
                Assert.NotNull(process);
                Assert.True(process!.WaitForExit(10000));
                Assert.Equal(0, process.ExitCode);
            }
            created.Vault.Lock();

            var result = AccountStore.DeleteAccount(baseDir, "Alice");

            Assert.True(result.CleanupComplete);
            Assert.False(Directory.Exists(created.Account.FolderPath));
            Assert.Equal("keep", File.ReadAllText(outsideFile));
        }
        finally
        {
            try { Directory.Delete(baseDir, true); } catch { /* best effort */ }
            try { Directory.Delete(outside, true); } catch { /* best effort */ }
        }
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

            var newDir = Path.Combine(baseDir, "Old User");

            // Wrong typed username with the right passphrase does not move anything.
            var wrongName = Assert.Throws<VaultException>(() => AccountStore.Login(baseDir, "Alice", "old passphrase"));
            Assert.Contains("No user with this name", wrongName.Message);
            Assert.True(File.Exists(legacyPath));
            Assert.False(Directory.Exists(newDir));

            // Wrong passphrase does not move anything either.
            var wrongPass = Assert.Throws<VaultException>(() => AccountStore.Login(baseDir, "Old User", "wrong passphrase"));
            Assert.Contains("Wrong passphrase", wrongPass.Message);
            Assert.True(File.Exists(legacyPath));
            Assert.False(Directory.Exists(newDir));

            string beforeOpen;
            using (var opened = AccountStore.Login(baseDir, "Old User", "old passphrase"))
            {
                Assert.Equal("Old User", opened.Store.Account!.Name);
                Assert.Equal(newDir, opened.Account.FolderPath);
                Assert.False(File.Exists(legacyPath));
                Assert.True(File.Exists(Path.Combine(newDir, "kestrel.vault")));
                Assert.True(File.Exists(Path.Combine(newDir, "settings.json")));
                Assert.Equal(2, opened.Vault.Header.Version);
                Assert.Equal("", opened.Vault.Header.DpapiKey);
                Assert.True(File.Exists(Path.Combine(newDir, AccountStore.LockFileName)));

                // Another window cannot open the user while this window holds it.
                var busy = Assert.Throws<VaultException>(() => AccountStore.Login(baseDir, "Old User", "old passphrase"));
                Assert.Contains("another Kestrel window", busy.Message);
                beforeOpen = ReadVaultFile(Path.Combine(newDir, "kestrel.vault"));
            }

            // Then it works again from the username folder, without a rewrite.
            using (var again = AccountStore.Login(baseDir, "Old User", "old passphrase"))
            {
                Assert.Equal("Old User", again.Store.Account!.Name);
                Assert.Equal(beforeOpen, ReadVaultFile(Path.Combine(newDir, "kestrel.vault")));
            }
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
