using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Kestrel.Core.Crypto;

namespace Kestrel.Core.Storage;

/// <summary>One Kestrel user: the folder named after the username.</summary>
public sealed class LocalAccount
{
    public string Name { get; init; } = "";
    public string FolderPath { get; init; } = "";

    public override string ToString() => Name;
}

/// <summary>A new Kestrel user with its unlocked vault and empty store.</summary>
public sealed class CreatedAccount : IDisposable
{
    public required LocalAccount Account { get; init; }
    public required Vault Vault { get; init; }
    public required StoreData Store { get; init; }
    public void Dispose() => Vault.Dispose();
}

/// <summary>A Kestrel user after a successful login.</summary>
public sealed class OpenedAccount : IDisposable
{
    public required LocalAccount Account { get; init; }
    public required Vault Vault { get; init; }
    public required StoreData Store { get; init; }
    public void Dispose() => Vault.Dispose();
}

/// <summary>Result of deleting a Kestrel user from the computer.</summary>
public sealed class AccountDeleteResult
{
    /// <summary>Folder that still holds files when cleanup failed. Empty on success.</summary>
    public string LeftoverFolder { get; init; } = "";
    public string CleanupError { get; init; } = "";
    public bool CleanupComplete => LeftoverFolder.Length == 0;
}

/// <summary>
/// Kestrel users live directly in the base data folder, one subfolder per
/// username: &lt;base&gt;\&lt;username&gt;\kestrel.vault. There is no user list
/// on disk. Login takes the username and passphrase typed by the user.
/// </summary>
public static class AccountStore
{
    public const string VaultFileName = "kestrel.vault";
    public const string LockFileName = "kestrel.lock";
    public const string SettingsFileName = "settings.json";

    public static string AccountFolder(string baseDataDir, string userName)
    {
        userName = ValidateUserName(userName);
        return Path.Combine(baseDataDir, userName);
    }

    /// <summary>Check a typed username. Only letters, digits, space, dot, dash and underscore.</summary>
    public static string ValidateUserName(string? userName)
    {
        var name = (userName ?? "").Trim();
        if (name.Length == 0) throw new ArgumentException("Write a username.");
        if (name.Length > 40) throw new ArgumentException("The username can have at most 40 characters.");
        foreach (var ch in name)
        {
            if (!char.IsLetterOrDigit(ch) && ch != ' ' && ch != '.' && ch != '-' && ch != '_')
                throw new ArgumentException("Use only letters, numbers, spaces, dots, dashes and underscores in the username.");
        }
        if (name.StartsWith('.') || name.EndsWith('.'))
            throw new ArgumentException("The username cannot start or end with a dot.");
        var stem = name.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" ||
            (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
             stem[3] >= '1' && stem[3] <= '9'))
            throw new ArgumentException("That username is reserved by Windows. Pick another name.");
        return name;
    }

    public static bool AccountExists(string baseDataDir, string userName)
    {
        try
        {
            var path = Path.Combine(AccountFolder(baseDataDir, userName), VaultFileName);
            return File.Exists(path);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Create a new Kestrel user in its own folder under the base folder.</summary>
    public static CreatedAccount CreateAccount(string baseDataDir, string userName, string passphrase,
        int memoryKb = 65536, int iterations = 3, int parallelism = 1)
    {
        var name = ValidateUserName(userName);
        if (string.IsNullOrEmpty(passphrase) || passphrase.Length < 8)
            throw new ArgumentException("The passphrase must be at least 8 characters.");

        var dir = Path.Combine(baseDataDir, name);
        var vaultPath = Path.Combine(dir, VaultFileName);
        if (File.Exists(vaultPath))
            throw new InvalidOperationException("This user already exists. Use Login.");

        // A single old vault at the base folder root (0.5.0 and older) has no
        // username in its path. If it opens with this passphrase and its name
        // is the typed name, the user already exists.
        var legacyPath = Path.Combine(baseDataDir, VaultFileName);
        if (File.Exists(legacyPath) && LegacyVaultMatches(legacyPath, name, passphrase))
            throw new InvalidOperationException("This user already exists. Use Login.");

        Directory.CreateDirectory(dir);
        ProtectAccountFolder(dir);
        var vault = new Vault(vaultPath, Path.Combine(dir, LockFileName));
        try
        {
            vault.AcquireSessionLock();
            // Check again under the lock. Another window may have made the user.
            if (File.Exists(vaultPath))
                throw new InvalidOperationException("This user already exists. Use Login.");
            var account = AccountFactory.NewAccount(name);
            var store = new StoreData { Account = account };
            vault.Create(passphrase, Bytes.Random(32), memoryKb, iterations, parallelism);
            vault.SaveStoreJson(JsonSerializer.Serialize(store));

            return new CreatedAccount
            {
                Account = new LocalAccount { Name = name, FolderPath = dir },
                Vault = vault,
                Store = store,
            };
        }
        catch
        {
            vault.Lock();
            throw;
        }
    }

    /// <summary>
    /// Login with the typed username and passphrase. The folder is
    /// &lt;base&gt;\&lt;username&gt;. An old vault at the base folder root is
    /// used once when the username and passphrase match, then it moves into
    /// the username folder and is upgraded to a portable vault.
    /// </summary>
    public static OpenedAccount Login(string baseDataDir, string userName, string passphrase)
    {
        var name = ValidateUserName(userName);
        if (string.IsNullOrEmpty(passphrase)) throw new VaultException("Write your passphrase.");

        var dir = Path.Combine(baseDataDir, name);
        var vaultPath = Path.Combine(dir, VaultFileName);
        var lockPath = Path.Combine(dir, LockFileName);
        if (File.Exists(vaultPath))
        {
            var vault = OpenAndUpgrade(vaultPath, passphrase, lockPath);
            try
            {
                var store = ReadStore(vault);
                // Repair the folder only after the passphrase is correct.
                ProtectAccountFolder(dir, vault: vault);
                EnsureRateKeySaved(store, vault);
                return new OpenedAccount
                {
                    Account = new LocalAccount { Name = name, FolderPath = dir },
                    Vault = vault,
                    Store = store,
                };
            }
            catch
            {
                vault.Lock();
                throw;
            }
        }

        var legacyPath = Path.Combine(baseDataDir, VaultFileName);
        if (File.Exists(legacyPath))
        {
            try
            {
                // Check the old root vault first without making folders or taking the lock.
                string storedName = "";
                var probe = new Vault(legacyPath);
                try
                {
                    probe.UnlockForCheck(passphrase);
                    var probeStore = ReadStore(probe);
                    storedName = (probeStore.Account!.Name ?? "").Trim();
                }
                finally
                {
                    probe.Lock();
                }
                if (!string.Equals(storedName, name, StringComparison.OrdinalIgnoreCase))
                    throw new VaultException("No user with this name exists on this computer. Check the username or click Create new user.");

                Directory.CreateDirectory(dir);
                ProtectAccountFolder(dir);
                var legacyVault = new Vault(legacyPath, lockPath);
                try
                {
                    // Another window may have moved the old vault while we checked it.
                    if (!File.Exists(legacyPath) && File.Exists(vaultPath))
                    {
                        legacyVault.Lock();
                        return Login(baseDataDir, userName, passphrase);
                    }
                    legacyVault.Unlock(passphrase);
                    var legacyStore = ReadStore(legacyVault);
                    var lockedName = (legacyStore.Account!.Name ?? "").Trim();
                    if (!string.Equals(lockedName, name, StringComparison.OrdinalIgnoreCase))
                        throw new VaultException("No user with this name exists on this computer. Check the username or click Create new user.");
                    if (legacyVault.Header.Version < 2) legacyVault.UpgradeToPortable(passphrase);
                    MoveLegacyFiles(baseDataDir, dir, legacyVault);
                    EnsureRateKeySaved(legacyStore, legacyVault);
                    return new OpenedAccount
                    {
                        Account = new LocalAccount { Name = storedName.Length > 0 ? storedName : name, FolderPath = dir },
                        Vault = legacyVault,
                        Store = legacyStore,
                    };
                }
                catch
                {
                    legacyVault.Lock();
                    throw;
                }
            }
            catch (VaultException)
            {
                throw;
            }
            catch (Exception)
            {
                throw new VaultException("Wrong passphrase.");
            }
        }

        throw new VaultException("No user with this name exists on this computer. Check the username or click Create new user.");
    }

    /// <summary>
    /// Delete a Kestrel user and its whole folder from the base folder. Stop
    /// the user session and Tor first. This does not change the server.
    /// </summary>
    public static AccountDeleteResult DeleteAccount(string baseDataDir, string userName)
    {
        var name = ValidateUserName(userName);
        var baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDataDir));
        var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(baseDir, name)));
        if (!string.Equals(Path.GetDirectoryName(dir), baseDir, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The account folder is not inside the data folder.");
        if (!Directory.Exists(dir))
            throw new VaultException("No user with this name exists on this computer.");
        var info = new DirectoryInfo(dir);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new VaultException("Kestrel cannot delete this user folder because it is a link.");
        if (!File.Exists(Path.Combine(dir, VaultFileName)))
            throw new VaultException("No user with this name exists on this computer.");

        // Fail with the usual message when another window still has this user open.
        var vault = new Vault(Path.Combine(dir, VaultFileName), Path.Combine(dir, LockFileName));
        try
        {
            vault.AcquireSessionLock();
        }
        finally
        {
            vault.Lock();
        }

        // Move the folder away first. After this step the user no longer exists,
        // even when a locked file stops the cleanup of the moved folder.
        var trash = Path.Combine(baseDir, ".kestrel-deleted-" + Guid.NewGuid().ToString("N"));
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(dir, trash);
                break;
            }
            catch (IOException) when (attempt < 4) { Thread.Sleep(100); }
            catch (UnauthorizedAccessException) when (attempt < 4) { Thread.Sleep(100); }
        }

        // Tor may take a moment to release its data folder after it stops.
        try
        {
            DeleteFolderTreeWithRetry(trash);
            return new AccountDeleteResult();
        }
        catch (Exception ex)
        {
            return new AccountDeleteResult { LeftoverFolder = trash, CleanupError = ex.Message };
        }
    }

    private static void DeleteFolderTreeWithRetry(string dir)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                DeleteFolderTree(dir);
                return;
            }
            catch (IOException) when (attempt < 4) { Thread.Sleep(100); }
            catch (UnauthorizedAccessException) when (attempt < 4) { Thread.Sleep(100); }
        }
    }

    /// <summary>Delete a user folder and its contents without following links.</summary>
    private static void DeleteFolderTree(string dir)
    {
        foreach (var entry in Directory.GetFileSystemEntries(dir))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                if ((attributes & FileAttributes.Directory) != 0)
                    Directory.Delete(entry, recursive: false);
                else
                    File.Delete(entry);
            }
            else if ((attributes & FileAttributes.Directory) != 0)
            {
                DeleteFolderTree(entry);
            }
            else
            {
                if ((attributes & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(entry, attributes & ~FileAttributes.ReadOnly);
                File.Delete(entry);
            }
        }
        Directory.Delete(dir, recursive: false);
    }

    private static Vault OpenAndUpgrade(string vaultPath, string passphrase, string lockPath)
    {
        var vault = new Vault(vaultPath, lockPath);
        try
        {
            vault.Unlock(passphrase);
            if (vault.Header.Version < 2) vault.UpgradeToPortable(passphrase);
            return vault;
        }
        catch
        {
            vault.Lock();
            throw;
        }
    }

    private static StoreData ReadStore(Vault vault)
    {
        var json = vault.ReadStoreJson();
        var store = JsonSerializer.Deserialize<StoreData>(json) ?? new StoreData();
        if (store.Account is null) throw new VaultException("The account file has no account.");
        return store;
    }

    /// <summary>Old accounts get a deposit rate key at first login.</summary>
    private static void EnsureRateKeySaved(StoreData store, Vault vault)
    {
        if (store.Account is not null && AccountFactory.EnsureRateKey(store.Account))
            vault.SaveStoreJson(JsonSerializer.Serialize(store));
    }

    private static bool LegacyVaultMatches(string legacyPath, string name, string passphrase)
    {
        Vault? vault = null;
        try
        {
            vault = new Vault(legacyPath);
            vault.UnlockForCheck(passphrase);
            var store = ReadStore(vault);
            return string.Equals((store.Account!.Name ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
        finally
        {
            vault?.Lock();
        }
    }

    private static void MoveLegacyFiles(string baseDataDir, string dir, Vault unlockedVault)
    {
        Directory.CreateDirectory(dir);
        ProtectAccountFolder(dir);
        unlockedVault.MoveTo(Path.Combine(dir, VaultFileName));
        var legacySettings = Path.Combine(baseDataDir, SettingsFileName);
        var newSettings = Path.Combine(dir, SettingsFileName);
        if (File.Exists(legacySettings) && !File.Exists(newSettings))
            File.Move(legacySettings, newSettings);
        ProtectAccountFolder(dir, includeChildren: true, vault: unlockedVault);
    }

    private static readonly SecurityIdentifier AuthenticatedUsersSid =
        new(WellKnownSidType.AuthenticatedUserSid, null);

    /// <summary>
    /// Tighten every Kestrel user folder in the base folder. A user folder
    /// holds one kestrel.vault file directly. Junctions and other reparse
    /// points are skipped, so a planted link cannot make Kestrel change
    /// another folder outside the base folder. The private access goes to the
    /// owner of the folder, not to the Windows user who starts the app. Call
    /// it at app start so an upgrade protects old folders before login.
    /// </summary>
    public static void ProtectUserFolders(string baseDataDir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(baseDataDir) || !Directory.Exists(baseDataDir)) return;
            foreach (var dir in Directory.GetDirectories(baseDataDir))
            {
                try
                {
                    var info = new DirectoryInfo(dir);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    var vault = new FileInfo(Path.Combine(dir, VaultFileName));
                    if (!vault.Exists || (vault.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    ProtectAccountFolder(dir);
                }
                catch { /* One folder failed. Try the next. */ }
            }
        }
        catch
        {
            // The base folder cannot be listed. Login tries again later.
        }
    }

    /// <summary>
    /// Make a Kestrel user folder private to its Windows owner, plus SYSTEM
    /// and Administrators. Other Windows users cannot read or change the
    /// vault, settings or media. An old folder gets the new ACL when the app
    /// starts or when its owner logs in after an upgrade.
    /// </summary>
    private static void ProtectAccountFolder(string dir, bool includeChildren = false, Vault? vault = null)
    {
        try
        {
            var info = new DirectoryInfo(dir);
            if (!info.Exists) return;
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) return;
            var owner = FolderOwner(info);
            if (owner is null) return;
            if (!includeChildren && HasPrivateAcl(info, owner)) return;
            info.SetAccessControl(NewDirectorySecurity(owner));
            ApplyToChildren(dir, owner, vault);
        }
        catch
        {
            // Keep login and user creation working if Windows refuses the ACL change.
        }
    }

    private static SecurityIdentifier? FolderOwner(DirectoryInfo info)
    {
        try
        {
            var security = info.GetAccessControl();
            return security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        }
        catch
        {
            return null;
        }
    }

    private static void ApplyToChildren(string root, SecurityIdentifier owner, Vault? vault = null)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var parent = pending.Pop();
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(parent); }
            catch { continue; }
            foreach (var entry in entries)
            {
                try
                {
                    var attributes = File.GetAttributes(entry);
                    // Do not follow junctions, symbolic links or other reparse points.
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        new DirectoryInfo(entry).SetAccessControl(NewDirectorySecurity(owner));
                        pending.Push(entry);
                    }
                    else if (vault is not null && vault.IsLockedFile(entry) &&
                             vault.TrySetAccessControl(NewFileSecurity(owner)))
                    {
                        // Set the ACL through the open handle. A new file open
                        // is blocked by the session lock on these files.
                    }
                    else
                    {
                        new FileInfo(entry).SetAccessControl(NewFileSecurity(owner));
                    }
                }
                catch
                {
                    // Keep going. The folder itself is already private.
                }
            }
        }
    }

    private static bool HasPrivateAcl(DirectoryInfo info, SecurityIdentifier owner)
    {
        try
        {
            var security = info.GetAccessControl();
            if (!security.AreAccessRulesProtected) return false;
            var ownerHasFullControl = false;
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow) continue;
                if (string.Equals(rule.IdentityReference.Value, AuthenticatedUsersSid.Value, StringComparison.OrdinalIgnoreCase) &&
                    (rule.FileSystemRights & FileSystemRights.Write) != 0)
                    return false;
                if (string.Equals(rule.IdentityReference.Value, owner.Value, StringComparison.OrdinalIgnoreCase) &&
                    (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl)
                    ownerHasFullControl = true;
            }
            return ownerHasFullControl;
        }
        catch
        {
            return false;
        }
    }

    private static DirectorySecurity NewDirectorySecurity(SecurityIdentifier owner)
    {
        var security = new DirectorySecurity();
        AddFullControl(security, true, owner);
        return security;
    }

    private static FileSecurity NewFileSecurity(SecurityIdentifier owner)
    {
        var security = new FileSecurity();
        AddFullControl(security, false, owner);
        return security;
    }

    private static void AddFullControl(FileSystemSecurity security, bool inherit, SecurityIdentifier owner)
    {
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var flags = inherit
            ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit
            : InheritanceFlags.None;
        security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
            flags, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl,
            flags, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl,
            flags, PropagationFlags.None, AccessControlType.Allow));
    }
}
